<#
.SYNOPSIS
  Builds everything from a clean checkout and stages a runnable layout in out\Themify\.
  Runs every step, prints a summary table, exits 1 if any step failed.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\build-all.ps1
#>
param([string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$stage = Join-Path $root 'out\Themify'
$vcvars = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat'
$results = New-Object System.Collections.Generic.List[object]

function Invoke-Step([string]$Name, [scriptblock]$Body) {
    Write-Host "`n=== $Name ===" -ForegroundColor Cyan
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $status = 'PASS'; $detail = ''
    try {
        $detail = & $Body
        if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "exit code $LASTEXITCODE" }
    } catch {
        $status = 'FAIL'; $detail = $_.Exception.Message
        Write-Host "FAILED: $Name - $detail" -ForegroundColor Red
    }
    $global:LASTEXITCODE = 0
    $results.Add([pscustomobject]@{ Step = $Name; Status = $status; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1); Detail = "$detail" })
}

function Invoke-Native([string]$Exe, [string[]]$ArgList) {
    & $Exe @ArgList | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$Exe exited with $LASTEXITCODE" }
}

Push-Location $root
try {
    Invoke-Step 'dotnet build Themify.sln' {
        Invoke-Native 'dotnet' @('build', 'Themify.sln', '-c', $Configuration, '-nologo', '-v', 'minimal')
    }

    Invoke-Step 'native engine + recovery (CMake/Ninja, VS x64)' {
        if (-not (Test-Path $vcvars)) { throw "VS 2022 Build Tools not found: $vcvars" }
        if (-not (Test-Path 'native\CMakeLists.txt')) { throw 'native\CMakeLists.txt missing (ws/engine not merged?)' }
        $cmd = "call `"$vcvars`" >nul && cmake -S native -B out\native -G Ninja -DCMAKE_BUILD_TYPE=$Configuration && cmake --build out\native"
        cmd /c $cmd | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "cmake failed with $LASTEXITCODE" }
    }

    Invoke-Step 'modhost (native/modhost/build.ps1)' {
        if (-not (Test-Path 'native\modhost\build.ps1')) { throw 'native\modhost\build.ps1 missing (ws/modhost not merged?)' }
        Invoke-Native 'powershell' @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'native\modhost\build.ps1')
    }

    Invoke-Step "stage $stage" {
        if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
        New-Item -ItemType Directory $stage | Out-Null
        $missing = @(); $notes = @()

        $app = Get-ChildItem 'src\Themify.App\bin' -Recurse -Filter 'Themify.exe' -ErrorAction SilentlyContinue |
            Where-Object FullName -like "*\$Configuration\*" | Sort-Object LastWriteTime | Select-Object -Last 1
        $desk = Get-ChildItem 'src\Themify.Desktop\bin' -Recurse -Filter 'Themify.Desktop.exe' -ErrorAction SilentlyContinue |
            Where-Object FullName -like "*\$Configuration\*" | Sort-Object LastWriteTime | Select-Object -Last 1

        if ($app) { Copy-Item "$($app.DirectoryName)\*" $stage -Recurse -Force } else { $missing += 'Themify.exe' }
        if ($desk) {
            foreach ($f in Get-ChildItem $desk.DirectoryName -Recurse -File) {
                $rel = $f.FullName.Substring($desk.DirectoryName.Length + 1)
                $dst = Join-Path $stage $rel
                if (Test-Path $dst) {
                    if ((Get-FileHash $dst).Hash -eq (Get-FileHash $f.FullName).Hash) { continue }
                    # Shared dependency with different bits: keep the higher file version.
                    $a = [version]((Get-Item $dst).VersionInfo.FileVersionRaw); $b = [version]($f.VersionInfo.FileVersionRaw)
                    $notes += "conflict $rel (app $a, desktop $b)"
                    if ($b -le $a) { continue }
                }
                New-Item -ItemType Directory (Split-Path $dst) -Force | Out-Null
                Copy-Item $f.FullName $dst -Force
            }
        } else { $missing += 'Themify.Desktop.exe' }

        foreach ($n in 'ThemifyEngine.exe', 'ThemifyRecovery.exe') {
            $f = Get-ChildItem 'out\native' -Recurse -Filter $n -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($f) { Copy-Item $f.FullName $stage } else { $missing += $n }
        }

        # Modhost outputs: build.ps1 writes out\modhost (out\modhost-test holds test mods and must not be staged).
        $mh = Get-Item 'out\modhost\ThemifyModHost.exe', 'out\modhost\themify_modrt.dll' -ErrorAction SilentlyContinue
        foreach ($n in 'ThemifyModHost.exe', 'themify_modrt.dll') {
            $f = $mh | Where-Object Name -eq $n | Select-Object -Last 1
            if ($f) { Copy-Item $f.FullName $stage } else { $missing += $n }
        }
        $modDir = $mh | Where-Object Name -eq 'themify_modrt.dll' | Select-Object -Last 1 | ForEach-Object { Join-Path $_.DirectoryName 'mods' }
        $mods = if ($modDir -and (Test-Path $modDir)) { Get-ChildItem $modDir -Filter *.dll } else { @() }
        New-Item -ItemType Directory "$stage\mods" -Force | Out-Null
        # The host also needs each mod's <id>.defaults.json and mods.json next to the dlls.
        if ($mods) { Copy-Item "$modDir\*" "$stage\mods" -Recurse } else { $missing += 'mods\*.dll' }

        New-Item -ItemType Directory "$stage\catalog" -Force | Out-Null
        $cat = Get-ChildItem 'catalog' -Filter *.json -ErrorAction SilentlyContinue
        if ($cat) { $cat | Copy-Item -Destination "$stage\catalog" } else { $missing += 'catalog\*.json' }

        $notes | ForEach-Object { Write-Host "  note: $_" -ForegroundColor Yellow }
        if ($missing) { throw "missing: $($missing -join ', ')" }
        "$(@($mods).Count) mods, $(@($cat).Count) catalog files, $(@($notes).Count) dll conflicts"
    }
} finally { Pop-Location }

Write-Host "`n=== Build summary ===" -ForegroundColor Cyan
$results | Format-Table -AutoSize -Wrap | Out-Host
$failed = @($results | Where-Object Status -eq 'FAIL').Count
if ($failed) { Write-Host "$failed step(s) FAILED" -ForegroundColor Red; exit 1 }
Write-Host "All steps passed. Layout: $stage" -ForegroundColor Green
exit 0
