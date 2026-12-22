<#
.SYNOPSIS
  Test-only accessibility walk of Themify.exe with UI Automation. For every navigation page:
  - interactive controls without an accessible Name
  - interactive controls that are not keyboard focusable, or never receive focus while tabbing through the page
  - a PrintWindow screenshot at the current DPI scale (out\a11y\<page>.png)
  Writes docs\A11Y.md. Uses a throwaway THEMIFY_DATA_DIR / registry test root; never changes live settings.
#>
param([int]$SettleMs = 2500, [int]$MaxTabs = 150)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$stage = if ($env:THEMIFY_STAGE_DIR) { $env:THEMIFY_STAGE_DIR } else { Join-Path $root 'out\Themify' }
$shots = Join-Path $root 'out\a11y'
New-Item -ItemType Directory $shots -Force | Out-Null
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class A11yWin {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint f);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  // A background process may only take the foreground right after a key event; tap Alt first.
  public static bool Activate(IntPtr h) { keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero); SetForegroundWindow(h); System.Threading.Thread.Sleep(200); return GetForegroundWindow() == h; }
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
'@
$AE = [Windows.Automation.AutomationElement]
$CT = [Windows.Automation.ControlType]
$interactive = @($CT::Button, $CT::CheckBox, $CT::ComboBox, $CT::Edit, $CT::Hyperlink, $CT::ListItem, $CT::MenuItem,
    $CT::RadioButton, $CT::Slider, $CT::Spinner, $CT::SplitButton, $CT::TabItem, $CT::TreeItem, $CT::DataItem)

$id = [guid]::NewGuid().ToString('N')
$data = Join-Path $env:TEMP "ThemifyA11y\$id"
New-Item -ItemType Directory $data -Force | Out-Null
'{"schemaVersion":1,"runDesktopRuntime":false}' | Set-Content "$data\settings.json" -Encoding ascii
$psi = New-Object Diagnostics.ProcessStartInfo (Join-Path $stage 'Themify.exe')
$psi.UseShellExecute = $false; $psi.WorkingDirectory = $stage
$psi.EnvironmentVariables['THEMIFY_DATA_DIR'] = $data
$psi.EnvironmentVariables['THEMIFY_REG_ROOT'] = "Software\ThemifyTest\$id"
$psi.EnvironmentVariables['THEMIFY_MODS_REGROOT'] = "Software\ThemifyTest\$id\Mods"
$p = [Diagnostics.Process]::Start($psi)
$sw = [Diagnostics.Stopwatch]::StartNew()
while ($p.MainWindowHandle -eq 0 -and $sw.ElapsedMilliseconds -lt 20000) { Start-Sleep -Milliseconds 100; $p.Refresh() }
if ($p.MainWindowHandle -eq 0) { throw 'Themify.exe showed no main window within 20 s' }
Start-Sleep -Milliseconds 3000
$h = $p.MainWindowHandle
$win = $AE::FromHandle($h)
$dpi = [A11yWin]::GetDpiForWindow($h)

function Get-Label($e) {
    $c = $e.Current
    $txt = $c.Name
    if (-not $txt) { $txt = "AutomationId='$($c.AutomationId)'" }
    "$($c.ControlType.ProgrammaticName -replace 'ControlType\.', '') $txt @($([int]$c.BoundingRectangle.X),$([int]$c.BoundingRectangle.Y))"
}

