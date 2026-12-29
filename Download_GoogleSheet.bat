<# : batch part - PowerShell treats this block as a comment
@echo off
setlocal
set "SCRIPT=%~f0"
set "SHEETURL=%~1"
set "MCVER=%~2"
set "LOADER=%~3"
powershell -NoProfile -ExecutionPolicy Bypass -Command "iex ([IO.File]::ReadAllText($env:SCRIPT))"
echo.
pause
exit /b
#>

# =====================================================================
#  Minecraft mod downloader - GOOGLE SHEETS version
#  Downloads the Google Sheet as .xlsx and reads it exactly like the
#  Excel version (you can upload mods.xlsx to Google Drive as a start):
#
#    Name     | Modrinth  | 1.20.1              | 1.21.1
#    Sodium   | sodium    |                     |
#    MyMod    |           | https://.../a.jar   | https://.../b.jar
#    OldMod   | oldmod    |                     | x
#
#  For the version you enter, each row is handled like this:
#    version cell = direct link (http...)  -> downloaded as is
#    version cell = x / - / no / skip      -> mod skipped for this version
#    version cell = other text             -> used as Modrinth slug
#    version cell empty                    -> Modrinth column is used
#
#  The sheet must be shared: Share -> General access ->
#  "Anyone with the link" (Viewer). "Publish to web" links work too.
#
#  Usage:  Download_GoogleSheet.bat                                      (asks)
#          Download_GoogleSheet.bat "https://docs.google.com/spreadsheets/d/..." 1.21.1
#          Download_GoogleSheet.bat "https://docs.google.com/spreadsheets/d/..." 1.20.1 forge
# =====================================================================

# ------------------------------ SETTINGS ------------------------------
$ModsFolder      = 'Mods'      # folder next to this .bat, or a full path
$FailedFile    = 'failed.txt' # list of failed mods (next to this .bat)
$DefaultSheetUrl = ''          # paste your Google Sheets link here to skip the question
$SheetName       = ''          # tab to read; empty = first tab
$NameColumn      = 'Name'      # header of the mod name column
$ModrinthColumn  = 'Modrinth'  # header of the Modrinth slug/URL column
$DefaultLoader   = 'fabric'    # fabric / forge / neoforge / quilt (for Modrinth lookups)
$ReleasesOnly    = $false      # $true = never fall back to beta/alpha builds
$WithDeps        = $true       # also download required dependencies (Modrinth mods)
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

# ============================ EXCEL READER ============================
function Get-ColIndex([string]$ref) {
    $n = 0
    foreach ($ch in ($ref -replace '[^A-Za-z]', '').ToUpper().ToCharArray()) { $n = $n * 26 + ([int]$ch - 64) }
    return $n
}

