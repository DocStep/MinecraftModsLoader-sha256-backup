<# : batch part - PowerShell treats this block as a comment
@echo off
setlocal
set "SCRIPT=%~f0"
set "MODPACK=%~1"
set "MCVER=%~2"
set "LOADER=%~3"
powershell -NoProfile -ExecutionPolicy Bypass -Command "iex ([IO.File]::ReadAllText($env:SCRIPT))"
echo.
pause
exit /b
#>

# =====================================================================
#  Minecraft mod downloader - MODRINTH MODPACK version
#  Takes a modpack link (https://modrinth.com/modpack/create.ultimate),
#  picks the pack version for your Minecraft version, downloads its
#  .mrpack and then every mod listed in it into .\Mods.
#  Mods bundled inside the pack (overrides/mods, e.g. CurseForge-only
#  mods) are extracted too.
#
#  A link to one exact pack version also works:
#    https://modrinth.com/modpack/create.ultimate/version/1.2.3
#
#  Usage:  Download_ModrinthModpack.bat                                   (asks)
#          Download_ModrinthModpack.bat https://modrinth.com/modpack/create.ultimate 1.21.1
#          Download_ModrinthModpack.bat create.ultimate 1.20.1 forge
# =====================================================================

# ------------------------------ SETTINGS ------------------------------
$ModsFolder     = 'Mods'       # folder next to this .bat, or a full path
$FailedFile     = 'failed.txt' # list of failed mods (next to this .bat)
$DefaultModpack = ''           # paste your modpack link here to skip the question
$Side           = 'client'     # client / server - skips mods the pack marks as unsupported on that side
$AllFiles       = $false       # $true = also get configs, resource packs, shader packs from the pack
                               #         (saved next to this .bat: .\config, .\resourcepacks, ...)
$ReleasesOnly   = $false       # $true = never fall back to beta/alpha pack versions
$DefaultLoader  = 'fabric'     # not used here (the pack decides the loader)
$WithDeps       = $false       # not used here (the pack already lists everything)
# ----------------------------------------------------------------------

$ErrorActionPreference = 'Stop'
$ProgressPreference    = 'SilentlyContinue'   # much faster downloads in Windows PowerShell
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$Root    = Split-Path -Parent $env:SCRIPT
$ModsDir = if ([IO.Path]::IsPathRooted($ModsFolder)) { $ModsFolder } else { Join-Path $Root $ModsFolder }
$Api     = 'https://api.modrinth.com/v2'
$Headers = @{ 'User-Agent' = 'mc-mod-downloader-bat/1.0' }

$Done    = @{}
$Stats   = @{ added = 0; same = 0; fail = 0 }
$Failed  = New-Object System.Collections.Generic.List[object]
$Source  = ''

# ============================ MODRINTH CORE ===========================
# Error codes:
#   NOT FOUND   no Modrinth project with this slug / name
#   NO MATCH    name search found only similar mods (closest one is shown)
#   NO LOADER   mod has no builds for your loader at all
#   NO VERSION  mod has builds for your loader, but not for your MC version
#   NO RELEASE  only beta/alpha builds exist and $ReleasesOnly = $true
#   DOWNLOAD    download failed or checksum mismatch
#   BAD LINK    direct link returned a web page instead of a .jar
#   NO SOURCE   table row has no link and no Modrinth slug
#   BAD PATH    unsafe file path inside the modpack (skipped)
#   API ERROR   network / Modrinth problem
function Write-Fail([string]$code, [string]$label, [string]$reason, [string]$retry = '', [int]$depth = 0) {
    $ind = '  ' * $depth
    Write-Host "$ind  ! [$code] $label - $reason" -ForegroundColor Red
    $Stats.fail++
    if (-not $retry) { $retry = $label }
    $Failed.Add([pscustomobject]@{ Code = $code; Label = $label; Reason = $reason; Retry = $retry })
}

function Invoke-Api([string]$Uri, $Headers) {
    # REST call with automatic wait on Modrinth rate limit (HTTP 429)
    for ($try = 1; ; $try++) {
        try { $r = Invoke-RestMethod -Uri $Uri -Headers $Headers; return $r }
        catch {
            $code = $null
            try { $code = [int]$_.Exception.Response.StatusCode } catch {}
            if ($code -ne 429 -or $try -ge 5) { throw }
            $wait = 15
            try { $w = [int]($_.Exception.Response.Headers['X-Ratelimit-Reset'] | Select-Object -First 1); if ($w -gt 0) { $wait = $w + 1 } } catch {}
            Write-Host "    (Modrinth rate limit - waiting $wait s)" -ForegroundColor DarkGray
            Start-Sleep -Seconds $wait
        }
    }
}

