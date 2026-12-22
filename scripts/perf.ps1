<#
.SYNOPSIS
  Measures cold start, idle CPU and working set of the staged Themify processes and writes docs\PERF.md.
  All processes run with a throwaway THEMIFY_DATA_DIR and HKCU\Software\ThemifyTest\<guid> registry roots,
  so no live setting is changed and no mod is enabled.
.PARAMETER IdleSeconds  Idle sampling window per phase (default 60).
.PARAMETER Runs         Cold-start runs (median reported, default 5).
#>
param([int]$IdleSeconds = 60, [int]$Runs = 5)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$stage = if ($env:THEMIFY_STAGE_DIR) { $env:THEMIFY_STAGE_DIR } else { Join-Path $root 'out\Themify' }
$cores = [Environment]::ProcessorCount
$utilities = 'island', 'dock', 'launcher', 'widgets', 'notifications', 'clipboard', 'shelf', 'overlay', 'media', 'productivity'

Add-Type @'
using System; using System.Runtime.InteropServices; using System.Collections.Generic;
public static class PerfWin {
  delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  public static List<IntPtr> Windows(int pid) {
    var r = new List<IntPtr>();
    EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid) r.Add(h); return true; }, IntPtr.Zero);
    return r;
  }
  public static int VisibleCount(int pid) { int n = 0; foreach (var h in Windows(pid)) if (IsWindowVisible(h)) n++; return n; }
  public static int HideAll(int pid) { int n = 0; foreach (var h in Windows(pid)) if (IsWindowVisible(h)) { ShowWindow(h, 0); n++; } return n; }
}
'@

function New-Sandbox {
    $id = [guid]::NewGuid().ToString('N')
    $dir = Join-Path $env:TEMP "ThemifyPerf\$id"
    New-Item -ItemType Directory $dir -Force | Out-Null
    # Do not let the app spawn its own runtime; each process is measured on its own.
    '{"schemaVersion":1,"runDesktopRuntime":false,"launchAtStartup":false}' | Set-Content "$dir\settings.json" -Encoding ascii
    [pscustomobject]@{ Id = $id; Dir = $dir; Reg = "Software\ThemifyTest\$id" }
}

function Start-Staged($Sandbox, [string]$Exe, [string]$ArgString = '') {
    $path = Join-Path $stage $Exe
    if (-not (Test-Path $path)) { Write-Warning "$path missing"; return $null }
    $psi = New-Object Diagnostics.ProcessStartInfo $path, $ArgString
    $psi.UseShellExecute = $false; $psi.WorkingDirectory = $stage
    $psi.EnvironmentVariables['THEMIFY_DATA_DIR'] = $Sandbox.Dir
    $psi.EnvironmentVariables['THEMIFY_REG_ROOT'] = $Sandbox.Reg
    $psi.EnvironmentVariables['THEMIFY_MODS_REGROOT'] = "$($Sandbox.Reg)\Mods"
    [Diagnostics.Process]::Start($psi)
}

function Stop-Sandbox($Sandbox) {
    # Kill anything started from the stage (including children the app spawned), then remove test state.
    Get-Process -ErrorAction SilentlyContinue | Where-Object { try { $_.Path -like "$stage\*" } catch { $false } } |
        Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
    Remove-Item "HKCU:\$($Sandbox.Reg)" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $Sandbox.Dir -Recurse -Force -ErrorAction SilentlyContinue
}

function Write-DesktopJson($Sandbox, [string[]]$Enabled) {
    $u = [ordered]@{}
    foreach ($n in $utilities) { $u[$n] = @{ enabled = ($Enabled -contains $n); preset = 'default'; config = @{} } }
    (@{ schemaVersion = 1; utilities = $u } | ConvertTo-Json -Depth 5) | Set-Content "$($Sandbox.Dir)\desktop.json" -Encoding utf8
}

