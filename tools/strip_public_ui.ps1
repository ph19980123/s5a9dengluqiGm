# Build the public-release copy of ui\ : strips GM / debug panel / register-token regions by marker.
#
# Markers are plain comments (the debug build keeps them as no-op comments):
#   html : <!-- #if !PUBLIC -->   ...   <!-- #endif -->
#   js/css: /* #if !PUBLIC */     ...   /* #endif */
#
# ASCII only on purpose: MSBuild runs this through Windows PowerShell 5.1, which decodes
# BOM-less .ps1 as ANSI - non-ASCII comments/messages break its parser.
#
# Usage: powershell -NoProfile -File strip_public_ui.ps1 -Src <ui dir> -Dst <out dir>
param(
    [Parameter(Mandatory = $true)][string]$Src,
    [Parameter(Mandatory = $true)][string]$Dst
)

$ErrorActionPreference = 'Stop'
$UTF8 = New-Object System.Text.UTF8Encoding($false)

if (-not (Test-Path -LiteralPath $Src)) { throw "source dir not found: $Src" }
$Src = (Resolve-Path -LiteralPath $Src).Path
if (Test-Path -LiteralPath $Dst) { Remove-Item -LiteralPath $Dst -Recurse -Force }
New-Item -ItemType Directory -Path $Dst -Force | Out-Null
$Dst = (Resolve-Path -LiteralPath $Dst).Path

$htmlLike = @('.html', '.htm')
$textLike = @('.js', '.css')

$reHtmlIf = '^\s*<!--\s*#if\s+!PUBLIC\s*-->\s*$'
$reHtmlEnd = '^\s*<!--\s*#endif\s*-->\s*$'
$reJsIf = '^\s*/\*\s*#if\s+!PUBLIC\s*\*/\s*$'
$reJsEnd = '^\s*/\*\s*#endif\s*\*/\s*$'

$copied = 0
$stripped = 0
$removedLines = 0

Get-ChildItem -LiteralPath $Src -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($Src.Length).TrimStart('\', '/')
    $outPath = Join-Path $Dst $rel
    $outDir = [System.IO.Path]::GetDirectoryName($outPath)
    if (-not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

    $ext = [System.IO.Path]::GetExtension($_.Name).ToLowerInvariant()
    $isHtml = $htmlLike -contains $ext
    $isText = $textLike -contains $ext

    if (-not ($isHtml -or $isText)) {
        Copy-Item -LiteralPath $_.FullName -Destination $outPath -Force
        $copied++
        return
    }

    $lines = [System.IO.File]::ReadAllLines($_.FullName, [System.Text.Encoding]::UTF8)
    $keep = New-Object System.Collections.Generic.List[string]
    $depth = 0
    $hitThisFile = $false
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        if ($isHtml) { $isIf = $line -match $reHtmlIf; $isEnd = $line -match $reHtmlEnd }
        else { $isIf = $line -match $reJsIf; $isEnd = $line -match $reJsEnd }

        if ($isIf) { $depth++; $hitThisFile = $true; $removedLines++; continue }
        if ($isEnd) {
            if ($depth -le 0) { throw "${rel} line $($i + 1): #endif without matching #if !PUBLIC" }
            $depth--; $removedLines++; continue
        }
        if ($depth -gt 0) { $removedLines++; continue }
        $keep.Add($line)
    }
    if ($depth -ne 0) { throw "${rel}: unclosed #if !PUBLIC (missing $depth #endif)" }

    [System.IO.File]::WriteAllText($outPath, ($keep -join "`n") + "`n", $UTF8)
    $copied++
    if ($hitThisFile) { $stripped++ }
}

Write-Host ("[strip_public_ui] src={0}" -f $Src)
Write-Host ("[strip_public_ui] dst={0}" -f $Dst)
Write-Host ("[strip_public_ui] files={0} rewrote={1} removed_lines={2}" -f $copied, $stripped, $removedLines)
