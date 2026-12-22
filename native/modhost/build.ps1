# Builds the mod host with the pinned llvm-mingw toolchain:
#   <Out>\ThemifyModHost.exe, <Out>\themify_modrt.dll,
#   <Out>\mods\<id>.dll, <id>.defaults.json, mods.json
# Mod sources are compiled unchanged; flags come from each mod's header.
param(
    [string]$ModsDir = (Join-Path $PSScriptRoot '..\..\mods'),
    [string]$Out = (Join-Path $PSScriptRoot '..\..\out\modhost'),
    [string[]]$Only,          # build only these mod ids
    [switch]$Force,
    [int]$Jobs = [Math]::Max(1, [Math]::Min(4, [Environment]::ProcessorCount / 2))
)
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$tools = Join-Path $repo 'tools\llvm-mingw'
$bin = Join-Path $tools 'toolchain\bin'
if (-not (Test-Path (Join-Path $bin 'clang++.exe')) -or -not (Test-Path (Join-Path $tools 'cppwinrt\winrt\base.h'))) {
    & (Join-Path $repo 'tools\fetch-llvm-mingw.ps1')
}
$clangxx = Join-Path $bin 'clang++.exe'
$clang = Join-Path $bin 'clang.exe'
$src = Join-Path $PSScriptRoot 'src'
$inc = Join-Path $PSScriptRoot 'include'
$mh = Join-Path $PSScriptRoot 'third_party\minhook\src'
New-Item -ItemType Directory -Force $Out, "$Out\mods", "$Out\obj" | Out-Null
$Out = (Resolve-Path $Out).Path
$ModsDir = (Resolve-Path $ModsDir).Path

$common = @('-target', 'x86_64-w64-mingw32', '-O2', '-DUNICODE', '-D_UNICODE', '-DWINVER=0x0A00', '-D_WIN32_WINNT=0x0A00',
    '-DNTDDI_VERSION=0x0A000008', '-D__USE_MINGW_ANSI_STDIO=0')

function Invoke-Tool($exe, [string[]]$argList) {
    & $exe @argList
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($exe)) failed ($LASTEXITCODE)" }
}

function Test-Stale($target, [string[]]$inputs) {
    if ($Force -or -not (Test-Path $target)) { return $true }
    $t = (Get-Item $target).LastWriteTimeUtc
    foreach ($i in $inputs) { if ((Get-Item $i).LastWriteTimeUtc -gt $t) { return $true } }
    return $false
}

# ---------------------------------------------------------------- runtime + host
$rtInputs = @(Get-ChildItem $src, $inc, (Join-Path $PSScriptRoot 'third_party\minhook') -Recurse -File | ForEach-Object FullName)
$rtDll = Join-Path $Out 'themify_modrt.dll'
$implib = Join-Path $Out 'obj\libthemify_modrt.dll.a'
if (Test-Stale $rtDll $rtInputs) {
    Write-Host 'Building themify_modrt.dll'
    $objs = @()
    foreach ($c in 'buffer.c', 'hook.c', 'trampoline.c', 'hde\hde64.c') {
        $o = Join-Path $Out ('obj\mh_' + [IO.Path]::GetFileNameWithoutExtension($c) + '.o')
        Invoke-Tool $clang ($common + @('-c', (Join-Path $mh $c), '-o', $o))
        $objs += $o
    }
    Invoke-Tool $clangxx ($common + @('-std=c++23', '-Wall', (Join-Path $src 'modrt.cpp')) + $objs +
        @('-shared', '-static', '-o', $rtDll, "-Wl,--out-implib,$implib", '-lwinhttp', '-lshell32', '-lole32'))
}
$hostExe = Join-Path $Out 'ThemifyModHost.exe'
if (Test-Stale $hostExe $rtInputs) {
    Write-Host 'Building ThemifyModHost.exe'
    Invoke-Tool $clangxx ($common + @('-std=c++23', '-Wall', '-municode', '-mwindows', (Join-Path $src 'host.cpp'),
        '-static', '-o', $hostExe, '-lshell32', '-lole32', '-luserenv'))
}