function Find-ModrinthProject([string]$query) {
    # search Modrinth by mod NAME; exact title match wins, otherwise best hit is only suggested
    $cats = @("categories:$loader")
    if ($loader -eq 'quilt') { $cats += 'categories:fabric' }
    $catF = '["' + ($cats -join '","') + '"]'
    # normalize: lowercase, drop trailing "(...)", & / and / n' / 'n' -> and, drop punctuation
    $norm = {
        param($s)
        $s = ([string]$s).ToLower() -replace '\s*\([^)]*\)\s*$', ''
        $t = $s -split '\s+' | ForEach-Object { if ($_ -in '&', 'and', 'n', "n'", "'n'", "'n") { 'and' } else { $_ } }
        (($t -join '') -replace '[^\p{L}\p{Nd}]', '')
    }
    # loose form also ignores a leading "create" ("Aeronautics: X" = "Create Aeronautics: X")
    $loose = { param($s) (& $norm $s) -replace '^create', '' }
    $q  = & $norm $query
    $ql = & $loose $query
    $guess = $null
    foreach ($facets in @("[[""project_type:mod""],$catF,[""versions:$mc""]]",
                          "[[""project_type:mod""],$catF]",
                          '[["project_type:mod"]]')) {
        $url  = "$Api/search?limit=10&query=$([uri]::EscapeDataString($query))&facets=$([uri]::EscapeDataString($facets))"
        $hits = @((Invoke-Api -Uri $url -Headers $Headers).hits | Where-Object { $_ })
        $exact = $hits | Where-Object { (& $norm $_.title) -eq $q -or (& $norm $_.slug) -eq $q } | Select-Object -First 1
        if (-not $exact -and $ql) { $exact = $hits | Where-Object { (& $loose $_.title) -eq $ql } | Select-Object -First 1 }
        if ($exact) { return [pscustomobject]@{ Slug = $exact.slug; Title = $exact.title; Exact = $true } }
        if (-not $guess -and $hits.Count -gt 0) { $guess = $hits[0] }
    }
    if ($guess) { return [pscustomobject]@{ Slug = $guess.slug; Title = $guess.title; Exact = $false } }
    return $null
}

function Get-ModrinthVersion([string]$id) {
    # returns @{ Version = <best build or $null>; PreOnly = <only beta/alpha exist> }
    $loaders = @($loader)
    if ($loader -eq 'quilt') { $loaders += 'fabric' }
    $l = [uri]::EscapeDataString('["' + ($loaders -join '","') + '"]')
    $g = [uri]::EscapeDataString('["' + $mc + '"]')
    $url  = "$Api/project/$([uri]::EscapeDataString($id))/version?loaders=$l&game_versions=$g"
    $resp = Invoke-Api -Uri $url -Headers $Headers
    $list = @(@($resp) | Where-Object { $_ } | Sort-Object date_published -Descending)
    $rel  = @($list | Where-Object { $_.version_type -eq 'release' })
    if ($rel.Count -gt 0) { return [pscustomobject]@{ Version = $rel[0]; PreOnly = $false } }
    if ($list.Count -gt 0 -and -not $ReleasesOnly) { return [pscustomobject]@{ Version = $list[0]; PreOnly = $false } }
    return [pscustomobject]@{ Version = $null; PreOnly = ($list.Count -gt 0) }
}

function Save-ModFile([string]$url, [string]$fileName, [string]$sha1, [string]$dir = $ModsDir) {
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $dest = Join-Path $dir $fileName
    if ((Test-Path $dest) -and $sha1 -and (Get-FileHash $dest -Algorithm SHA1).Hash -eq $sha1) {
        Write-Host "    = $fileName (already up to date)" -ForegroundColor DarkGray
        $Stats.same++
        return
    }
    $tmp = "$dest.part"
    Invoke-WebRequest -Uri $url -OutFile $tmp -Headers $Headers -UseBasicParsing
    if ($sha1 -and (Get-FileHash $tmp -Algorithm SHA1).Hash -ne $sha1) {
        Remove-Item $tmp -Force
        throw "checksum mismatch for $fileName"
    }
    Move-Item $tmp $dest -Force
    Write-Host "    + $fileName" -ForegroundColor Green
    $Stats.added++
}