# Idle CPU (% of the whole machine) and memory over a window, for each process in $Procs (name -> Process).
function Measure-Idle([hashtable]$Procs, [int]$Seconds) {
    $t0 = @{}; foreach ($k in $Procs.Keys) { $Procs[$k].Refresh(); $t0[$k] = $Procs[$k].TotalProcessorTime }
    Start-Sleep -Seconds $Seconds
    foreach ($k in $Procs.Keys) {
        $p = $Procs[$k]; $p.Refresh()
        if ($p.HasExited) { [pscustomobject]@{ Name = $k; Cpu = ('exited 0x{0:X}' -f $p.ExitCode); WsMB = '-'; PrivMB = '-' }; continue }
        $cpu = ($p.TotalProcessorTime - $t0[$k]).TotalSeconds / ($Seconds * $cores) * 100
        [pscustomobject]@{ Name = $k; Cpu = [math]::Round($cpu, 3); WsMB = [math]::Round($p.WorkingSet64 / 1MB, 1); PrivMB = [math]::Round($p.PrivateMemorySize64 / 1MB, 1) }
    }
}

function Verdict($ok) { if ($ok) { 'PASS' } else { 'FAIL' } }

# ---------- cold start ----------
Write-Host "Cold start of Themify.exe x$Runs" -ForegroundColor Cyan
$starts = @()
for ($i = 0; $i -lt $Runs; $i++) {
    $sb = New-Sandbox
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Staged $sb 'Themify.exe'
    if (-not $p) { Stop-Sandbox $sb; break }
    while ($sw.Elapsed.TotalSeconds -lt 30 -and -not $p.HasExited) {
        $p.Refresh()
        if ($p.MainWindowHandle -ne [IntPtr]::Zero -and [PerfWin]::IsWindowVisible($p.MainWindowHandle)) { break }
        Start-Sleep -Milliseconds 20
    }
    $ms = if ($p.HasExited -or $sw.Elapsed.TotalSeconds -ge 30) { $null } else { $sw.ElapsedMilliseconds }
    Write-Host "  run $($i + 1): $(if ($ms) { "$ms ms" } else { 'no visible window (exit/timeout)' })"
    if ($ms) { $starts += $ms }
    Stop-Sandbox $sb
}
$median = if ($starts) { ($starts | Sort-Object)[[int][math]::Floor(($starts.Count - 1) / 2)] } else { $null }

# ---------- idle phases ----------
$rows = @()
Write-Host "Phase A: Themify.exe + Engine + ModHost + Desktop (tray, no utilities), $IdleSeconds s" -ForegroundColor Cyan
$sb = New-Sandbox; Write-DesktopJson $sb @()
$procs = @{}
foreach ($pair in @(@('Themify.exe', ''), @('ThemifyEngine.exe', "--pipe Themify.Engine.perf.$($sb.Id)"), @('ThemifyModHost.exe', ''), @('Themify.Desktop.exe', ''))) {
    $p = Start-Staged $sb $pair[0] $pair[1]; if ($p) { $procs[$pair[0] + $(if ($pair[0] -eq 'Themify.Desktop.exe') { ' (tray only)' } else { '' })] = $p }
}
Start-Sleep -Seconds 10   # let startup work settle before sampling
$rows += Measure-Idle $procs $IdleSeconds
Stop-Sandbox $sb

Write-Host "Phase B: Desktop with widgets, $IdleSeconds s" -ForegroundColor Cyan
$sb = New-Sandbox; Write-DesktopJson $sb @('widgets')
$p = Start-Staged $sb 'Themify.Desktop.exe'
if ($p) { Start-Sleep -Seconds 10; $rows += Measure-Idle @{ 'Themify.Desktop.exe (widgets)' = $p } $IdleSeconds }
Stop-Sandbox $sb

Write-Host "Phase C: Desktop with ALL utilities enabled, windows hidden, $IdleSeconds s" -ForegroundColor Cyan
$sb = New-Sandbox; Write-DesktopJson $sb $utilities
$p = Start-Staged $sb 'Themify.Desktop.exe'
$hidden = 0
if ($p) {
    Start-Sleep -Seconds 10
    $hidden = [PerfWin]::HideAll($p.Id)   # shortcut: hides via ShowWindow(SW_HIDE) from outside; use a runtime "hide all" command once Desktop has one
    Start-Sleep -Seconds 2
    $rows += Measure-Idle @{ 'Themify.Desktop.exe (all utilities, hidden)' = $p } $IdleSeconds
}
Stop-Sandbox $sb

