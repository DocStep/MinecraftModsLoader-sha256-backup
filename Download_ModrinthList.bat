<# : batch part - PowerShell treats this block as a comment
@echo off
setlocal
set "SCRIPT=%~f0"
set "MCVER=%~1"
set "LOADER=%~2"
powershell -NoProfile -ExecutionPolicy Bypass -Command "iex ([IO.File]::ReadAllText($env:SCRIPT))"
echo.
pause
exit /b
#>

# =====================================================================
#  Minecraft mod downloader - MODRINTH version
#  Reads mods.txt (Modrinth slugs or page URLs), finds the build for
#  your Minecraft version + loader, downloads it into .\Mods
#
#  Usage:  Download_ModrinthList.bat                 (asks for version)
#          Download_ModrinthList.bat 1.21.1          (fabric by default)
#          Download_ModrinthList.bat 1.20.1 forge
# =====================================================================

# ------------------------------ SETTINGS ------------------------------
$ModsFolder    = 'Mods'       # folder next to this .bat, or a full path
$FailedFile    = 'failed.txt' # list of failed mods (next to this .bat)
$ListFile      = 'mods.txt'   # one Modrinth slug or URL per line
$DefaultLoader = 'fabric'     # fabric / forge / neoforge / quilt
$ReleasesOnly  = $false       # $true = never fall back to beta/alpha builds
$WithDeps      = $true        # also download required dependencies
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

function Save-ModFile([string]$url, [string]$fileName, [string]$sha1) {
    $dest = Join-Path $ModsDir $fileName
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
$ListPath = Join-Path $Root $ListFile
if (-not (Test-Path $ListPath)) {
    @('# One mod per line: Modrinth slug or page URL. Text after # is ignored.',
      'fabric-api', 'sodium', 'lithium') | Set-Content -Path $ListPath -Encoding ASCII
    Write-Host "Created an example $ListFile next to the .bat - edit it and run again." -ForegroundColor Yellow
    exit
}

$mods = @(Get-Content $ListPath -Encoding UTF8 | ForEach-Object { ($_ -replace '#.*$', '').Trim() } | Where-Object { $_ })
if ($mods.Count -eq 0) { Write-Host "$ListFile is empty." -ForegroundColor Red; exit 1 }

$mc, $loader = Read-Inputs
Prepare-ModsDir

Write-Host ''
Write-Host "Minecraft $mc | $loader | $($mods.Count) mod(s) from $ListFile" -ForegroundColor Cyan
Write-Host ''
foreach ($m in $mods) {
    $slug = $m
    if ($m -match 'modrinth\.com/[a-z]+/([^/?\s]+)') { $slug = $Matches[1] }
    Install-Modrinth $slug $slug
}
$Source = $ListFile
Write-Summary