function Get-MaxMc($list) {
    # highest release version (1.20.1, 1.21 ...) from a list, snapshots ignored
    $list | Where-Object { $_ -match '^\d+\.\d+(\.\d+)?$' } |
        Sort-Object { [version]$_ } -Descending | Select-Object -First 1
}

function Get-NoBuildReason([string]$id) {
    # why there is no build: returns @(code, reason)
    $loaders = @($loader)
    if ($loader -eq 'quilt') { $loaders += 'fabric' }
    $l    = [uri]::EscapeDataString('["' + ($loaders -join '","') + '"]')
    $pid_ = [uri]::EscapeDataString($id)
    try {
        $vers = @(@(Invoke-Api -Uri "$Api/project/$pid_/version?loaders=$l" -Headers $Headers) | Where-Object { $_ })
        if ($vers.Count -gt 0) {
            $top = Get-MaxMc ($vers | ForEach-Object { $_.game_versions })
            return @('NO VERSION', "no $loader build for MC $mc (latest $loader build: MC $top)")
        }
        $p   = Invoke-Api -Uri "$Api/project/$pid_" -Headers $Headers
        $top = Get-MaxMc @($p.game_versions)
        $has = (@($p.loaders) -join ', ')
        if ($top) { return @('NO LOADER', "no $loader builds at all (has: $has; up to MC $top)") }
        return @('NO LOADER', "no $loader builds at all (has: $has)")
    }
    catch { return @('NO VERSION', "no $loader build for MC $mc") }
}

function Install-Modrinth([string]$id, [string]$label, [int]$depth = 0, [switch]$NoSearch, [string]$parent = '') {
    $ind = '  ' * $depth
    $req = if ($parent) { " (required by $parent)" } else { '' }
    try { $r = Get-ModrinthVersion $id }
    catch {
        $code = $null
        try { $code = [int]$_.Exception.Response.StatusCode } catch {}
        if ($code -eq 404 -and $depth -eq 0 -and -not $NoSearch) {
            # not a slug - maybe it is the mod's name: search for it
            $found = $null
            try { $found = Find-ModrinthProject $id } catch {}
            if ($found -and $found.Exact) { Install-Modrinth $found.Slug "$label [$($found.Slug)]" 0 -NoSearch; return }
            if ($found) { Write-Fail 'NO MATCH' $label "no exact name match on Modrinth; closest: '$($found.Title)' (slug: $($found.Slug))" $id }
            else        { Write-Fail 'NOT FOUND' $label 'no Modrinth project with this name or slug' $id }
        }
        elseif ($code -eq 404) { Write-Fail 'NOT FOUND' $label "no Modrinth project '$id'$req" $id $depth }
        else                   { Write-Fail 'API ERROR' $label "$($_.Exception.Message)$req" $id $depth }
        return
    }
    $v = $r.Version
    if (-not $v) {
        if ($r.PreOnly) {
            Write-Fail 'NO RELEASE' $label "only beta/alpha builds for MC $mc ($loader); set `$ReleasesOnly = `$false to allow them$req" $id $depth
        } else {
            $why = Get-NoBuildReason $id
            Write-Fail $why[0] $label ($why[1] + $req) $id $depth
        }
        return
    }
    if ($Done.ContainsKey($v.project_id)) {
        Write-Host "$ind$label - already added" -ForegroundColor DarkGray
        return
    }
    $Done[$v.project_id] = $true

    $file = $v.files | Where-Object { $_.primary } | Select-Object -First 1
    if (-not $file) { $file = $v.files | Select-Object -First 1 }
    $pre = if ($v.version_type -ne 'release') { " ($($v.version_type))" } else { '' }
    Write-Host "$ind$label  ->  $($v.version_number)$pre"
    try { Save-ModFile $file.url $file.filename $file.hashes.sha1 }
    catch { Write-Fail 'DOWNLOAD' $label "$($_.Exception.Message)$req" $id $depth; return }

    if ($WithDeps) {
        foreach ($d in @($v.dependencies)) {
            if ($d.dependency_type -ne 'required' -or -not $d.project_id) { continue }
            if ($Done.ContainsKey($d.project_id)) { continue }
            $depName = $d.project_id
            try { $depName = (Invoke-Api -Uri "$Api/project/$($d.project_id)" -Headers $Headers).slug } catch {}
            $parentName = $label -replace '\s*\[[^\]]*\]$', ''
            Install-Modrinth $depName "[dependency] $depName" ($depth + 1) -NoSearch -parent $parentName
        }
    }
}

