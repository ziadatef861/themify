# Mod host tests. Everything runs against ThemifyTestTarget-<run>.exe and an isolated
# registry root (HKCU\Software\ThemifyTest\modhostrun-<guid>) and data dir; the real mods
# are never enabled or injected. The AppContainer checks run the target in a test
# AppContainer profile that is deleted afterwards.
param([switch]$SkipNetwork, [switch]$KeepData)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$tests = Join-Path $repo 'tests\modhost'
$out = Join-Path $repo 'out\modhost-test'
$bin = Join-Path $repo 'tools\llvm-mingw\toolchain\bin'

& (Join-Path $PSScriptRoot 'build.ps1') -ModsDir (Join-Path $tests 'mods') -Out $out
$tgtDir = Join-Path $out 'target'
New-Item -ItemType Directory -Force $tgtDir | Out-Null
$common = @('-target', 'x86_64-w64-mingw32', '-O2', '-DUNICODE', '-D_UNICODE', '-D_WIN32_WINNT=0x0A00')
function Invoke-Tool($exe, [string[]]$a) { & $exe @a; if ($LASTEXITCODE) { throw "$exe failed" } }
# Per-run target name, registry root, data dir and AppContainer profile: mod host test runs in other worktrees
# (whose test mod targets ThemifyTestTarget.exe) neither inject into nor clean up this run.
$guid = [guid]::NewGuid().ToString('N')
$tn = "ThemifyTestTarget-$($guid.Substring(0, 8))"
Get-ChildItem $tgtDir -Filter 'ThemifyTestTarget*.exe' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
Invoke-Tool "$bin\clang++.exe" ($common + @('-municode', "$tests\testtarget.cpp", '-static', '-o', "$tgtDir\$tn.exe"))
$acl = "$out\aclaunch.exe"
Invoke-Tool "$bin\clang++.exe" ($common + @('-municode', "$tests\aclaunch.cpp", '-static', '-o', $acl, '-luserenv'))
foreach ($v in 1, 2) {
    $d = "$tgtDir\v$v"
    New-Item -ItemType Directory -Force $d | Out-Null
    Invoke-Tool "$bin\llvm-windres.exe" @("-DTESTLIB_BUILD=$v", "$tests\testlib.rc", '-o', "$d\ver.o")
    $def = if ($v -eq 2) { @('-DTESTLIB_V2') } else { @() }
    Invoke-Tool "$bin\clang++.exe" ($common + $def + @('-g', '-gcodeview', "$tests\testlib.cpp", "$d\ver.o", '-shared', '-static',
            '-o', "$d\ThemifyTestLib.dll", "-Wl,--pdb=$d\ThemifyTestLib.pdb"))
}

$regRoot = "Software\ThemifyTest\modhostrun-$guid"
$data = Join-Path $env:TEMP "ThemifyModHostRun-$guid"
$env:THEMIFY_MODS_REGROOT = $regRoot
$env:THEMIFY_DATA_DIR = $data
$hkRoot = "HKCU:\$regRoot"
$mod = 'themify-test-mod'
$selfMod = 'themify-test-selfhost'
$hostExe = Join-Path $out 'ThemifyModHost.exe'
$results = [ordered]@{}
$procs = @()
$childPids = @()

