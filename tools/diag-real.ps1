# Reads the REAL NetSplit / IDM / proxy state (outside the Claude app's private copy) into diag-real.txt
$out = Join-Path $PSScriptRoot 'diag-real.txt'
$r = @()
$k = Get-Item HKCU:\Software\DownloadManager -ErrorAction SilentlyContinue
foreach ($n in 'bUseSocks','SocksType','SocksHost','SocksPort','nProxyMode','UseHttpProxy','UseHttpsProxy') {
    if ($k -and $k.GetValueNames() -contains $n) { $r += "IDM {0} [{1}] = {2}" -f $n, $k.GetValueKind($n), $k.GetValue($n) } else { $r += "IDM $n (missing)" }
}
$i = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
$r += "Windows proxy: ProxyEnable=$($i.ProxyEnable) ProxyServer='$($i.ProxyServer)' AutoConfigURL='$($i.AutoConfigURL)'"
$d = Join-Path $env:LOCALAPPDATA 'NetSplit'
$r += "--- $d"
Get-ChildItem $d -File -ErrorAction SilentlyContinue | ForEach-Object { $r += "{0}  {1}" -f $_.Name, $_.LastWriteTime }
$s = Join-Path $d 'settings.json'
if (Test-Path $s) { $r += '--- settings.json'; $r += Get-Content $s }
$l = Join-Path $d 'netsplit.log'
if (Test-Path $l) { $r += '--- last log lines'; $r += Get-Content $l -Tail 40 }
$r | Set-Content -Path $out -Encoding utf8
"written $out"