# ---------------------------------------------------------------- metadata + settings defaults

function Read-ModHeader([string]$text) {
    $m = [regex]::Match($text, '// ==WindhawkMod==(.*?)// ==/WindhawkMod==', 'Singleline')
    if (-not $m.Success) { throw 'no ==WindhawkMod== header' }
    $h = @{ include = @(); exclude = @(); architecture = @() }
    foreach ($line in $m.Groups[1].Value -split "`n") {
        if ($line -match '^\s*//\s*@([A-Za-z]+)\s+(.*?)\s*$') {
            $k = $Matches[1]; $v = $Matches[2]
            if ($k -in 'include', 'exclude', 'architecture') { $h[$k] += $v } elseif (-not $h.ContainsKey($k)) { $h[$k] = $v }
        }
    }
    return $h
}

# Minimal YAML reader for the ==WindhawkModSettings== subset: block maps and
# sequences, "- - " nesting, flow sequences of scalars, block scalars, quotes.
function New-Line($text) {
    $t = $text.TrimEnd()
    [pscustomobject]@{ Indent = $t.Length - $t.TrimStart().Length; Text = $t.TrimStart() }
}
function Test-SeqItem($l) { $l.Text -eq '-' -or $l.Text.StartsWith('- ') }
function Skip-Blank { while ($script:yi -lt $script:yl.Count -and ($script:yl[$script:yi].Text -eq '' -or $script:yl[$script:yi].Text.StartsWith('#'))) { $script:yi++ } }

function ConvertFrom-YamlScalar([string]$s) {
    if ($s.Length -ge 2 -and $s[0] -eq '"' -and $s[-1] -eq '"') {
        return @{ t = 's'; v = [regex]::Unescape($s.Substring(1, $s.Length - 2)) }
    }
    if ($s.Length -ge 2 -and $s[0] -eq "'" -and $s[-1] -eq "'") { return @{ t = 's'; v = $s.Substring(1, $s.Length - 2).Replace("''", "'") } }
    if ($s -match '^(?i:true|false)$') { return @{ t = 'i'; v = [int]($s -ieq 'true') } }
    if ($s -match '^-?\d+$') { return @{ t = 'i'; v = [int]$s } }
    return @{ t = 's'; v = $s }
}

function Split-Flow([string]$inner) {
    $items = @(); $cur = ''; $q = $null
    foreach ($ch in $inner.ToCharArray()) {
        if ($q) { $cur += $ch; if ($ch -eq $q) { $q = $null } }
        elseif ($ch -eq '"' -or $ch -eq "'") { $q = $ch; $cur += $ch }
        elseif ($ch -eq ',') { $items += $cur.Trim(); $cur = '' }
        else { $cur += $ch }
    }
    if ($cur.Trim() -ne '') { $items += $cur.Trim() }
    return $items
}

function Read-YamlNode([int]$parent) {
    Skip-Blank
    if ($script:yi -ge $script:yl.Count) { return $null }
    $l = $script:yl[$script:yi]
    if ($l.Indent -le $parent) { return $null }
    if (Test-SeqItem $l) { return Read-YamlSeq $l.Indent }
    return Read-YamlMap $l.Indent
}

function Read-YamlSeq([int]$c) {
    $items = New-Object System.Collections.ArrayList
    while ($true) {
        Skip-Blank
        if ($script:yi -ge $script:yl.Count) { break }
        $l = $script:yl[$script:yi]
        if ($l.Indent -ne $c -or -not (Test-SeqItem $l)) { break }
        if ($l.Text -eq '-') { $script:yi++ }
        else {
            # Re-read the rest of "- xxx" as a line indented past the dash.
            $rest = $l.Text.Substring(2)
            $script:yl[$script:yi] = [pscustomobject]@{ Indent = $c + 2 + ($rest.Length - $rest.TrimStart().Length); Text = $rest.TrimStart() }
            if (-not ($rest.TrimStart().StartsWith('- ')) -and $rest -notmatch '^\s*("[^"]*"|''[^'']*''|[^"''][^:]*?)\s*:(\s|$)') {
                $script:yi++
                [void]$items.Add((ConvertFrom-YamlScalar $rest.Trim()))
                continue
            }
        }
        [void]$items.Add((Read-YamlNode $c))
    }
    return @{ t = 'seq'; v = $items }
}

