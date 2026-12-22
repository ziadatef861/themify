<#
.SYNOPSIS
  Runs every test suite and prints pass/fail/skip counts per suite. Exit 1 if any suite failed.
  Expects scripts\build-all.ps1 to have run (integration tests use out\Themify, ctest uses out\native).
#>
param([string]$Configuration = 'Release')

$root = Split-Path $PSScriptRoot -Parent
$vcvars = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat'
$rows = New-Object System.Collections.Generic.List[object]

function Add-Row($Suite, $Passed, $Failed, $Skipped, $Ok, $Note = '') {
    $rows.Add([pscustomobject]@{ Suite = $Suite; Passed = $Passed; Failed = $Failed; Skipped = $Skipped
        Result = $(if ($Ok) { 'PASS' } else { 'FAIL' }); Note = $Note })
}

Push-Location $root
try {
    Write-Host "`n=== ctest (native) ===" -ForegroundColor Cyan
    if (Test-Path 'out\native\CTestTestfile.cmake') {
        $lines = cmd /c "call `"$vcvars`" >nul 2>&1 && ctest --test-dir out\native --output-on-failure" 2>&1
        $lines | Out-Host
        $ok = $LASTEXITCODE -eq 0
        $m = $lines | Select-String '(\d+)% tests passed, (\d+) tests failed out of (\d+)' | Select-Object -Last 1
        if ($m) { $g = $m.Matches[0].Groups; Add-Row 'native (ctest)' ([int]$g[3].Value - [int]$g[2].Value) $g[2].Value 0 $ok }
        else { Add-Row 'native (ctest)' '-' '-' '-' $false 'no ctest summary' }
    } else { Add-Row 'native (ctest)' '-' '-' '-' $false 'out\native not configured: run build-all.ps1' }

    Write-Host "`n=== native/modhost/test.ps1 ===" -ForegroundColor Cyan
    if (Test-Path 'native\modhost\test.ps1') {
        $lines = powershell -NoProfile -ExecutionPolicy Bypass -File native\modhost\test.ps1 2>&1
        $lines | Out-Host
        $ok = $LASTEXITCODE -eq 0
        # test.ps1 ends with "<n> checks, <m> failed".
        $m = $lines | Select-String '(\d+) checks, (\d+) failed' | Select-Object -Last 1
        $pass = '-'; $fail = '-'
        if ($m) { $fail = [int]$m.Matches[0].Groups[2].Value; $pass = [int]$m.Matches[0].Groups[1].Value - $fail }
        Add-Row 'modhost (test.ps1)' $pass $fail 0 $ok "exit $LASTEXITCODE"
    } else { Add-Row 'modhost (test.ps1)' '-' '-' '-' $false 'native\modhost\test.ps1 missing' }

    # One dotnet test run per test project, so counts are per suite. Runs after modhost/test.ps1:
    # the integration mod test uses out\modhost-test built by it.
    $projects = dotnet sln Themify.sln list | Where-Object { $_ -match '^tests\\.*\.csproj$' }
    foreach ($p in $projects) {
        Write-Host "`n=== dotnet test $p ===" -ForegroundColor Cyan
        dotnet test $p -c $Configuration --nologo 2>&1 | Tee-Object -Variable lines | Out-Host
        $ok = $LASTEXITCODE -eq 0
        $sum = $lines | Select-String 'Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+)' | Select-Object -Last 1
        if ($sum) { $g = $sum.Matches[0].Groups; Add-Row (Split-Path $p -Leaf) $g[2].Value $g[1].Value $g[3].Value $ok }
        else { Add-Row (Split-Path $p -Leaf) '-' '-' '-' $false 'no test summary (build error?)' }
    }

    Write-Host "`n=== scan-hooks ===" -ForegroundColor Cyan
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts\scan-hooks.ps1 | Out-Host
    $ok = $LASTEXITCODE -eq 0
    Add-Row 'static: no LL hooks' $(if ($ok) { 1 } else { 0 }) $(if ($ok) { 0 } else { 1 }) 0 $ok
} finally { Pop-Location }

Write-Host "`n=== Test summary ===" -ForegroundColor Cyan
$rows | Format-Table -AutoSize | Out-Host
$bad = @($rows | Where-Object Result -eq 'FAIL').Count
if ($bad) { Write-Host "$bad suite(s) FAILED" -ForegroundColor Red; exit 1 }
Write-Host 'All suites passed.' -ForegroundColor Green
exit 0
