# Runs two copies of the published exe under temporary profiles and pairs them through the real UI (UI Automation).
# Clipboard sharing is off, so the user's clipboard is not touched. Saves pictures of Fly's own windows only.
param([string]$Exe = "$PSScriptRoot\..\publish\Fly.exe", [string]$Shots = "$env:TEMP\FlyTests\ui")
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
function Get-Root($p) { $h=[Win]::Find($p.Id,'Fly'); if ($h -ne [IntPtr]::Zero) { $Ui::FromHandle($h) } }
function Find-Named($p, [string]$name) { $r = Get-Root $p; if ($r) { $r.FindAll($all, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like $name -and -not $_.Current.IsOffscreen } | Select-Object -First 1 } }
function Invoke-Named($p, [string]$name) { $x=$null
  # A button's inner text has the same name, so only take what can be pressed or selected.
  $e = Wait-For { $r = Get-Root $p; if ($r) { $r.FindAll($all, [Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like $name -and -not $_.Current.IsOffscreen -and $_.Current.IsEnabled -and ($_.Current.ControlType.ProgrammaticName -match 'Button|ListItem') } | Select-Object -First 1 } } "$name"
  if ($e.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$x)) { $x.Invoke() } else { $e.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() } }
# The panels share one place on this screen: when one gets the focus, the other closes.
function Open-Panel($p, [string]$n) { if (-not (Get-Root $p)) { Start-Process $Exe -ArgumentList '--profile',$n; [void](Wait-For { Get-Root $p } "panel $n") } }
function Save-Shot($p, [string]$title, [string]$file) { $h=[Win]::Find($p.Id,$title); if ($h -eq [IntPtr]::Zero) { "no window: $title"; return }
  $r=New-Object Win+R; [void][Win]::GetWindowRect($h,[ref]$r); $b=New-Object Drawing.Bitmap ($r.Rr-$r.L),($r.B-$r.T); $g=[Drawing.Graphics]::FromImage($b); $dc=$g.GetHdc(); [void][Win]::PrintWindow($h,$dc,2); $g.ReleaseHdc($dc); $b.Save("$Shots\$file.png"); "$file $($b.Width)x$($b.Height)" }

$profiles = 'uitesta','uitestb'; $ps = @()
foreach ($n in $profiles) { if (Test-Path "$env:APPDATA\Fly-$n") { throw "profile $n exists already" } }
try {
  $i = 0
  foreach ($n in $profiles) {
    New-Item -ItemType Directory "$env:APPDATA\Fly-$n" | Out-Null
    [IO.File]::WriteAllText("$env:APPDATA\Fly-$n\config.json", (@{receive_folder="$env:TEMP\FlyTests\$n";transfer_port=52641+$i;discovery_port=52640;clipboard_sync=$false;show_overlay=($i -eq 0)} | ConvertTo-Json))
    $sw=[Diagnostics.Stopwatch]::StartNew(); $ps += Start-Process $Exe -ArgumentList '--profile',$n -PassThru
    [void](Wait-For { Get-Root $ps[$i] } "window $n"); "window $n visible after $($sw.ElapsedMilliseconds) ms"; $i++
  }
  $a,$b = $ps
  # B's panel is closed: the request is refused and B shows nothing.
  $Ui::FromHandle([Win]::Find($b.Id,'Fly')).GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close(); [void](Wait-For { [Win]::Find($b.Id,'Fly') -eq [IntPtr]::Zero } 'B closed')
  Invoke-Named $a 'Pair with *uitestb'; [void](Wait-For { Find-Named $a 'Open Fly on the other computer*' } 'refusal'); "closed panel refuses, B stays hidden: $([Win]::Find($b.Id,'Fly') -eq [IntPtr]::Zero)"
  Open-Panel $b 'uitestb'
  Invoke-Named $a 'Pair with *uitestb'
  $c1 = Wait-For { Find-Named $a 'Code *' } 'code on A'; $c2 = Wait-For { Find-Named $b 'Code *' } 'code on B'
  "same code on both: $($c1.Current.Name -eq $c2.Current.Name)"
  Save-Shot $a 'Fly' 'real-code'
  Invoke-Named $a 'Yes, pair'; Invoke-Named $b 'Yes, pair'
  Start-Sleep -Milliseconds 500
  Open-Panel $b 'uitestb'; [void](Wait-For { Find-Named $b 'Connected' } 'B connected'); Open-Panel $a 'uitesta'; [void](Wait-For { Find-Named $a 'Connected' } 'A connected'); 'both connected'
  Start-Sleep -Milliseconds 300
  Save-Shot $a 'Fly' 'real-home'; Save-Shot $a 'Fly drop area' 'real-edge'
  Invoke-Named $a 'Settings'; Start-Sleep -Milliseconds 300; Save-Shot $a 'Fly' 'real-settings'
  # Closing hides the panel; starting the program again opens it.
  foreach ($p in $a,$b) { $h=[Win]::Find($p.Id,'Fly'); if ($h -ne [IntPtr]::Zero) { $Ui::FromHandle($h).GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close() }; [void](Wait-For { [Win]::Find($p.Id,'Fly') -eq [IntPtr]::Zero } 'panel hidden') }
  "still running after close: $(-not $a.HasExited)"
  Start-Sleep 2; $a.Refresh(); $t=$a.TotalProcessorTime; Start-Sleep 5; $a.Refresh()
  "panel closed: idle CPU $(($a.TotalProcessorTime-$t).TotalMilliseconds) ms in 5 s, working set $([math]::Round($a.WorkingSet64/1MB)) MB, private $([math]::Round($a.PrivateMemorySize64/1MB)) MB"
  $sw=[Diagnostics.Stopwatch]::StartNew(); Start-Process $Exe -ArgumentList '--profile','uitesta'; [void](Wait-For { Get-Root $a } 'panel back'); "second start opens the panel after $($sw.ElapsedMilliseconds) ms"
  # A paired panel goes away as soon as another window gets the focus.
  $Ui::FromHandle([Win]::Find($a.Id,'Fly')).SetFocus(); Start-Sleep -Milliseconds 300
  Start-Process $Exe -ArgumentList '--profile','uitestb'; [void](Wait-For { Get-Root $b } 'panel B'); $Ui::FromHandle([Win]::Find($b.Id,'Fly')).SetFocus()
  [void](Wait-For { [Win]::Find($a.Id,'Fly') -eq [IntPtr]::Zero } 'panel A gone after focus moved'); 'panel closes when the focus moves'
  foreach ($p in @(@($a,'uitesta'),@($b,'uitestb'))) {
    Open-Panel $p[0] $p[1]
    Invoke-Named $p[0] 'Settings'; Invoke-Named $p[0] 'Connection'; Invoke-Named $p[0] 'Unpair'; Invoke-Named $p[0] 'Confirm unpair'; [void](Wait-For { Find-Named $p[0] 'Pair your computers' } 'unpaired') }
  'pairing removed on both'
} finally {
  foreach ($p in $ps) { if (-not $p.HasExited) { Stop-Process -Id $p.Id; $p.WaitForExit() } }
  foreach ($n in $profiles) { Remove-Item -Recurse "$env:APPDATA\Fly-$n" -ErrorAction SilentlyContinue }
  cmdkey /list | Select-String 'target=(Fly/uitest\S+)' | ForEach-Object { [void](cmdkey /delete:$($_.Matches[0].Groups[1].Value)) }
  "leftover keys: $((cmdkey /list | Select-String 'Fly/uitest').Count)"
}
