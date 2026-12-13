# Builds the three NetSplit guides into ..\setup\Help from guide.html + img\:
#   NetSplit Guide.html  one file, pictures embedded (opens in any browser, works offline)
#   NetSplit Help.chm    Windows Help (packed by tools\ChmPack.cs)
#   NetSplit Guide.pdf   printed by Microsoft Edge (headless)
param([string]$Out = (Join-Path $PSScriptRoot "..\setup\Help"))
$ErrorActionPreference = "Stop"
$src = $PSScriptRoot
$Out = [IO.Path]::GetFullPath($Out)
New-Item -ItemType Directory -Force $Out | Out-Null
$tmp = Join-Path $env:TEMP "netsplit-guide-build"
Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $tmp | Out-Null
$html = [IO.File]::ReadAllText((Join-Path $src "guide.html"), [Text.Encoding]::UTF8)

# ---- 1. single-file HTML ----
$single = [regex]::Replace($html, 'src="img/([^"]+)"', {
    param($m)
    $b = [IO.File]::ReadAllBytes((Join-Path $src ("img\" + $m.Groups[1].Value)))
    'src="data:image/png;base64,' + [Convert]::ToBase64String($b) + '"'
})
[IO.File]::WriteAllText((Join-Path $Out "NetSplit Guide.html"), $single, (New-Object Text.UTF8Encoding($false)))
"HTML: " + (Get-Item (Join-Path $Out "NetSplit Guide.html")).Length.ToString("N0") + " bytes"

# ---- 2. CHM ----
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$packer = Join-Path $tmp "ChmPack.exe"
& $csc /nologo /optimize+ "/out:$packer" (Join-Path $src "tools\ChmPack.cs")
if ($LASTEXITCODE -ne 0) { throw "ChmPack did not compile" }
$chmDir = Join-Path $tmp "chm"
New-Item -ItemType Directory -Force "$chmDir\img" | Out-Null
Copy-Item "$src\img\*" "$chmDir\img\"
# Windows Help reads the page and the contents file in the ANSI code page.
$ansi = [Text.Encoding]::GetEncoding(1252)
$chmHtml = $html.Replace('<meta charset="utf-8">', '<meta http-equiv="Content-Type" content="text/html; charset=windows-1252">')
# Characters outside code page 1252 become HTML entities.
$sb = New-Object Text.StringBuilder
foreach ($ch in $chmHtml.ToCharArray()) {
    if ([char]::IsSurrogate($ch)) { [void]$sb.Append($ch); continue }
    $bytes = $ansi.GetBytes([string]$ch)
    if ($ansi.GetString($bytes) -eq [string]$ch) { [void]$sb.Append($ch) } else { [void]$sb.Append("&#" + [int]$ch + ";") }
}
$chmHtml = [regex]::Replace($sb.ToString(), '([\uD800-\uDBFF])([\uDC00-\uDFFF])', { param($m) "&#" + [char]::ConvertToUtf32([char]$m.Groups[1].Value, [char]$m.Groups[2].Value) + ";" })
[IO.File]::WriteAllText("$chmDir\guide.html", $chmHtml, $ansi)
[IO.File]::WriteAllText("$chmDir\guide.hhc", [IO.File]::ReadAllText("$src\guide.hhc", [Text.Encoding]::UTF8), $ansi)
$chm = Join-Path $Out "NetSplit Help.chm"
& $packer $chm $chmDir "NetSplit Help" "guide.html" "guide.hhc"
if ($LASTEXITCODE -ne 0) { throw "ChmPack failed" }

# ---- 3. PDF ----
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw "Microsoft Edge not found" }
$pdf = Join-Path $Out "NetSplit Guide.pdf"
Remove-Item $pdf -ErrorAction SilentlyContinue
$url = "file:///" + ((Join-Path $src "guide.html") -replace '\\', '/' -replace ' ', '%20')
$profileDir = Join-Path $tmp "edge-profile"
$p = Start-Process $edge -PassThru -WindowStyle Hidden -ArgumentList @(
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-pdf-header-footer", "--disable-extensions",
    "--user-data-dir=`"$profileDir`"", "--virtual-time-budget=5000", "--print-to-pdf=`"$pdf`"", "`"$url`"")
$p.WaitForExit(120000) | Out-Null
if (-not (Test-Path $pdf)) { throw "Edge did not write the PDF" }
"PDF: " + (Get-Item $pdf).Length.ToString("N0") + " bytes"
Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