function Read-Inputs {
    $v = "$env:MCVER".Trim()
    if (-not $v) { $v = "$(Read-Host 'Minecraft version (e.g. 1.21.1)')".Trim() }
    if (-not $v) { Write-Host 'No version entered.' -ForegroundColor Red; exit 1 }

    $l = "$env:LOADER".Trim().ToLower()
    if (-not $l) { $l = "$(Read-Host "Loader: fabric / forge / neoforge / quilt  [Enter = $DefaultLoader]")".Trim().ToLower() }
    if (-not $l) { $l = $DefaultLoader }
    if ($l -notin 'fabric', 'forge', 'neoforge', 'quilt') {
        Write-Host "Unknown loader '$l'." -ForegroundColor Red; exit 1
    }
    return @($v, $l)
}

function Prepare-ModsDir {
    New-Item -ItemType Directory -Force -Path $ModsDir | Out-Null
    $old = @(Get-ChildItem -Path $ModsDir -Filter '*.jar' -File)
    if ($old.Count -gt 0) {
        $ans = Read-Host "Mods folder already has $($old.Count) .jar file(s). Move them to a backup folder first? [y/N]"
        if ($ans -match '^[yY]') {
            $bk = Join-Path $Root ('Mods_backup_' + (Get-Date -Format 'yyyyMMdd_HHmmss'))
            New-Item -ItemType Directory -Path $bk | Out-Null
            $old | Move-Item -Destination $bk
            Write-Host "Old mods moved to $bk" -ForegroundColor DarkGray
        }
    }
}

function Write-Summary {
    Write-Host ''
    Write-Host "Done: $($Stats.added) downloaded, $($Stats.same) already up to date, $($Stats.fail) failed." -ForegroundColor Cyan
    $path = if ([IO.Path]::IsPathRooted($FailedFile)) { $FailedFile } else { Join-Path $Root $FailedFile }
    if ($Failed.Count -gt 0) {
        $byCode = ($Failed | Group-Object Code | Sort-Object Count -Descending | ForEach-Object { "$($_.Count) $($_.Name)" }) -join ', '
        Write-Host "Failed: $byCode" -ForegroundColor Yellow
        $w = ($Failed | ForEach-Object { $_.Retry.Length } | Measure-Object -Maximum).Maximum
        $lines = @(
            "# Failed mods - $(Get-Date -Format 'yyyy-MM-dd HH:mm') - Minecraft $mc | $loader | source: $Source",
            '# Format: <slug or name>   # [ERROR] reason',
            '# This file works as a mods.txt for Download_ModrinthList.bat - retry these later.',
            ''
        )
        foreach ($f in ($Failed | Sort-Object Code, Label)) {
            $name = if ($f.Label -ne $f.Retry) { "$($f.Label) - " } else { '' }
            $lines += ('{0}   # [{1}] {2}{3}' -f $f.Retry.PadRight($w), $f.Code, $name, $f.Reason)
        }
        try {
            [IO.File]::WriteAllLines($path, [string[]]$lines, (New-Object System.Text.UTF8Encoding($false)))
            Write-Host "Failed list saved: $path" -ForegroundColor Yellow
        } catch { Write-Host "Could not write $path : $($_.Exception.Message)" -ForegroundColor Red }
    }
    elseif (Test-Path $path) { Remove-Item $path -Force }   # no failures - remove stale list
    Write-Host "Folder: $ModsDir"
}
# ======================================================================

# ================================ MAIN ================================
# ---- modpack link
$link = "$env:MODPACK".Trim()
if (-not $link) { $link = $DefaultModpack }
if (-not $link) { $link = "$(Read-Host 'Modrinth modpack link')".Trim() }
$verRef = $null
if     ($link -match 'modrinth\.com/(?:modpack|project)/([^/?#\s]+)(?:/version/([^/?#\s]+))?') { $slug = $Matches[1]; $verRef = $Matches[2] }
elseif ($link -match '^[\w.-]+$') { $slug = $link }
else { Write-Host "Not a modpack link: '$link'" -ForegroundColor Red; exit 1 }