function Check($name, [bool]$ok, $detail = '') {
    $results[$name] = if ($ok) { 'PASS' } else { "FAIL $detail" }
    Write-Host ('{0,-58} {1}' -f $name, $results[$name])
}
function Wait-Until([scriptblock]$cond, [int]$ms = 20000) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $ms) { try { if (& $cond) { return $true } } catch {}; Start-Sleep -Milliseconds 200 }
    return $false
}
function Storage($name) { (Get-ItemProperty "$hkRoot\$mod\Storage" -ErrorAction SilentlyContinue).$name }
function SelfStorage($name) { (Get-ItemProperty "$hkRoot\$selfMod\Storage" -ErrorAction SilentlyContinue).$name }
function Status() { Get-Content "$data\mods\status.json" -Raw | ConvertFrom-Json }
function Set-Enabled($id, $v) { if (-not (Test-Path "$hkRoot\$id")) { New-Item -Force "$hkRoot\$id" | Out-Null }; Set-ItemProperty "$hkRoot\$id" Enabled $v -Type DWord }
function Start-Target($lib, [string[]]$extra = @()) {
    $state = Join-Path $data ("state-" + [guid]::NewGuid().ToString('N') + '.json')
    $p = Start-Process "$tgtDir\$tn.exe" -ArgumentList (@("`"$state`"", "`"$lib`"") + $extra) -PassThru -WindowStyle Hidden
    $script:procs += $p
    return [pscustomobject]@{ Proc = $p; State = $state }
}
function TargetState($t) { Get-Content $t.State -Raw | ConvertFrom-Json }

$acProfile = "Themify.ModHostTest.$($guid.Substring(0, 8))"
$acPid = $null
# Leftovers from interrupted earlier runs of this script only (other workstreams use ThemifyTest too). A run in another
# worktree may be live: only roots whose data dir is gone or idle for an hour are removed.
function Test-StaleRun($id) {
    $d = Get-Item (Join-Path $env:TEMP "ThemifyModHostRun-$id") -ErrorAction SilentlyContinue
    -not $d -or (Get-ChildItem $d.FullName -Recurse -File -ErrorAction SilentlyContinue | Measure-Object LastWriteTime -Maximum).Maximum -lt (Get-Date).AddHours(-1)
}
Get-ChildItem 'HKCU:\Software\ThemifyTest' -ErrorAction SilentlyContinue |
    Where-Object { $_.PSChildName -like 'modhostrun-*' -and (Test-StaleRun $_.PSChildName.Substring(11)) } |
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
# This run must not add anything under the real root.
$themifyKeys = @(Get-ChildItem 'HKCU:\Software\Themify' -Recurse -ErrorAction SilentlyContinue | ForEach-Object Name)
Get-ChildItem $env:TEMP -Directory -Filter 'ThemifyModHostRun-*' -ErrorAction SilentlyContinue |
    Where-Object { Test-StaleRun $_.Name.Substring(18) } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
Get-Process ThemifyModHost, ThemifyTestTarget* -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$out\*" } | Stop-Process -Force

New-Item -ItemType Directory -Force $data | Out-Null
try {
    New-Item -Force "$hkRoot\$mod\Settings" | Out-Null
    Set-ItemProperty "$hkRoot\$mod\Settings" intSetting 42 -Type DWord
    if (-not $SkipNetwork) { Set-ItemProperty "$hkRoot\$mod\Settings" netSymbols 1 -Type DWord }
    Set-ItemProperty "$hkRoot\$mod" Include "$tn.exe"  # the per-run name replaces the header's @include
    Set-Enabled $mod 1
    Set-Enabled $selfMod 0

    # --- built-in exclusions (Windhawk's critical / incompatible / games lists + Themify's own), by image path only
    function CheckPath($path) { ((& cmd /c "`"$hostExe`" --check `"$path`"") -join '').Trim() }
    $sysRoot = $env:SystemRoot
    $expect = [ordered]@{
        "$sysRoot\System32\dwm.exe" = 'critical'; "$sysRoot\SysWOW64\wermgr.exe" = 'critical'; "$sysRoot\System32\wbem\WmiPrvSE.exe" = 'critical'
        "$env:ProgramFiles\Oracle\VirtualBox\VirtualBox.exe" = 'incompatible'; 'C:\Program Files\Git\usr\bin\bash.exe' = 'incompatible'
        'D:\msys64\usr\bin\bash.exe' = 'incompatible'; 'C:\Program Files (x86)\Steam\steam.exe' = 'gameSafe'
        'C:\Program Files\Google\Play Games\x.exe' = 'gameSafe'; 'E:\Games\Foo\foo.exe' = 'gameSafe'
        'D:\Lib\steamapps\common\G\g.exe' = 'gameSafe'; 'C:\WindowsApps\Microsoft.MinecraftUWP_1.0_x64\m.exe' = 'gameSafe'
        'C:\Apps\Themify.exe' = 'themify'; 'C:\Apps\ThemifyEngine.exe' = 'themify'; "$out\anything.exe" = 'themify'
        "$sysRoot\notepad.exe" = 'inject'; "$sysRoot\System32\cmd.exe" = 'inject'; 'C:\Program Files\EAX\x.exe' = 'inject'
    }
    $bad = @($expect.GetEnumerator() | Where-Object { (CheckPath $_.Key) -ne $_.Value } | ForEach-Object { "$($_.Key) -> $(CheckPath $_.Key)" })
    Check 'built-in exclusion lists (critical/incompatible/games/Themify)' (-not $bad.Count) ($bad -join '; ')
    Set-ItemProperty $hkRoot InjectIntoCriticalProcesses 1 -Type DWord
    Set-ItemProperty $hkRoot InjectIntoIncompatiblePrograms 1 -Type DWord
    Set-ItemProperty $hkRoot InjectIntoGames 1 -Type DWord
    Check 'InjectInto* settings lift the built-in lists (not Themify)' ((CheckPath "$sysRoot\System32\dwm.exe") -eq 'inject' -and
        (CheckPath 'D:\msys64\usr\bin\bash.exe') -eq 'inject' -and (CheckPath 'E:\Games\Foo\foo.exe') -eq 'inject' -and
        (CheckPath 'C:\Apps\Themify.exe') -eq 'themify')
    Remove-ItemProperty $hkRoot InjectIntoCriticalProcesses, InjectIntoIncompatiblePrograms, InjectIntoGames

    $libDir = "$tgtDir\lib"
    New-Item -ItemType Directory -Force $libDir | Out-Null
    Copy-Item "$tgtDir\v1\ThemifyTestLib.dll" $libDir -Force
    $lib = "$libDir\ThemifyTestLib.dll"
    $hostProc = Start-Process $hostExe -PassThru
    $t = Start-Target $lib

    # --- injection, init, settings, storage, hooks, symbols
    Check 'injection + Wh_ModInit called' (Wait-Until { (Storage initCount) -ge 1 -and (Storage afterInitCount) -ge 1 } 90000)
    Check 'Wh_ModAfterInit called after init' ((Storage afterInitCount) -eq 1)
    Check 'setting from registry (intSetting=42)' ((Storage s_int) -eq 42)
    Check 'default string setting' ((Storage s_str) -eq 'hello')
    Check 'default bool setting -> 1' ((Storage s_bool) -eq 1)
    Check 'default nested object setting (obj.inner/label)' ((Storage s_obj) -eq 11 -and (Storage s_label) -eq 'abc')
    Check 'indexed setting items[%d].target' ((Storage s_target) -eq 'first')
    Check 'indexed setting items[%d].styles[%d]' ((Storage s_style1) -eq 's1')
    Check 'array setting strings[%d]' ((Storage s_strings1) -eq 'x')
    Check 'absent setting without default -> 0' ((Storage s_missing) -eq 0)
    Check 'storage values round-trip + storage path' ((Storage storageOk) -eq 1 -and (Storage storagePath) -eq "$data\mods\$mod\storage")
    Check 'function hook takes effect' (Wait-Until { (TargetState $t).add -eq 105 })
    Check 'local PDB symbol hook (HookSymbols)' ((Storage symLocal) -eq 1 -and (Wait-Until { (TargetState $t).lib -eq 1010 }))
    if ($SkipNetwork) { $results['public PDB symbol (user32 RealDefWindowProcWorker)'] = 'UNVERIFIED (skipped)' }
    elseif ((Storage symUser32) -eq 1) { Check 'public PDB symbol (user32 RealDefWindowProcWorker)' $true }
    else { $results['public PDB symbol (user32 RealDefWindowProcWorker)'] = 'UNVERIFIED (download failed or offline)'; Write-Host 'public PDB symbol: UNVERIFIED' }
    Check 'status.json Running with target pid' (Wait-Until { $s = Status; $s.$mod.status -eq 'Running' -and $s.$mod.processes -contains $t.Proc.Id })
    Check 'Wh_Log written to mod log' ((Test-Path "$data\logs\mods\$mod.log") -and (Select-String -Quiet 'init in pid' "$data\logs\mods\$mod.log"))

    # --- settings change: named event, and registry write alone
    Set-ItemProperty "$hkRoot\$mod\Settings" intSetting 7 -Type DWord
    $ev = [Threading.EventWaitHandle]::OpenExisting("Local\Themify.Mod.$mod.SettingsChanged")
    [void]$ev.Set(); $ev.Dispose()
    Check 'settings change -> Wh_ModSettingsChanged' (Wait-Until { (Storage settingsChangedCount) -ge 1 -and (Storage s_int) -eq 7 })

    # --- per-mod Include / Exclude overrides (HKCU\<root>\<id>\Include|Exclude, pipe-separated)
    Set-ItemProperty "$hkRoot\$mod" Exclude "Other.exe | $tn.exe"
    Check 'Exclude override unloads the mod from a matching process' (Wait-Until { -not (TargetState $t).rt })
    Remove-ItemProperty "$hkRoot\$mod" Exclude
    Set-ItemProperty "$hkRoot\$mod" Include 'NoSuchApp.exe'
    $o = Start-Target $lib
    Start-Sleep 3
    Check 'Include override replaces the header @include' (-not (TargetState $o).rt -and -not (TargetState $t).rt)
    Set-ItemProperty "$hkRoot\$mod" Include "NoSuchApp.exe|$tn.exe"
    Check 'Include override match re-injects' (Wait-Until { (TargetState $t).rt -and (TargetState $o).rt })
    Set-ItemProperty "$hkRoot\$mod" Include "$tn.exe"
    Stop-Process -Id $o.Proc.Id -Force

    # --- new processes: an injected parent injects its children before they run (CreateProcessInternalW hook)
    $gitDir = "$tgtDir\Git\usr\bin"
    New-Item -ItemType Directory -Force $gitDir | Out-Null
    Copy-Item "$tgtDir\$tn.exe" $gitDir -Force
    $c1 = [pscustomobject]@{ State = (Join-Path $data 'state-child1.json') }
    $c2 = [pscustomobject]@{ State = (Join-Path $data 'state-child2.json') }
    $par = Start-Target $lib @('--spawn', "$tgtDir\$tn.exe", $c1.State, '--spawn', "$gitDir\$tn.exe", $c2.State)
    $kids = @()
    if (Wait-Until { (TargetState $par).children.Count -eq 2 } 30000) { $kids = @((TargetState $par).children) }
    $script:childPids = $kids
    Check 'injected parent spawns children' ($kids.Count -eq 2)
    Check 'child injected before its code ran (rt0, hook at entry)' (Wait-Until { (TargetState $c1).rt0 -and (TargetState $c1).add0 -eq 105 })
    Check 'early-injected child: status.json Running with its pid' (Wait-Until { $s = Status; $s.$mod.processes -contains (TargetState $c1).pid })
    Start-Sleep 2
    Check 'child under Git\usr\bin (MSYS) not injected by parent or host' ((Test-Path $c2.State) -and -not (TargetState $c2).rt -and
        (Status).$mod.skipped.incompatible -ge 1)
    Check 'host logs no injection for the early-injected child' (-not (Select-String -Quiet "\(pid $((TargetState $c1).pid)\)" "$data\logs\modhost.log"))

    # --- <root>\SafeMode=1: everything unloaded, nothing injected, status SafeMode; 0 restores
    Set-ItemProperty $hkRoot SafeMode 1 -Type DWord
    Check 'SafeMode unloads the mod from running targets' (Wait-Until { -not (TargetState $t).rt -and -not (TargetState $c1).rt })
    Check 'SafeMode: status.json SafeMode' (Wait-Until { (Status).$mod.status -eq 'SafeMode' })
    $sm = Start-Target $lib
    Start-Sleep 3
    Check 'SafeMode: new target not injected' (-not (TargetState $sm).rt)
    Set-ItemProperty $hkRoot SafeMode 0 -Type DWord
    Check 'SafeMode off re-injects (incl. a child of an injected parent)' (Wait-Until { (TargetState $t).rt -and (TargetState $sm).rt -and (TargetState $c1).rt })
    Stop-Process -Id $sm.Proc.Id -Force

    # --- <root>\GamingMode=1: no new injections, loaded runtimes stay; 0 resumes
    Set-ItemProperty $hkRoot GamingMode 1 -Type DWord
    Start-Sleep 2
    $gm = Start-Target $lib
    Start-Sleep 3
    Check 'GamingMode: new target not injected, running one keeps the mod' (-not (TargetState $gm).rt -and (TargetState $t).rt -and
        (Status).$mod.skipped.gamingMode -ge 1)
    Set-ItemProperty $hkRoot GamingMode 0 -Type DWord
    Check 'GamingMode off: pending target injected' (Wait-Until { (TargetState $gm).rt })
    Stop-Process -Id $gm.Proc.Id -Force

    # --- self-hosted mod in a ThemifyModHost.exe child
    Set-Enabled $selfMod 1
    Check 'self-hosted mod runs in ThemifyModHost child' (Wait-Until {
            $selfPid = SelfStorage selfHostPid
            $selfPid -and (Get-Process -Id $selfPid -ErrorAction SilentlyContinue).ProcessName -eq 'ThemifyModHost' -and $selfPid -ne $hostProc.Id
        })
    Check 'self-hosted child gets -tool-mod <id>' ((SelfStorage toolModArg) -eq 1)
    Check 'status.json self-hosted Running' (Wait-Until { $s = Status; $s.$selfMod.status -eq 'Running' -and $s.$selfMod.processes -contains (SelfStorage selfHostPid) })
    $selfPid = SelfStorage selfHostPid
    Set-Enabled $selfMod 0
    Check 'self-hosted child exits on disable' (Wait-Until { -not (Get-Process -Id $selfPid -ErrorAction SilentlyContinue) -and (SelfStorage selfHostUninit) -ge 1 })

    # --- self-hosted crash: restarts after 2 s, 4 s, 8 s, then Failed after the 4th exit
    New-Item -Force "$hkRoot\$selfMod\Settings" | Out-Null
    Set-ItemProperty "$hkRoot\$selfMod\Settings" crash 1 -Type DWord
    Set-Enabled $selfMod 1
    Check 'self-hosted crash loop -> Failed after 4 exits' (Wait-Until {
            $s = Status; $s.$selfMod.status -eq 'Failed' -and $s.$selfMod.error -like 'Self-hosted process exited 4 times in 5 minutes*' } 60000)
    Start-Sleep 3
    $starts = @(1..4 | ForEach-Object { [int64](SelfStorage "crashStart$_") -band 0xFFFFFFFF })
    $gaps = @(1..3 | ForEach-Object { ($starts[$_] - $starts[$_ - 1] + 0x100000000) % 0x100000000 })
    Check 'self-hosted restart backoff 2 s / 4 s / 8 s' ($gaps[0] -ge 1900 -and $gaps[1] -ge 3900 -and $gaps[2] -ge 7900 -and
        $gaps[1] -gt $gaps[0] -and $gaps[2] -gt $gaps[1]) "gaps $($gaps -join ', ') ms"
    Check 'self-hosted: no restart after Failed' ((SelfStorage crashStarts) -eq 4)
    Set-Enabled $selfMod 0
    Remove-ItemProperty "$hkRoot\$selfMod\Settings" crash

    # --- zero footprint: disable unloads the mod and frees the runtime
    Set-Enabled $mod 0
    Check 'disable -> Wh_ModBeforeUninit + Wh_ModUninit' (Wait-Until { (Storage uninitCount) -ge 1 -and (Storage beforeUninitCount) -ge 1 })
    Check 'hook removed after unload' (Wait-Until { (TargetState $t).add -eq 5 -and (TargetState $t).lib -eq 10 })
    Check 'zero footprint: runtime DLL freed in target' (Wait-Until { -not (TargetState $t).rt })
    Check 'zero footprint: runtime freed in early-injected child and its parent' (Wait-Until { -not (TargetState $c1).rt -and -not (TargetState $par).rt })
    Stop-Process -Id (@($par.Proc.Id) + $childPids) -Force -ErrorAction SilentlyContinue
    Check 'status.json Disabled' (Wait-Until { (Status).$mod.status -eq 'Disabled' })
    $other = Start-Target $lib
    Start-Sleep 3
    Check 'zero footprint: nothing injected while disabled' (-not (TargetState $other).rt)
    Stop-Process -Id $other.Proc.Id -Force

    # --- Windows-update awareness: module version/PDB changes -> re-resolve -> Failed when a symbol is gone
    Stop-Process -Id $t.Proc.Id -Force
    Start-Sleep 1
    Copy-Item "$tgtDir\v2\ThemifyTestLib.dll" $libDir -Force
    Set-Enabled $mod 1
    $t2 = Start-Target $lib
    Check 'changed module version -> Failed "Symbols unavailable"' (Wait-Until {
            $s = Status; $s.$mod.status -eq 'Failed' -and $s.$mod.error -eq 'Symbols unavailable for ThemifyTestLib.dll 1.0.0.2' })
    $cache = @(Get-ChildItem "$data\symbols\cache" -Filter 'ThemifyTestLib.pdb_*' | ForEach-Object Name)
    Check 'symbol cache keyed per module version' ($cache.Count -eq 2 -and ($cache -match '_1\.0\.0\.1_').Count -eq 1 -and ($cache -match '_1\.0\.0\.2_').Count -eq 1)
    Stop-Process -Id $t2.Proc.Id -Force

    # --- injection failure is remembered per process instance; Microsoft-signed-only processes are skipped
    # The mod is enabled only once both are up, so the DACL / mitigation is in place when they are evaluated.
    Set-Enabled $mod 0
    $deny = Start-Target $lib @('--deny-inject')
    $signed = Start-Target $lib @('--signed-only')
    [void](Wait-Until { (Test-Path $deny.State) -and (Test-Path $signed.State) })
    Set-Enabled $mod 1
    Check 'failed injection reported (injectFailed)' (Wait-Until { (Status).$mod.skipped.injectFailed -eq 1 })
    Check 'Microsoft-signed-only process skipped (signedOnly)' (Wait-Until { (Status).$mod.skipped.signedOnly -eq 1 })
    Set-ItemProperty $hkRoot ExcludedProcesses @('NoSuchApp.exe') -Type MultiString  # re-evaluates every process
    Start-Sleep 3
    Remove-ItemProperty $hkRoot ExcludedProcesses
    Start-Sleep 3
    $fails = @(Select-String "Injection into $tn.exe \(pid $($deny.Proc.Id)\) failed" "$data\logs\modhost.log").Count
    Check 'failed process instance never retried (logged once)' ($fails -eq 1) "$fails log lines"
    Check 'signed-only target not injected' (-not (TargetState $signed).rt)
    Stop-Process -Id $deny.Proc.Id, $signed.Proc.Id -Force

    # --- game-safe / anti-cheat: matching targets in a game folder or with an anti-cheat module are skipped.
    # The mod is enabled only after both targets are up, so the module list is complete when they are evaluated.
    Set-Enabled $mod 0
    $gameDir = "$tgtDir\steamapps\common\TestGame"
    New-Item -ItemType Directory -Force $gameDir, "$tgtDir\ac" | Out-Null
    Copy-Item "$tgtDir\$tn.exe" $gameDir -Force
    Copy-Item "$tgtDir\v1\ThemifyTestLib.dll" "$tgtDir\ac\BEClient_x64.dll" -Force
    $gState = Join-Path $data 'state-game.json'
    $game = Start-Process "$gameDir\$tn.exe" -ArgumentList "`"$gState`"", "`"$lib`"" -PassThru -WindowStyle Hidden
    $script:procs += $game
    $anti = Start-Target "$tgtDir\ac\BEClient_x64.dll"
    [void](Wait-Until { (Test-Path $gState) -and (TargetState $anti).lib -eq 10 })
    Set-Enabled $mod 1
    Check 'game folder target skipped (gameSafe)' (Wait-Until { (Status).$mod.skipped.gameSafe -eq 1 })
    Check 'anti-cheat module target skipped (antiCheat)' (Wait-Until { (Status).$mod.skipped.antiCheat -eq 1 })
    Start-Sleep 2
    Check 'game / anti-cheat targets not injected' (-not (Get-Content $gState -Raw | ConvertFrom-Json).rt -and -not (TargetState $anti).rt)
    Stop-Process -Id $game.Id, $anti.Proc.Id -Force
    Start-Sleep 1

    # --- crash-loop guard
    for ($i = 0; $i -lt 2; $i++) {
        $c = Start-Target $lib @('--crash-when-injected')
        [void](Wait-Until { $c.Proc.HasExited } 30000)
        Start-Sleep 2
    }
    Check 'crash-loop guard auto-disables the mod' (Wait-Until {
            $s = Status
            (Get-ItemProperty "$hkRoot\$mod").Enabled -eq 0 -and $s.$mod.status -eq 'Failed' -and
            $s.$mod.error -eq "Auto-disabled after repeated crashes of $tn.exe" })
    $c = Start-Target $lib
    Start-Sleep 3
    Check 'crash-loop guard: no re-injection until re-enabled' (-not (TargetState $c).rt)
    Stop-Process -Id $c.Proc.Id -Force
    Check '--status prints status.json' ((& cmd /c "`"$hostExe`" --status") -join "`n" -match $mod)

    # --- AppContainer target (as ShellExperienceHost / SearchHost are): a real AppContainer process
    Copy-Item "$tgtDir\v1\ThemifyTestLib.dll" $libDir -Force
    $initBefore = [int](Storage initCount)
    $changedBefore = [int](Storage settingsChangedCount)
    $uninitBefore = [int](Storage uninitCount)
    $acT = [pscustomobject]@{ State = (Join-Path $data 'state-ac.json') }
    $acPid = [int](& $acl $acProfile "rx:$tgtDir" "rw:$data" -- "$tgtDir\$tn.exe" $acT.State $lib)
    Check 'AppContainer test process runs in an AppContainer' (Wait-Until { (TargetState $acT).ac })
    Set-Enabled $mod 1  # re-enable after the crash-loop guard
    Check 'AppContainer: runtime injected + Wh_ModInit' (Wait-Until { (TargetState $acT).rt -and [int](Storage initCount) -gt $initBefore } 60000)
    Check 'AppContainer: hook takes effect' (Wait-Until { (TargetState $acT).add -eq 105 })
    Check 'AppContainer: status.json Running with its pid' (Wait-Until { $s = Status; $s.$mod.status -eq 'Running' -and $s.$mod.processes -contains $acPid })
    Set-ItemProperty "$hkRoot\$mod\Settings" intSetting 9 -Type DWord
    Check 'AppContainer: setting change delivered' (Wait-Until { [int](Storage settingsChangedCount) -gt $changedBefore -and (Storage s_int) -eq 9 })
    Check 'AppContainer: mod log written' (Select-String -Quiet "init in pid $($acPid)\b" "$data\logs\mods\$mod.log")

    # --- --unload-all: every injected runtime and self-hosted child is unloaded, status.json updated
    $u = Start-Target $lib
    Check 'second target injected' (Wait-Until { (TargetState $u).rt })
    Set-Enabled $selfMod 1
    Check 'self-hosted child running' (Wait-Until { (Status).$selfMod.status -eq 'Running' })
    $selfPid = SelfStorage selfHostPid
    Start-Process $hostExe -ArgumentList '--unload-all' -Wait
    Check '--unload-all stops the host' (Wait-Until { $hostProc.HasExited } 15000)
    Check '--unload-all unloads the runtime from targets' (Wait-Until { -not (TargetState $u).rt })
    Check '--unload-all unloads the AppContainer target' (Wait-Until { -not (TargetState $acT).rt -and [int](Storage uninitCount) -ge $uninitBefore + 2 })
    Check '--unload-all stops self-hosted children' (Wait-Until { -not (Get-Process -Id $selfPid -ErrorAction SilentlyContinue) })
    Check '--unload-all: status.json has no running mods' (Wait-Until {
            $s = Status
            -not @($s.PSObject.Properties | Where-Object { $_.Value.status -eq 'Running' -or $_.Value.processes.Count }).Count })
    Stop-Process -Id $u.Proc.Id, $acPid -Force
    $acPid = $null

    $hostProc = Start-Process $hostExe -PassThru
    Start-Sleep 2
    & $hostExe --exit
    Check '--exit stops the host' (Wait-Until { $hostProc.HasExited } 15000)
} finally {
    foreach ($p in $procs) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
    foreach ($c in $script:childPids) { Stop-Process -Id $c -Force -ErrorAction SilentlyContinue }
    # Unload-all is scoped to the test registry root: a live host's runtimes are not signalled.
    Start-Process $hostExe -ArgumentList '--unload-all' -Wait
    Get-Process ThemifyModHost -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $hostExe } | Stop-Process -Force -ErrorAction SilentlyContinue
    if ($acPid) { Stop-Process -Id $acPid -Force -ErrorAction SilentlyContinue; Start-Sleep 1 }
    & $acl --delete $acProfile
    Remove-Item -Recurse -Force $hkRoot -ErrorAction SilentlyContinue
    if (-not (Get-ChildItem 'HKCU:\Software\ThemifyTest' -ErrorAction SilentlyContinue)) { Remove-Item 'HKCU:\Software\ThemifyTest' -ErrorAction SilentlyContinue }
    Start-Sleep 1
    if ($KeepData) { Write-Host "Data kept in $data" } else { Remove-Item -Recurse -Force $data -ErrorAction SilentlyContinue }
}

if (-not $SkipNetwork) {
    Write-Host ''
    Write-Host 'Real mods: symbol names vs. this OS build (informational)'
    & (Join-Path $tests 'symcheck.ps1') -Out $out
}

$added = @(Get-ChildItem 'HKCU:\Software\Themify' -Recurse -ErrorAction SilentlyContinue | ForEach-Object Name | Where-Object { $_ -notin $themifyKeys })
Check 'no keys left under HKCU\Software\Themify' (-not $added.Count) ($added -join ', ')
Check 'test registry root removed' (-not (Test-Path $hkRoot))

$failed = @($results.GetEnumerator() | Where-Object { $_.Value -like 'FAIL*' })
Write-Host ''
Write-Host "$($results.Count) checks, $($failed.Count) failed"
if ($failed.Count) { exit 1 }