function Read-XlsxSheet([string]$path, [string]$name) {
    Add-Type -AssemblyName System.IO.Compression
    # FileShare.ReadWrite lets us read the file even while it is open in Excel
    $fs  = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    $zip = New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Read)
    try {
        function Get-ZipXml([string]$name) {
            $e = $zip.GetEntry($name)
            if (-not $e) { return $null }
            $sr = New-Object IO.StreamReader($e.Open())
            try { return [xml]($sr.ReadToEnd()) } finally { $sr.Close() }
        }

        # shared strings
        $strings = New-Object System.Collections.Generic.List[string]
        $sst = Get-ZipXml 'xl/sharedStrings.xml'
        if ($sst) {
            foreach ($si in $sst.SelectNodes('/*/*[local-name()="si"]')) {
                $parts = $si.SelectNodes('.//*[local-name()="t"][not(ancestor::*[local-name()="rPh"])]')
                $strings.Add((($parts | ForEach-Object { $_.InnerText }) -join ''))
            }
        }

        # path of the wanted sheet (by name, or the first one)
        $sheetPath = 'xl/worksheets/sheet1.xml'
        $wb   = Get-ZipXml 'xl/workbook.xml'
        $rels = Get-ZipXml 'xl/_rels/workbook.xml.rels'
        if ($wb -and $rels) {
            $first = $wb.SelectSingleNode('//*[local-name()="sheet"]')
            if ($name) {
                $first = $wb.SelectNodes('//*[local-name()="sheet"]') | Where-Object { $_.GetAttribute('name') -eq $name } | Select-Object -First 1
                if (-not $first) { throw "no tab named '$name'" }
            }
            $rid   = ($first.Attributes | Where-Object { $_.LocalName -eq 'id' }).Value
            $rel   = $rels.SelectSingleNode("//*[local-name()='Relationship'][@Id='$rid']")
            if ($rel) {
                $t = $rel.GetAttribute('Target')
                $sheetPath = if ($t.StartsWith('/')) { $t.TrimStart('/') } else { 'xl/' + $t }
            }
        }
        $ws = Get-ZipXml $sheetPath
        if (-not $ws) { throw "cannot find the first worksheet" }

        # hyperlinks (cells where the link is hidden behind display text)
        $links = @{}
        $cut   = $sheetPath.LastIndexOf('/') + 1
        $srels = Get-ZipXml ($sheetPath.Substring(0, $cut) + '_rels/' + $sheetPath.Substring($cut) + '.rels')
        if ($srels) {
            foreach ($h in $ws.SelectNodes('//*[local-name()="hyperlink"]')) {
                $hid = ($h.Attributes | Where-Object { $_.LocalName -eq 'id' }).Value
                if (-not $hid) { continue }
                $rel = $srels.SelectSingleNode("//*[local-name()='Relationship'][@Id='$hid']")
                if ($rel) { $links[($h.GetAttribute('ref') -split ':')[0].ToUpper()] = $rel.GetAttribute('Target') }
            }
        }

        # rows
        $rows = New-Object System.Collections.Generic.List[object]
        foreach ($row in $ws.SelectNodes('//*[local-name()="sheetData"]/*[local-name()="row"]')) {
            $cells = @{}; $rowLinks = @{}; $next = 1
            foreach ($c in $row.SelectNodes('*[local-name()="c"]')) {
                $ref = $c.GetAttribute('r')
                $col = if ($ref) { Get-ColIndex $ref } else { $next }
                $next = $col + 1
                $v = $c.SelectNodes('*[local-name()="v"]') | Select-Object -First 1
                $val = ''
                switch ($c.GetAttribute('t')) {
                    's'         { if ($v) { $val = $strings[[int]$v.InnerText] } }
                    'inlineStr' { $val = ($c.SelectNodes('.//*[local-name()="t"]') | ForEach-Object { $_.InnerText }) -join '' }
                    default     { if ($v) { $val = $v.InnerText } }
                }
                $cells[$col] = ([string]$val).Trim()
                if ($ref -and $links.ContainsKey($ref.ToUpper())) { $rowLinks[$col] = $links[$ref.ToUpper()] }
                $fx = $c.SelectNodes('*[local-name()="f"]') | Select-Object -First 1
                if ($fx -and $fx.InnerText -match 'HYPERLINK\(\s*"([^"]+)"') { $rowLinks[$col] = $Matches[1] }
            }
            if (@($cells.Values | Where-Object { $_ }).Count -gt 0) {
                $rows.Add([pscustomobject]@{ Num = $row.GetAttribute('r'); Cells = $cells; Links = $rowLinks })
            }
        }
        return ,$rows
    }
    finally { $zip.Dispose(); $fs.Dispose() }
}

function Get-Cell($row, $col, [switch]$PreferLink) {
    if (-not $col) { return '' }
    if ($PreferLink -and $row.Links.ContainsKey($col)) { return [string]$row.Links[$col] }
    return [string]$row.Cells[$col]
}

function Test-VersionHeader([string]$h) {
    if ($h -eq $mc) { return $true }
    # Excel may turn "1.20" into the number 1.2 - compare as numbers too
    $a = $h -as [double]; $b = $mc -as [double]
    return ($null -ne $a -and $null -ne $b -and $a -eq $b)
}

function Install-Direct([string]$url, [string]$label) {
    Write-Host "$label  ->  direct link"
    $tmp = Join-Path $ModsDir ('_download_' + [guid]::NewGuid().ToString('N') + '.part')
    try { $resp = Invoke-WebRequest -Uri $url -OutFile $tmp -PassThru -Headers $Headers -UseBasicParsing }
    catch {
        if (Test-Path $tmp) { Remove-Item $tmp -Force }
        Write-Fail 'DOWNLOAD' $label "direct link: $($_.Exception.Message)"
        return
    }

    # must be a zip/jar (starts with "PK"), not an HTML page
    $sig = New-Object byte[] 2
    $f = [IO.File]::OpenRead($tmp); $n = $f.Read($sig, 0, 2); $f.Close()
    if ($n -lt 2 -or $sig[0] -ne 0x50 -or $sig[1] -ne 0x4B) {
        Remove-Item $tmp -Force
        Write-Fail 'BAD LINK' $label 'direct link returned a web page, not a .jar (use a direct download link)'
        return
    }

    # file name: Content-Disposition -> final URL -> "<Name>.jar"
    $fn = $null
    $cd = [string]($resp.Headers['Content-Disposition'] | Select-Object -First 1)
    if ($cd -match "filename\*=utf-8''([^;]+)")   { $fn = [uri]::UnescapeDataString($Matches[1]) }
    elseif ($cd -match 'filename="?([^";]+)"?') { $fn = $Matches[1] }
    if (-not $fn) {
        $final = $null
        try { $final = $resp.BaseResponse.ResponseUri } catch {}
        if (-not $final) { try { $final = $resp.BaseResponse.RequestMessage.RequestUri } catch {} }
        if (-not $final) { $final = [uri]$url }
        $fn = [uri]::UnescapeDataString($final.Segments[-1])
    }
    $fn = $fn -replace '[\\/:*?"<>|]', '_'
    if ($fn -notmatch '\.jar$') { $fn = ($label -replace '[\\/:*?"<>|]', '_') + '.jar' }

    $dest = Join-Path $ModsDir $fn
    if ((Test-Path $dest) -and (Get-FileHash $dest -Algorithm SHA1).Hash -eq (Get-FileHash $tmp -Algorithm SHA1).Hash) {
        Remove-Item $tmp -Force
        Write-Host "    = $fn (already up to date)" -ForegroundColor DarkGray
        $Stats.same++
        return
    }
    Move-Item $tmp $dest -Force
    Write-Host "    + $fn" -ForegroundColor Green
    $Stats.added++
}
# ======================================================================