try { $proj = Invoke-Api -Uri "$Api/project/$slug" -Headers $Headers }
catch { Write-Host "Modpack '$slug' not found on Modrinth ($($_.Exception.Message))" -ForegroundColor Red; exit 1 }
if ($proj.project_type -ne 'modpack') {
    Write-Host "'$($proj.title)' is a $($proj.project_type), not a modpack - use Download_ModrinthList.bat for it." -ForegroundColor Red
    exit 1
}
Write-Host ''
Write-Host "Modpack: $($proj.title)" -ForegroundColor Cyan

# ---- pick the pack version
if ($verRef) {
    try { $pv = Invoke-Api -Uri "$Api/project/$slug/version/$([uri]::EscapeDataString($verRef))" -Headers $Headers }
    catch { Write-Host "Pack version '$verRef' not found." -ForegroundColor Red; exit 1 }
    $mc = Get-MaxMc @($pv.game_versions)
    if (-not $mc) { $mc = @($pv.game_versions)[0] }
    $loader = @($pv.loaders)[0]
}
else {
    $all = @(@(Invoke-Api -Uri "$Api/project/$slug/version" -Headers $Headers) | Where-Object { $_ })
    if ($all.Count -eq 0) { Write-Host 'This modpack has no versions.' -ForegroundColor Red; exit 1 }
    $mcList = @($all | ForEach-Object { $_.game_versions } | Select-Object -Unique |
                Where-Object { $_ -match '^\d+\.\d+(\.\d+)?$' } | Sort-Object { [version]$_ })
    $latestMc = $mcList[-1]

    $mc = "$env:MCVER".Trim()
    if (-not $mc) { $mc = "$(Read-Host "Minecraft version (pack has: $($mcList -join ', '))  [Enter = $latestMc]")".Trim() }
    if (-not $mc) { $mc = $latestMc }
    $cand = @($all | Where-Object { @($_.game_versions) -contains $mc })
    if ($cand.Count -eq 0) {
        Write-Host "[NO VERSION] This modpack has no version for Minecraft $mc. Available: $($mcList -join ', ')" -ForegroundColor Red
        exit 1
    }

    $packLoaders = @($cand | ForEach-Object { $_.loaders } | Select-Object -Unique)
    $loader = "$env:LOADER".Trim().ToLower()
    if (-not $loader) {
        if ($packLoaders.Count -eq 1) { $loader = $packLoaders[0] }
        else {
            $loader = "$(Read-Host "Loader ($($packLoaders -join ' / '))  [Enter = $($packLoaders[0])]")".Trim().ToLower()
            if (-not $loader) { $loader = $packLoaders[0] }
        }
    }
    if ($loader -notin $packLoaders) {
        Write-Host "[NO LOADER] This modpack has no $loader version for Minecraft $mc (has: $($packLoaders -join ', '))" -ForegroundColor Red
        exit 1
    }
    $cand = @($cand | Where-Object { @($_.loaders) -contains $loader } | Sort-Object date_published -Descending)
    $pv = $cand | Where-Object { $_.version_type -eq 'release' } | Select-Object -First 1
    if (-not $pv) {
        if ($ReleasesOnly) { Write-Host "[NO RELEASE] Only beta/alpha pack versions for Minecraft $mc ($loader)." -ForegroundColor Red; exit 1 }
        $pv = $cand[0]
    }
}
$preTag = if ($pv.version_type -ne 'release') { " ($($pv.version_type))" } else { '' }
Write-Host "Pack version: $($pv.version_number)$preTag | Minecraft $mc | $loader" -ForegroundColor Cyan

# ---- download and read the .mrpack
$pf = $pv.files | Where-Object { $_.filename -like '*.mrpack' } | Select-Object -First 1
if (-not $pf) { $pf = $pv.files | Where-Object { $_.primary } | Select-Object -First 1 }
if (-not $pf) { Write-Host 'This pack version has no .mrpack file.' -ForegroundColor Red; exit 1 }

