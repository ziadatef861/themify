# Checks every symbol name the real mods hook (WindhawkUtils::SYMBOL_HOOK) against
# the symbols Themify's runtime resolves from this machine's modules (public PDBs
# from the Microsoft symbol server). Nothing is injected anywhere: modules are
# mapped into symcheck.exe without running them. Needs network on first run.
param([string]$Out = (Join-Path $PSScriptRoot '..\..\out\modhost-test'))
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Out = (Resolve-Path $Out).Path
$bin = Join-Path $repo 'tools\llvm-mingw\toolchain\bin'
& "$bin\clang++.exe" -target x86_64-w64-mingw32 -O2 -municode "$PSScriptRoot\symcheck.cpp" "$Out\obj\libthemify_modrt.dll.a" -static -o "$Out\symcheck.exe"
if ($LASTEXITCODE) { throw 'symcheck build failed' }

$guid = [guid]::NewGuid().ToString('N')
$env:THEMIFY_MODS_REGROOT = "Software\ThemifyTest\$guid"   # no mods enabled: the runtime stays idle
$env:THEMIFY_DATA_DIR = Join-Path $Out 'symdata'           # persistent PDB/symbol cache for reruns
$sys = "$env:SystemRoot\System32"
# Translucent Windows hooks the side-by-side comctl32 v6, not System32's v5.82.
$cc6 = Get-ChildItem "$env:SystemRoot\WinSxS" -Directory -Filter 'amd64_microsoft.windows.common-controls_6595b64144ccf1df_6.0.*' |
    Sort-Object { [version]($_.Name -split '_')[3] } | Select-Object -Last 1
$modules = @("$($cc6.FullName)\comctl32.dll", "$env:SystemRoot\SystemApps\MicrosoftWindows.Client.Core_cw5n1h2txyewy\Taskbar.View.dll", "$env:SystemRoot\explorer.exe",
    "$sys\dui70.dll", "$sys\uxtheme.dll", "$sys\user32.dll", "$sys\comctl32.dll", "$sys\ExplorerFrame.dll", "$sys\winbrand.dll", "$sys\comdlg32.dll") |
    Where-Object { Test-Path $_ }
try { & "$Out\symcheck.exe" @modules | ForEach-Object { Write-Host "  $_" } }
finally {
    Remove-Item -Recurse -Force "HKCU:\Software\ThemifyTest\$guid" -ErrorAction SilentlyContinue
    if (-not (Get-ChildItem 'HKCU:\Software\ThemifyTest' -ErrorAction SilentlyContinue)) { Remove-Item 'HKCU:\Software\ThemifyTest' -ErrorAction SilentlyContinue }
}

$known = New-Object 'System.Collections.Generic.HashSet[string]'
foreach ($f in Get-ChildItem "$env:THEMIFY_DATA_DIR\symbols\cache" -Filter *.txt -ErrorAction SilentlyContinue) {
    foreach ($line in [IO.File]::ReadAllLines($f.FullName)) {
        $c = $line.Split("`t")
        if ($c.Count -ge 3) { [void]$known.Add($c[1]); [void]$known.Add($c[2]) }
    }
}
$total = 0; $missingAll = 0
foreach ($f in Get-ChildItem "$repo\mods" -Filter *.wh.cpp) {
    $text = [IO.File]::ReadAllText($f.FullName)
    $names = @()
    foreach ($block in [regex]::Matches($text, 'SYMBOL_HOOK\s+\w+\[\]\s*=\s*\{(.*?)\n\s*\};', 'Singleline')) {
        foreach ($s in [regex]::Matches($block.Groups[1].Value, 'LR"\((.*?)\)"|L"((?:[^"\\]|\\.)*)"')) {
            $n = if ($s.Groups[1].Success) { $s.Groups[1].Value } else { $s.Groups[2].Value }
            # 32-bit alternatives in #else branches are not used by x64 builds.
            if ($n -match '__stdcall|__thiscall' -or $n -match '^_\w+@\d+$') { continue }
            $names += $n
        }
    }
    if (-not $names) { continue }
    $missing = @($names | Where-Object { -not $known.Contains($_) })
    $total += $names.Count; $missingAll += $missing.Count
    Write-Host ('{0}: {1}/{2} symbols resolved' -f $f.BaseName.Replace('.wh', ''), ($names.Count - $missing.Count), $names.Count)
    foreach ($m in $missing) { Write-Host "    missing: $m" }
}
Write-Host "symbols: $($total - $missingAll)/$total resolved on this OS build"
