# Builds ..\setup\NetSplit-<ver>-Setup.exe and ..\setup\NetSplit-<ver>-Portable.zip
# from a published NetSplit.exe (default ..\dist\NetSplit.exe), ..\dist\README.md and the guides in ..\setup\Help
# (make those first with ..\guide-src\build-guides.ps1).
param([string]$Exe = (Join-Path $PSScriptRoot "..\dist\NetSplit.exe"))
$ErrorActionPreference = "Stop"
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$out = Join-Path $root "setup"
$help = Join-Path $out "Help"
$Exe = [IO.Path]::GetFullPath($Exe)
$ver = (Get-Item $Exe).VersionInfo.ProductVersion -replace '\+.*$', ''
$ver = ($ver -split '\.')[0..1] -join '.'
$readme = Join-Path $root "dist\README.md"
$guides = "NetSplit Help.chm", "NetSplit Guide.pdf", "NetSplit Guide.html"
foreach ($g in $guides) { if (-not (Test-Path (Join-Path $help $g))) { throw "Missing $g - run guide-src\build-guides.ps1 first" } }

# ---- setup exe (C# compiler that ships with Windows; .NET Framework 4.8 is on every Windows 10/11 PC) ----
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$setupExe = Join-Path $out "NetSplit-$ver-Setup.exe"
$res = @("/resource:$Exe,NetSplit.exe", "/resource:$readme,README.md")
foreach ($g in $guides) { $res += "/resource:$(Join-Path $help $g),$g" }
& $csc /nologo /target:winexe /platform:x64 /optimize+ "/out:$setupExe" `
    "/win32icon:$(Join-Path $root 'NetSplit\Assets\app.ico')" "/win32manifest:$(Join-Path $PSScriptRoot 'setup.manifest')" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll @res (Join-Path $PSScriptRoot "Setup.cs")
if ($LASTEXITCODE -ne 0) { throw "Setup did not compile" }
"Setup:    $setupExe  ($([math]::Round((Get-Item $setupExe).Length / 1MB, 2)) MB)"

# ---- portable zip ----
$stage = Join-Path $env:TEMP "netsplit-portable"
Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
$dir = Join-Path $stage "NetSplit"
New-Item -ItemType Directory -Force "$dir\Help" | Out-Null
Copy-Item $Exe "$dir\NetSplit.exe"
Copy-Item $readme "$dir\README.md"
foreach ($g in $guides) { Copy-Item (Join-Path $help $g) "$dir\Help\$g" }
Set-Content -Path "$dir\NetSplit.portable" -Encoding ASCII -Value @(
    "This file makes NetSplit portable: settings, backups, logs and tools are kept in the Data folder next to NetSplit.exe.",
    "Delete it to use %LOCALAPPDATA%\NetSplit instead, like the installed version.")
$zip = Join-Path $out "NetSplit-$ver-Portable.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item -Recurse -Force $stage
"Portable: $zip  ($([math]::Round((Get-Item $zip).Length / 1MB, 2)) MB)"