$tmpPack = [IO.Path]::GetTempFileName()
$zip = $null; $fs = $null
try {
    try { Invoke-WebRequest -Uri $pf.url -OutFile $tmpPack -Headers $Headers -UseBasicParsing }
    catch { Write-Host "Cannot download $($pf.filename): $($_.Exception.Message)" -ForegroundColor Red; exit 1 }

    Add-Type -AssemblyName System.IO.Compression
    $fs  = [IO.File]::OpenRead($tmpPack)
    $zip = New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Read)
    $ie  = $zip.GetEntry('modrinth.index.json')
    if (-not $ie) { Write-Host "$($pf.filename) is not a valid .mrpack (no modrinth.index.json)." -ForegroundColor Red; exit 1 }
    $sr = New-Object IO.StreamReader($ie.Open())
    $index = $sr.ReadToEnd() | ConvertFrom-Json
    $sr.Close()

    $requires = @($index.dependencies.PSObject.Properties | ForEach-Object { "$($_.Name) $($_.Value)" }) -join ', '
    Write-Host "Pack requires: $requires" -ForegroundColor Cyan

    Prepare-ModsDir

    # ---- files listed in the index
    $files     = @($index.files)
    $sideSkip  = 0
    $otherSkip = 0
    Write-Host ''
    Write-Host "Downloading $($files.Count) file(s) from the pack index..." -ForegroundColor Cyan
    foreach ($f in $files) {
        $path = ([string]$f.path) -replace '\\', '/'
        $name = Split-Path $path -Leaf
        if ($path -match '(^|/)\.\.(/|$)' -or $path -match '^([a-zA-Z]:|/)') {
            Write-Fail 'BAD PATH' $name "unsafe path in the pack: $path"
            continue
        }
        if ($f.env -and $f.env.$Side -eq 'unsupported') { $sideSkip++; continue }
        $isMod = $path -like 'mods/*'
        if (-not $isMod -and -not $AllFiles) { $otherSkip++; continue }
        $dir = if ($isMod) { $ModsDir } else { Join-Path $Root (Split-Path $path -Parent) }

        $ok = $false; $err = 'no download links in the pack'
        foreach ($u in @($f.downloads)) {
            try { Save-ModFile $u $name $f.hashes.sha1 $dir; $ok = $true; break }
            catch { $err = $_.Exception.Message }
        }
        if (-not $ok) { Write-Fail 'DOWNLOAD' $name $err }
    }

    # ---- files bundled in the pack (overrides)
    $prefixes   = @('overrides/', "$Side-overrides/")
    $bundled    = 0
    $cfgSkip    = 0
    $cfgDone    = 0
    foreach ($e in $zip.Entries) {
        $rel = $null
        foreach ($p in $prefixes) { if ($e.FullName.StartsWith($p)) { $rel = $e.FullName.Substring($p.Length) } }
        if (-not $rel -or $rel.EndsWith('/')) { continue }
        if ($rel -match '(^|/)\.\.(/|$)' -or $rel -match '^([a-zA-Z]:|/)') { continue }
        $isMod = ($rel -like 'mods/*') -and ($rel -like '*.jar')
        if (-not $isMod -and -not $AllFiles) { $cfgSkip++; continue }
        $dest = if ($isMod) { Join-Path $ModsDir (Split-Path $rel -Leaf) } else { Join-Path $Root $rel }
        New-Item -ItemType Directory -Force -Path (Split-Path $dest -Parent) | Out-Null
        $in = $e.Open(); $out = [IO.File]::Create($dest)
        try { $in.CopyTo($out) } finally { $out.Close(); $in.Close() }
        if ($isMod) {
            Write-Host "    + $(Split-Path $rel -Leaf) (bundled in the pack)" -ForegroundColor Green
            $Stats.added++; $bundled++
        } else { $cfgDone++ }
    }
}
finally {
    if ($zip) { $zip.Dispose() }
    if ($fs)  { $fs.Dispose() }
    Remove-Item $tmpPack -Force -ErrorAction SilentlyContinue
}

Write-Host ''
if ($bundled)   { Write-Host "$bundled mod(s) were bundled inside the pack (not on Modrinth)." -ForegroundColor DarkGray }
if ($sideSkip)  { Write-Host "$sideSkip file(s) skipped: not needed on the $Side side." -ForegroundColor DarkGray }
if ($cfgDone)   { Write-Host "$cfgDone config/other file(s) extracted next to the .bat." -ForegroundColor DarkGray }
if ($otherSkip -or $cfgSkip) {
    Write-Host "$($otherSkip + $cfgSkip) non-mod file(s) skipped (configs, resource packs, shaders) - set `$AllFiles = `$true to get them." -ForegroundColor DarkGray
}
$Source = "modpack $($proj.title) $($pv.version_number)"
Write-Summary
Write-Host "Install before playing: $requires" -ForegroundColor Cyan