function Save-Shot([string]$name) {
    $r = New-Object A11yWin+RECT; [A11yWin]::GetWindowRect($h, [ref]$r) | Out-Null
    $bmp = New-Object Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
    $g = [Drawing.Graphics]::FromImage($bmp); $hdc = $g.GetHdc()
    [A11yWin]::PrintWindow($h, $hdc, 2) | Out-Null
    $g.ReleaseHdc($hdc); $g.Dispose()
    $file = Join-Path $shots (($name.ToLower() -replace '[^a-z0-9]+', '-') + '.png')
    $bmp.Save($file, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    "$($r.R - $r.L)x$($r.B - $r.T)"
}

# Navigation items of MainWindow.xaml; a missing one is reported as a finding.
$pages = 'Dashboard', 'Theme Library', 'Theme Editor', 'Components', 'Desktop Utilities', 'Automation', 'Modules', 'Backup & Restore', 'Settings'
$report = @()
try {
    foreach ($page in $pages) {
        Write-Host "walking $page ..."
        $cond = New-Object Windows.Automation.PropertyCondition ($AE::NameProperty), $page
        $item = $win.FindFirst([Windows.Automation.TreeScope]::Descendants, $cond)
        if (-not $item) { $report += [pscustomobject]@{ Page = "$page (nav item NOT FOUND)"; Controls = 0; Unnamed = @(); NotFocusable = @(); Unreached = @(); Size = '-'; Tabs = 0 }; continue }
        try { $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
        catch { try { $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { } }
        Start-Sleep -Milliseconds $SettleMs

        $all = @($win.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition))
        $ctrls = @($all | Where-Object { $c = $_.Current; $interactive -contains $c.ControlType -and $c.IsEnabled -and -not $c.IsOffscreen })
        $unnamed = @($ctrls | Where-Object { -not $_.Current.Name.Trim() })
        $notFocusable = @($ctrls | Where-Object { -not $_.Current.IsKeyboardFocusable -and $_.Current.Name -notin 'Minimize', 'Maximize', 'Restore', 'Close' })

        # Tab through the page and record every element that receives keyboard focus. Keys are only sent while
        # Themify is the foreground window, so they can never land in another app.
        $seen = @{}; $tabRan = $false
        $limit = [math]::Min($MaxTabs, $ctrls.Count * 2 + 10)
        if ([A11yWin]::Activate($h)) {
            $tabRan = $true
            try { $item.SetFocus() } catch { }
            for ($i = 0; $i -lt $limit; $i++) {
                if ([A11yWin]::GetForegroundWindow() -ne $h) { $tabRan = $false; break }
                [Windows.Forms.SendKeys]::SendWait('{TAB}')
                Start-Sleep -Milliseconds 60
                try { $f = $AE::FocusedElement; $seen[($f.GetRuntimeId() -join '.')] = $true } catch { }
            }
        }
        $unreached = if ($tabRan) { @($ctrls | Where-Object { $_.Current.IsKeyboardFocusable -and -not $seen.ContainsKey(($_.GetRuntimeId() -join '.')) }) } else { @() }
        $size = Save-Shot $page

        # Labels are read now: the elements are gone once the app is closed.
        $report += [pscustomobject]@{ Page = $page; Controls = $ctrls.Count; Unnamed = @($unnamed | ForEach-Object { Get-Label $_ })
            NotFocusable = @($notFocusable | ForEach-Object { Get-Label $_ }); Unreached = @($unreached | ForEach-Object { Get-Label $_ })
            Size = $size; Tabs = $(if ($tabRan) { $limit } else { 0 }) }
        Write-Host ("{0,-20} controls={1,3} unnamed={2,3} notFocusable={3,3} unreachedByTab={4}" -f $page, $ctrls.Count, $unnamed.Count, $notFocusable.Count, $(if ($tabRan) { $unreached.Count } else { 'not run' }))
    }
} finally {
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
    Remove-Item "HKCU:\Software\ThemifyTest\$id" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $data -Recurse -Force -ErrorAction SilentlyContinue
}

$md = New-Object Text.StringBuilder
[void]$md.AppendLine('# Accessibility')
[void]$md.AppendLine()
[void]$md.AppendLine("Generated by ``scripts/a11y.ps1`` on $(Get-Date -Format 'yyyy-MM-dd HH:mm') against ``out/Themify/Themify.exe`` (UI Automation, test-only). Window DPI $dpi ($([math]::Round($dpi / 96 * 100))% scale).")
[void]$md.AppendLine()
[void]$md.AppendLine('Checks per page: enabled, on-screen interactive controls (Button, CheckBox, ComboBox, Edit, Hyperlink, ListItem, MenuItem, RadioButton, Slider, Spinner, SplitButton, TabItem, TreeItem, DataItem) must have a UIA Name, be keyboard focusable, and be reached by Tab from the page''s nav item.')
[void]$md.AppendLine()
[void]$md.AppendLine('Window caption buttons (Minimize/Maximize/Close) are excluded from the focusability check: they are not keyboard focusable in any Windows app (Alt+Space menu instead).')
[void]$md.AppendLine()
[void]$md.AppendLine('| Page | Controls | No name | Not focusable | Not reached by Tab | Window px |')
[void]$md.AppendLine('|---|---|---|---|---|---|')
foreach ($r in $report) { [void]$md.AppendLine("| $($r.Page) | $($r.Controls) | $($r.Unnamed.Count) | $($r.NotFocusable.Count) | $(if ($r.Tabs) { $r.Unreached.Count } else { 'not run (no foreground)' }) | $($r.Size) |") }
if (-not $report) { [void]$md.AppendLine('| (no navigation items found) | - | - | - | - | - |') }
[void]$md.AppendLine()
[void]$md.AppendLine('## Findings')
foreach ($r in $report) {
    if (-not ($r.Unnamed.Count + $r.NotFocusable.Count + $r.Unreached.Count)) { continue }
    [void]$md.AppendLine(); [void]$md.AppendLine("### $($r.Page)")
    foreach ($e in $r.Unnamed) { [void]$md.AppendLine("- No name: $e") }
    foreach ($e in $r.NotFocusable) { [void]$md.AppendLine("- Not keyboard focusable: $e") }
    foreach ($e in $r.Unreached) { [void]$md.AppendLine("- Focusable but not reached by Tab ($($r.Tabs) presses): $e") }
}
[void]$md.AppendLine()
[void]$md.AppendLine('## DPI / layout')
[void]$md.AppendLine()
[void]$md.AppendLine("Screenshots of every page at the current scale ($([math]::Round($dpi / 96 * 100))%) are in ``out/a11y/*.png`` (not committed). Reviewed by eye for clipped text, overlapping controls and cut-off panels; see the notes below.")
[void]$md.AppendLine()
[void]$md.AppendLine('Not testable on this machine: other scale factors (125/150/175/200%, needs a sign-out per change for full effect), per-monitor DPI moves between monitors of different scale, monitor hot-plug/unplug, high-contrast themes with a real screen reader (Narrator/NVDA reading order), text scaling (Settings > Accessibility > Text size).')
# Reviewer notes from looking at the screenshots live in a hand-written file so a rerun keeps them.
$notes = Join-Path $root 'docs\A11Y.notes.md'
if (Test-Path $notes) { [void]$md.AppendLine(); [void]$md.AppendLine((Get-Content $notes -Raw)) }
Set-Content (Join-Path $root 'docs\A11Y.md') $md.ToString() -Encoding utf8
Write-Host 'Wrote docs\A11Y.md'