# ================================ MAIN ================================
$link = "$env:SHEETURL".Trim()
if (-not $link) { $link = $DefaultSheetUrl }
if (-not $link) { $link = "$(Read-Host 'Google Sheets link')".Trim() }
if     ($link -match '/spreadsheets/d/e/([\w-]+)') { $exportUrl = "https://docs.google.com/spreadsheets/d/e/$($Matches[1])/pub?output=xlsx" }
elseif ($link -match '/spreadsheets/d/([\w-]+)')   { $exportUrl = "https://docs.google.com/spreadsheets/d/$($Matches[1])/export?format=xlsx" }
else { Write-Host "Not a Google Sheets link: '$link'" -ForegroundColor Red; exit 1 }

$ExcelFile = 'Google Sheet'
$shareHint = 'Make sure the sheet is shared: Share -> General access -> "Anyone with the link" (Viewer).'
$tmpXlsx   = [IO.Path]::GetTempFileName()
try {
    try { Invoke-WebRequest -Uri $exportUrl -OutFile $tmpXlsx -Headers $Headers -UseBasicParsing }
    catch { Write-Host "Cannot download the sheet: $($_.Exception.Message)" -ForegroundColor Red; Write-Host $shareHint -ForegroundColor Yellow; exit 1 }

    $sig = New-Object byte[] 2
    $f = [IO.File]::OpenRead($tmpXlsx); $n = $f.Read($sig, 0, 2); $f.Close()
    if ($n -lt 2 -or $sig[0] -ne 0x50 -or $sig[1] -ne 0x4B) {
        Write-Host 'Google returned a login page instead of the sheet.' -ForegroundColor Red
        Write-Host $shareHint -ForegroundColor Yellow
        exit 1
    }
    try { $rows = Read-XlsxSheet $tmpXlsx $SheetName }
    catch { Write-Host "Cannot read the sheet: $($_.Exception.Message)" -ForegroundColor Red; exit 1 }
}
finally { Remove-Item $tmpXlsx -Force -ErrorAction SilentlyContinue }
if ($rows.Count -lt 2) { Write-Host 'The sheet has no mod rows.' -ForegroundColor Red; exit 1 }

$mc, $loader = Read-Inputs

# header = first non-empty row
$hdr = $rows[0]
$nameCol = $null; $mrCol = $null; $verCol = $null
foreach ($k in $hdr.Cells.Keys) {
    $h = $hdr.Cells[$k]
    if     ($h -eq $NameColumn)     { $nameCol = $k }
    elseif ($h -eq $ModrinthColumn) { $mrCol   = $k }
    elseif (Test-VersionHeader $h)  { $verCol  = $k }
}
if (-not $verCol -and -not $mrCol) {
    Write-Host "No '$mc' column and no '$ModrinthColumn' column in the header row - nothing to do." -ForegroundColor Red
    exit 1
}
if (-not $verCol) { Write-Host "No '$mc' column in the sheet - using the '$ModrinthColumn' column only." -ForegroundColor Yellow }

Prepare-ModsDir

Write-Host ''
Write-Host "Minecraft $mc | $loader | $($rows.Count - 1) row(s) from $ExcelFile" -ForegroundColor Cyan
Write-Host ''
for ($i = 1; $i -lt $rows.Count; $i++) {
    $r    = $rows[$i]
    $name = Get-Cell $r $nameCol
    $slug = Get-Cell $r $mrCol -PreferLink
    $cell = Get-Cell $r $verCol -PreferLink
    if (-not $name -and -not $slug -and -not $cell) { continue }

    if ($slug -match 'modrinth\.com/[a-z]+/([^/?#\s]+)') { $slug = $Matches[1] }
    $label = if ($name) { $name } elseif ($slug) { $slug } else { "row $($r.Num)" }

    if ($cell -match '^(x|-|no|skip)$') {
        Write-Host "$label - skipped for $mc" -ForegroundColor DarkGray
        continue
    }
    if ($cell -match '^https?://(www\.)?modrinth\.com/[a-z]+/([^/?#\s]+)') { Install-Modrinth $Matches[2] $label; continue }
    if ($cell -match '^https?://') { Install-Direct $cell $label; continue }
    if ($cell) { $slug = $cell }
    if ($slug) { Install-Modrinth $slug $label; continue }
    Write-Fail 'NO SOURCE' $label "no link in the '$mc' column and no Modrinth slug"
}
$Source = 'Google Sheet'
Write-Summary