function Read-YamlMap([int]$c) {
    $map = [ordered]@{}
    while ($true) {
        Skip-Blank
        if ($script:yi -ge $script:yl.Count) { break }
        $l = $script:yl[$script:yi]
        if ($l.Indent -ne $c -or (Test-SeqItem $l)) { break }
        if ($l.Text -notmatch '^("([^"]*)"|''([^'']*)''|([^"''].*?))\s*:(\s+(.*))?$') { throw "YAML: cannot parse '$($l.Text)'" }
        $key = if ($Matches[2] -ne $null) { $Matches[2] } elseif ($Matches[3] -ne $null) { $Matches[3] } else { $Matches[4] }
        $val = if ($Matches[6]) { $Matches[6].Trim() } else { '' }
        $script:yi++
        if ($val -eq '') {
            Skip-Blank
            $n = if ($script:yi -lt $script:yl.Count) { $script:yl[$script:yi] } else { $null }
            $map[$key] = if ($n -and $n.Indent -eq $c -and (Test-SeqItem $n)) { Read-YamlSeq $c } else { Read-YamlNode $c }
        } elseif ($val -match '^[>|][-+]?$') {
            $parts = @()
            while ($script:yi -lt $script:yl.Count -and ($script:yl[$script:yi].Text -eq '' -or $script:yl[$script:yi].Indent -gt $c)) {
                $parts += $script:yl[$script:yi].Text; $script:yi++
            }
            $sep = if ($val[0] -eq '>') { ' ' } else { "`n" }
            $map[$key] = @{ t = 's'; v = (($parts | Where-Object { $_ -ne '' }) -join $sep) }
        } elseif ($val.StartsWith('[') -and $val.EndsWith(']')) {
            $items = New-Object System.Collections.ArrayList
            foreach ($s in (Split-Flow $val.Substring(1, $val.Length - 2))) { [void]$items.Add((ConvertFrom-YamlScalar $s)) }
            $map[$key] = @{ t = 'seq'; v = $items }
        } else {
            $map[$key] = ConvertFrom-YamlScalar $val
        }
    }
    return @{ t = 'map'; v = $map }
}

# Windhawk naming: object fields "a.b", arrays "a[0]", arrays of objects "a[0].b".
function Add-Defaults($node, [string]$name, $out) {
    if ($null -eq $node) { return }
    switch ($node.t) {
        'i' { $out[$name] = $node.v }
        's' { $out[$name] = $node.v }
        'seq' {
            $idx = 0
            foreach ($item in $node.v) {
                if ($null -eq $item) { $idx++; continue }
                if ($item.t -eq 'map') { Add-MapDefaults $item "$name." $out }
                elseif ($item.t -eq 'seq') {
                    foreach ($m in $item.v) { if ($m -and $m.t -eq 'map') { Add-MapDefaults $m "$name[$idx]." $out } }
                    $idx++
                } else { $out["$name[$idx]"] = $item.v; $idx++ }
            }
        }
    }
}
function Add-MapDefaults($map, [string]$prefix, $out) {
    foreach ($k in $map.v.Keys) { if (-not $k.StartsWith('$')) { Add-Defaults $map.v[$k] "$prefix$k" $out } }
}

function Get-SettingsDefaults([string]$text) {
    $m = [regex]::Match($text, '// ==WindhawkModSettings==\s*/\*(.*?)\*/', 'Singleline')
    $out = [ordered]@{}
    if (-not $m.Success) { return $out }
    $script:yl = New-Object System.Collections.ArrayList
    foreach ($line in ($m.Groups[1].Value -replace "`r", '') -split "`n") { [void]$script:yl.Add((New-Line $line)) }
    $script:yi = 0
    $root = Read-YamlNode -1
    if ($root -and $root.t -eq 'seq') { foreach ($item in $root.v) { if ($item -and $item.t -eq 'map') { Add-MapDefaults $item '' $out } } }
    return $out
}

