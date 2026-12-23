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
$files = [ordered]@{ "NetSplit.exe" = $Exe; "README.md" = $readme }
foreach ($g in $guides) { $files[$g] = Join-Path $help $g }
# Speed limit driver and GoodbyeDPI, with their licences (setup-src\tools).
$tools = Join-Path $PSScriptRoot "tools"
foreach ($f in Get-ChildItem $tools -Recurse -File) { $files["tools" + $f.FullName.Substring($tools.Length)] = $f.FullName }
# Microsoft's .NET 8 Desktop Runtime goes inside setup, so it installs without internet.
$rt = Join-Path $PSScriptRoot "redist\windowsdesktop-runtime-8-win-x64.exe"
if (-not (Test-Path $rt)) {
    New-Item -ItemType Directory -Force (Split-Path $rt) | Out-Null
    curl.exe -sSfL -o $rt https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe
}
$sig = Get-AuthenticodeSignature $rt
if ($sig.Status -ne "Valid" -or $sig.SignerCertificate.Subject -notmatch "O=Microsoft Corporation") { throw "$rt is not signed by Microsoft" }

# uninstall.exe: the same program without the payload, so it stays small.
$work = Join-Path $env:TEMP "netsplit-setup-build"
New-Item -ItemType Directory -Force $work | Out-Null
$list = Join-Path $work "payload.txt"
$unins = Join-Path $work "uninstall.exe"
[IO.File]::WriteAllLines($list, @($files.Keys) + "uninstall.exe")
$common = @("/nologo", "/target:winexe", "/platform:x64", "/optimize+", "/win32icon:$(Join-Path $root 'NetSplit\Assets\app.ico')",
    "/win32manifest:$(Join-Path $PSScriptRoot 'setup.manifest')", "/r:System.Windows.Forms.dll", "/r:System.Drawing.dll", "/resource:$list,payload.txt")
& $csc @common "/out:$unins" (Join-Path $PSScriptRoot "Setup.cs")
if ($LASTEXITCODE -ne 0) { throw "Uninstaller did not compile" }
$files["uninstall.exe"] = $unins

$res = @("/resource:$rt,dotnet-runtime.exe")
foreach ($k in $files.Keys) { $res += "/resource:$($files[$k]),$k" }
& $csc @common "/out:$setupExe" @res (Join-Path $PSScriptRoot "Setup.cs")
if ($LASTEXITCODE -ne 0) { throw "Setup did not compile" }
"Setup:    $setupExe  ($([math]::Round((Get-Item $setupExe).Length / 1MB, 2)) MB)"

# ---- portable zip ----
$stage = Join-Path $env:TEMP "netsplit-portable"
Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
$dir = Join-Path $stage "NetSplit"
New-Item -ItemType Directory -Force "$dir\Help" | Out-Null
Copy-Item $Exe "$dir\NetSplit.exe"
Copy-Item $readme "$dir\README.md"
Copy-Item $tools "$dir\tools" -Recurse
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