# ---------- hook scan ----------
$scan = powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'scan-hooks.ps1') 2>&1
$scanOk = $LASTEXITCODE -eq 0

# ---------- report ----------
$rows | Format-Table -AutoSize | Out-Host
$cpu = [Globalization.CultureInfo]::InvariantCulture
$md = New-Object Text.StringBuilder
[void]$md.AppendLine('# Performance')
[void]$md.AppendLine()
[void]$md.AppendLine("Measured by ``scripts/perf.ps1`` on $(Get-Date -Format 'yyyy-MM-dd HH:mm') - $((Get-CimInstance Win32_Processor | Select-Object -First 1).Name.Trim()), $cores logical CPUs, $([math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB)) GB RAM, Windows build $([Environment]::OSVersion.Version.Build). Release build from ``out/Themify``. Throwaway data dir and HKCU test root; no mods enabled.")
[void]$md.AppendLine()
[void]$md.AppendLine('CPU % is of the whole machine (process CPU time / (window x logical CPUs)). WS = working set, Private = private bytes, sampled at the end of the window.')
[void]$md.AppendLine()
[void]$md.AppendLine('## Cold start (Themify.exe, process start to main window visible)')
[void]$md.AppendLine()
[void]$md.AppendLine('| Runs (ms) | Median | Target | Result |')
[void]$md.AppendLine('|---|---|---|---|')
$startOk = $median -and $median -le 2500
[void]$md.AppendLine("| $(if ($starts) { $starts -join ', ' } else { 'no run reached a visible window' }) | $(if ($median) { "$median ms" } else { '-' }) | ~2 s (pass <= 2.5 s) | $(Verdict $startOk) |")
[void]$md.AppendLine()
[void]$md.AppendLine("## Idle ($IdleSeconds s window, after 10 s settle)")
[void]$md.AppendLine()
[void]$md.AppendLine('| Process / scenario | CPU % | WS MB | Private MB | Targets | Result |')
[void]$md.AppendLine('|---|---|---|---|---|---|')
foreach ($r in $rows) {
    $isTray = $r.Name -like 'Themify.Desktop.exe (tray only)'
    $target = if ($isTray) { 'CPU < 0.5 %, RSS < 80 MB' } else { 'CPU < 0.5 %' }
    $ok = $r.Cpu -is [double] -and $r.Cpu -lt 0.5 -and (-not $isTray -or $r.WsMB -lt 80)
    [void]$md.AppendLine("| $($r.Name) | $($r.Cpu.ToString($cpu)) | $($r.WsMB) | $($r.PrivMB) | $target | $(Verdict $ok) |")
}
if (-not $rows) { [void]$md.AppendLine('| (no process could be started from out/Themify) | - | - | - | - | FAIL |') }
[void]$md.AppendLine()
[void]$md.AppendLine("Phase C hid $hidden visible top-level window(s) of Themify.Desktop with ShowWindow(SW_HIDE) before sampling.")
[void]$md.AppendLine()
[void]$md.AppendLine('## Input latency sanity: low-level hooks')
[void]$md.AppendLine()
[void]$md.AppendLine("``scripts/scan-hooks.ps1``: **$(Verdict $scanOk)**. $(($scan | Select-Object -Last 1) -replace '\|', '/')")
[void]$md.AppendLine()
[void]$md.AppendLine('A WH_KEYBOARD_LL / WH_MOUSE_LL hook makes every keystroke and mouse move in the session wait on the hooking thread. The check is static (source outside `mods/`); Windows has no supported API to list which process owns a low-level hook at runtime. Mods are excluded because they run inside the processes they patch, not as Themify-owned hooks.')
[void]$md.AppendLine()
[void]$md.AppendLine('## Not measured here')
[void]$md.AppendLine()
[void]$md.AppendLine('- Startup with a large library (hundreds of themes) and on HDD/low-end CPUs.')
[void]$md.AppendLine('- Island/dock animation frame times and GPU use (needs the mods enabled in the live session).')
[void]$md.AppendLine('- ModHost cost while injected into explorer.exe and other processes (would alter the live session).')
Set-Content (Join-Path $root 'docs\PERF.md') $md.ToString() -Encoding utf8
Write-Host "Wrote docs\PERF.md"
