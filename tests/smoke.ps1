# Starts the published exe under a temporary profile and measures startup, memory and idle CPU.
param([string]$Exe = "$PSScriptRoot\..\publish\FlickFile.exe")
$dir = "$env:APPDATA\FlickFile-smoke"
if (Test-Path $dir) { throw "exists already: $dir" }
$inbox = Join-Path $env:TEMP 'FlickFileTests\smoke-inbox'
New-Item -ItemType Directory $dir | Out-Null
try {
  [IO.File]::WriteAllText("$dir\config.json", (@{receive_folder=$inbox;transfer_port=52636;discovery_port=52635;show_overlay=$false;clipboard_sync=$false;start_with_windows=$false} | ConvertTo-Json))
  foreach ($run in 1,2) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process $Exe -ArgumentList '--profile','smoke','--background' -PassThru
    $up = $false
    while (-not $up -and $sw.Elapsed.TotalSeconds -lt 8) {
      $up = [bool]([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object Port -eq 52636)
      if (-not $up) { Start-Sleep -Milliseconds 10 }
    }
    "run ${run}: listening=$up after $($sw.ElapsedMilliseconds) ms"
    if ($run -eq 1) { Stop-Process -Id $p.Id; $p.WaitForExit() }
  }
  $q = Start-Process $Exe -ArgumentList '--profile','smoke','--background' -PassThru
  "second copy exits by itself: $($q.WaitForExit(5000))"
  Start-Sleep 3; $p.Refresh(); $c = $p.TotalProcessorTime
  Start-Sleep 10; $p.Refresh()
  "idle CPU: $(($p.TotalProcessorTime - $c).TotalMilliseconds) ms in 10 s"
  "memory: working set $([math]::Round($p.WorkingSet64/1MB)) MB, private $([math]::Round($p.PrivateMemorySize64/1MB)) MB; running=$(-not $p.HasExited)"
} finally {
  if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id; $p.WaitForExit() }
  Remove-Item -Recurse $dir
}