function Write-Utf8($path, $text) { [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding($false))) }

# ---------------------------------------------------------------- mods
# The import library is rewritten with every runtime build; exports only change with windhawk_api.h.
$apiHeaders = @((Join-Path $inc 'windhawk_api.h'), (Join-Path $inc 'windhawk_utils.h'))
$meta = [ordered]@{}
$pending = @()
foreach ($f in Get-ChildItem $ModsDir -Filter *.wh.cpp | Sort-Object Name) {
    $text = [IO.File]::ReadAllText($f.FullName)
    $h = Read-ModHeader $text
    $id = $h.id
    $selfHosted = [bool]($h.include | Where-Object { $_ -ieq 'windhawk.exe' })
    $meta[$id] = [ordered]@{
        name = $h.name; description = $h.description; version = $h.version; author = $h.author; license = $h.license
        include = @($h.include); exclude = @($h.exclude); architecture = @($h.architecture)
        selfHosted = $selfHosted; source = $f.Name; dll = "$id.dll"
    }
    Write-Utf8 "$Out\mods\$id.defaults.json" ((Get-SettingsDefaults $text) | ConvertTo-Json -Depth 3 -Compress)
    if ($Only -and $id -notin $Only) { continue }
    $dll = "$Out\mods\$id.dll"
    if (-not (Test-Stale $dll (@($f.FullName) + $apiHeaders))) { continue }
    $objDir = "$Out\obj\$id"
    New-Item -ItemType Directory -Force $objDir | Out-Null
    $info = "$objDir\wh_mod_info.h"
    Write-Utf8 $info "#define WH_MOD_ID L`"$id`"`n#define WH_MOD_VERSION L`"$($h.version)`"`n"
    $opts = if ($h.compilerOptions) { $h.compilerOptions -split '\s+' | Where-Object { $_ } } else { @() }
    $argList = $common + @('-std=c++23', "-I$inc", "-I$tools\cppwinrt", '-include', $info, '-include', 'windhawk_api.h',
        '-x', 'c++', $f.FullName, '-x', 'none', '-shared', '-static', '-o', $dll, $implib) + $opts
    $pending += [pscustomobject]@{ Id = $id; Args = $argList; Log = "$objDir\build.log" }
}
Write-Utf8 "$Out\mods\mods.json" ($meta | ConvertTo-Json -Depth 4)

$failed = @()
$running = @()
$queue = [System.Collections.Queue]::new(@($pending))
function Complete-Job($j) {
    $j.Proc.WaitForExit()
    if ($j.Proc.ExitCode -ne 0) {
        $script:failed += $j.Item.Id
        Write-Host "FAILED $($j.Item.Id) (see $($j.Item.Log))"
        Get-Content $j.Item.Log | Select-String 'error' | Select-Object -First 15 | ForEach-Object { Write-Host "  $_" }
    } else { Write-Host "Built  $($j.Item.Id)" }
}
while ($queue.Count -or $running.Count) {
    while ($queue.Count -and $running.Count -lt $Jobs) {
        $item = $queue.Dequeue()
        Write-Host "Compiling $($item.Id)"
        $quoted = ($item.Args | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' '
        $p = Start-Process -FilePath $clangxx -ArgumentList $quoted -NoNewWindow -PassThru -RedirectStandardError $item.Log -RedirectStandardOutput "$($item.Log).out"
        $null = $p.Handle  # keep the handle so ExitCode is available
        $running += [pscustomobject]@{ Item = $item; Proc = $p }
    }
    $done = @($running | Where-Object { $_.Proc.HasExited })
    if (-not $done.Count) { Start-Sleep -Milliseconds 500; continue }
    foreach ($j in $done) { Complete-Job $j }
    $running = @($running | Where-Object { -not $_.Proc.HasExited })
}
if ($failed.Count) { throw "Mods failed to build: $($failed -join ', ')" }
Write-Host "Mod host built in $Out"
