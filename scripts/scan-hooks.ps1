<#
.SYNOPSIS
  Static scan: fails (exit 1) if any Themify source outside mods/ installs a low-level keyboard/mouse hook
  (SetWindowsHookEx with WH_KEYBOARD_LL / WH_MOUSE_LL, or the raw values 13 / 14). Low-level hooks add input
  latency to the whole session, so Themify must not hold one.
#>
param([string]$Root = (Split-Path $PSScriptRoot -Parent))
$root = (Resolve-Path $Root).Path
$exts = '*.cs', '*.cpp', '*.c', '*.h', '*.hpp', '*.ps1'
$skip = '\\(mods|Refrences|Themes|bin|obj|out|third_party|llvm-mingw|\.git)\\'
$files = Get-ChildItem $root -Recurse -File -Include $exts -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName.Substring($root.Length) -notmatch $skip -and $_.FullName -ne $PSCommandPath }

$hits = foreach ($f in $files) {
    $text = [IO.File]::ReadAllText($f.FullName)
    # Hook calls whose argument list (up to the first ';') names an LL hook id, either symbolically or as 13/14.
    foreach ($m in [regex]::Matches($text, 'SetWindowsHookEx[AW]?\s*\(([^;]*)', 'Singleline')) {
        if ($m.Groups[1].Value -match 'WH_(KEYBOARD|MOUSE)_LL|^\s*(13|14)\s*,|\(\s*int\s*\)\s*(13|14)') {
            $line = ($text.Substring(0, $m.Index) -split "`n").Count
            "$($f.FullName.Substring($root.Length + 1)):$line"
        }
    }
}

Write-Host "Scanned $(@($files).Count) source files (excluding mods/, third_party, build output)."
if ($hits) {
    Write-Host "FAIL: low-level input hooks found:" -ForegroundColor Red
    $hits | ForEach-Object { Write-Host "  $_" }
    exit 1
}
Write-Host 'PASS: no SetWindowsHookEx(WH_KEYBOARD_LL|WH_MOUSE_LL) outside mods/.' -ForegroundColor Green
exit 0
