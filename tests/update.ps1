# Lets a published copy update itself to a newer published copy from a local list of releases, under a temporary profile.
# Make the newer one with: dotnet publish src\Fly -c Release -p:Version=99.0.0 -o publish\newer
param([string]$Exe = "$PSScriptRoot\..\publish\Fly.exe", [string]$Newer = "$PSScriptRoot\..\publish\newer\Fly.exe")
$cfg = "$env:APPDATA\Fly-updatetest"; $dir = Join-Path $env:TEMP 'FlyTests\update'; $port = 52651
if (Test-Path $cfg) { throw "exists already: $cfg" }
New-Item -ItemType Directory -Force $dir, $cfg | Out-Null
$app = Join-Path $dir 'Fly.exe'; Copy-Item $Exe $app
$Newer = (Resolve-Path $Newer).Path
function Get-Version($f) { $v = (Get-Item $f).VersionInfo; "$($v.FileMajorPart).$($v.FileMinorPart).$($v.FileBuildPart)" }
function Get-Copies { Get-Process Fly -ErrorAction SilentlyContinue | Where-Object Path -like "$dir\*" }
$old = Get-Version $Exe; $new = Get-Version $Newer; "from $old to $new"
$l = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Loopback),$port; $l.Start()
$server = [PowerShell]::Create().AddScript({
  param($l, $file, $version, $port)
  $hash = (Get-FileHash $file).Hash.ToLower(); $size = (Get-Item $file).Length; $base = "http://127.0.0.1:$port"
  $list = "[{""tag_name"":""v$version"",""draft"":false,""assets"":[{""name"":""Fly.exe"",""size"":$size,""digest"":""sha256:$hash"",""browser_download_url"":""$base/file""}]}]"
  while ($true) {
    $c = $l.AcceptTcpClient()
    try {
      $n = $c.GetStream(); $r = New-Object IO.StreamReader $n; $ask = $r.ReadLine(); while ($r.ReadLine()) { }
      $body = if ($ask -like 'GET /file *') { [IO.File]::OpenRead($file) } else { New-Object IO.MemoryStream (,[Text.Encoding]::UTF8.GetBytes($list)) }
      $h = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Length: $($body.Length)`r`nConnection: close`r`n`r`n"); $n.Write($h,0,$h.Length); $body.CopyTo($n); $body.Close()
    } catch { } finally { $c.Close() }
  }
}).AddArgument($l).AddArgument($Newer).AddArgument($new).AddArgument($port)
[void]$server.BeginInvoke()
try {
  [IO.File]::WriteAllText("$cfg\config.json", (@{receive_folder="$dir\inbox";transfer_port=52656;discovery_port=52655;show_overlay=$false;clipboard_sync=$false} | ConvertTo-Json))
  $first = Start-Process $app -ArgumentList '--profile','updatetest','--background','--update-from',"http://127.0.0.1:$port/" -PassThru
  $w = [Diagnostics.Stopwatch]::StartNew(); while (-not $first.HasExited -and $w.Elapsed.TotalSeconds -lt 40) { Start-Sleep -Milliseconds 50 }
  $gone = [Diagnostics.Stopwatch]::StartNew(); "old version closed by itself after $([math]::Round($w.Elapsed.TotalSeconds,1)) s: $($first.HasExited)"
  while (-not ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object Port -eq 52656) -and $gone.Elapsed.TotalSeconds -lt 15) { Start-Sleep -Milliseconds 20 }
  $now = @(Get-Copies); "new version is up $($gone.ElapsedMilliseconds) ms later: $($now.Count -eq 1 -and $now[0].Id -ne $first.Id)"
  "installed version: $(Get-Version $app), same file: $((Get-FileHash $app).Hash -eq (Get-FileHash $Newer).Hash)"
  "settings kept: $((Get-Content "$cfg\config.json" -Raw | ConvertFrom-Json).transfer_port -eq 52656)"
  $w.Restart(); while ((Test-Path "$app.old" -ErrorAction SilentlyContinue) -and $w.Elapsed.TotalSeconds -lt 10) { Start-Sleep -Milliseconds 100 }
  "files: $((Get-ChildItem $dir -File).Name -join ', ')"
} finally {
  Get-Copies | ForEach-Object { Stop-Process -Id $_.Id; $_.WaitForExit() }
  $l.Stop()
  Start-Sleep -Milliseconds 200; Remove-Item -Recurse $cfg, $dir
}
