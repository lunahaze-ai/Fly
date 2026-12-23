# Runs two copies of the published exe under temporary profiles and pairs them through the real UI (UI Automation).
# Clipboard sharing is off, so the user's clipboard is not touched. Saves pictures of FlickFile's own windows only.
param([string]$Exe = "$PSScriptRoot\..\publish\FlickFile.exe", [string]$Shots = "$env:TEMP\FlickFileTests\ui")
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices; using System.Text; using System.Collections.Generic;
public static class Win { public delegate bool P(IntPtr h, IntPtr l);
 [DllImport("user32")] static extern bool EnumWindows(P p, IntPtr l); [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint id);
 [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n); [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f); public struct R { public int L,T,Rr,B; } [DllImport("user32")] public static extern bool GetWindowRect(IntPtr h, out R r);
 [DllImport("user32")] public static extern bool SetProcessDPIAware();
 public static IntPtr Find(int pid, string title) { IntPtr f = IntPtr.Zero; EnumWindows((h,l)=>{ uint id; GetWindowThreadProcessId(h, out id); var s=new StringBuilder(200); GetWindowText(h,s,200); if (id==pid && IsWindowVisible(h) && s.ToString()==title) { f=h; return false; } return true; }, IntPtr.Zero); return f; } }
'@
[void][Win]::SetProcessDPIAware()
New-Item -ItemType Directory -Force $Shots | Out-Null
$Ui=[Windows.Automation.AutomationElement]; $all=[Windows.Automation.TreeScope]::Descendants
function Wait-For([scriptblock]$f, [string]$what, [int]$sec = 10) { $w=[Diagnostics.Stopwatch]::StartNew(); while ($w.Elapsed.TotalSeconds -lt $sec) { $r = & $f; if ($r) { return $r }; Start-Sleep -Milliseconds 60 }; throw "timed out: $what" }
function Get-Root($p) { $h=[Win]::Find($p.Id,'FlickFile'); if ($h -ne [IntPtr]::Zero) { $Ui::FromHandle($h) } }
function Find-Named($p, [string]$name) { $r = Get-Root $p; if ($r) { $r.FindAll($all, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like $name -and -not $_.Current.IsOffscreen } | Select-Object -First 1 } }
function Invoke-Named($p, [string]$name) { $x=$null
  # A button's inner text has the same name, so only take what can be pressed or selected.
  $e = Wait-For { $r = Get-Root $p; if ($r) { $r.FindAll($all, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like $name -and -not $_.Current.IsOffscreen -and $_.Current.IsEnabled -and ($_.Current.ControlType.ProgrammaticName -match 'Button|ListItem') } | Select-Object -First 1 } } "$name"
  if ($e.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$x)) { $x.Invoke() } else { $e.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() } }
function Save-Shot($p, [string]$title, [string]$file) { $h=[Win]::Find($p.Id,$title); if ($h -eq [IntPtr]::Zero) { "no window: $title"; return }
  $r=New-Object Win+R; [void][Win]::GetWindowRect($h,[ref]$r); $b=New-Object Drawing.Bitmap ($r.Rr-$r.L),($r.B-$r.T); $g=[Drawing.Graphics]::FromImage($b); $dc=$g.GetHdc(); [void][Win]::PrintWindow($h,$dc,2); $g.ReleaseHdc($dc); $b.Save("$Shots\$file.png"); "$file $($b.Width)x$($b.Height)" }

$profiles = 'uitesta','uitestb'; $ps = @()
foreach ($n in $profiles) { if (Test-Path "$env:APPDATA\FlickFile-$n") { throw "profile $n exists already" } }
try {
  $i = 0
  foreach ($n in $profiles) {
    New-Item -ItemType Directory "$env:APPDATA\FlickFile-$n" | Out-Null
    [IO.File]::WriteAllText("$env:APPDATA\FlickFile-$n\config.json", (@{receive_folder="$env:TEMP\FlickFileTests\$n";transfer_port=52641+$i;discovery_port=52640;clipboard_sync=$false;show_overlay=($i -eq 0)} | ConvertTo-Json))
    $sw=[Diagnostics.Stopwatch]::StartNew(); $ps += Start-Process $Exe -ArgumentList '--profile',$n -PassThru
    [void](Wait-For { Get-Root $ps[$i] } "window $n"); "window $n visible after $($sw.ElapsedMilliseconds) ms"; $i++
  }
  $a,$b = $ps
  Invoke-Named $a 'Pair with *uitestb'
  $c1 = Wait-For { Find-Named $a 'Code *' } 'code on A'; $c2 = Wait-For { Find-Named $b 'Code *' } 'code on B'
  "same code on both: $($c1.Current.Name -eq $c2.Current.Name)"
  Save-Shot $a 'FlickFile' 'real-code'
  Invoke-Named $a 'The codes match'; Invoke-Named $b 'The codes match'
  [void](Wait-For { Find-Named $a 'Connected' } 'A connected'); [void](Wait-For { Find-Named $b 'Connected' } 'B connected'); 'both connected'
  Start-Sleep -Milliseconds 700
  Save-Shot $a 'FlickFile' 'real-home'; Save-Shot $a 'FlickFile drop area' 'real-tab'
  Invoke-Named $a 'Settings'; Start-Sleep -Milliseconds 500; Save-Shot $a 'FlickFile' 'real-settings'
  # Closing hides the window; starting the program again brings it back.
  $Ui::FromHandle([Win]::Find($a.Id,'FlickFile')).GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
  [void](Wait-For { [Win]::Find($a.Id,'FlickFile') -eq [IntPtr]::Zero } 'window hidden'); "still running after close: $(-not $a.HasExited)"
  Start-Sleep 2; $a.Refresh(); $t=$a.TotalProcessorTime; Start-Sleep 5; $a.Refresh()
  "window closed: idle CPU $(($a.TotalProcessorTime-$t).TotalMilliseconds) ms in 5 s, working set $([math]::Round($a.WorkingSet64/1MB)) MB, private $([math]::Round($a.PrivateMemorySize64/1MB)) MB"
  Start-Process $Exe -ArgumentList '--profile','uitesta'; [void](Wait-For { Get-Root $a } 'window back'); 'second start brings the window back'
  foreach ($p in $a,$b) { Invoke-Named $p 'Settings'; $e = Wait-For { (Get-Root $p).FindAll($all,[Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -eq 'Remove paired computer' } | Select-Object -First 1 } 'remove'
    $e.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Invoke-Named $p 'Remove'; [void](Wait-For { Find-Named $p 'Pair your other computer' } 'unpaired') }
  'pairing removed on both'
} finally {
  foreach ($p in $ps) { if (-not $p.HasExited) { Stop-Process -Id $p.Id; $p.WaitForExit() } }
  foreach ($n in $profiles) { Remove-Item -Recurse "$env:APPDATA\FlickFile-$n" -ErrorAction SilentlyContinue }
  cmdkey /list | Select-String 'target=(FlickFile/uitest\S+)' | ForEach-Object { [void](cmdkey /delete:$($_.Matches[0].Groups[1].Value)) }
  "leftover keys: $((cmdkey /list | Select-String 'FlickFile/uitest').Count)"
}
