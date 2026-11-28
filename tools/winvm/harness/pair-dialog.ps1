<#
Opens the PC service's "Pair phone" dialog through the tray icon and saves a full-screen screenshot of it.
Must run in the INTERACTIVE session (through a one-shot scheduled task), e.g.:
  schtasks /Create /TN shamash-test-open /TR "powershell -NoProfile -ExecutionPolicy Bypass -File \\host.lan\Data\harness\pair-dialog.ps1" /SC ONCE /ST 00:00 /F
  schtasks /Run /TN shamash-test-open
Output: \\host.lan\Data\pair-qr.png (screenshot) and \\host.lan\Data\pair-dialog.log (what happened).
  -NewCode clicks "New code" in an open dialog (codes last 10 minutes, one use), then screenshots.
  -Close   only closes the dialog (Escape on the window) instead of opening it.
Copy the harness folder to ~/vm/shamash-win11/shared/harness/ first.
#>
param([string]$Out = '\\host.lan\Data\pair-qr.png', [string]$Log = '\\host.lan\Data\pair-dialog.log', [switch]$Close, [switch]$NewCode)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Nat {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
}
'@
function L($m) { "$(Get-Date -Format HH:mm:ss) $m" | Add-Content -Path $Log }
Remove-Item -Force $Log -ErrorAction SilentlyContinue
$root = [Windows.Automation.AutomationElement]::RootElement
$C = [Windows.Automation.ControlType]
function Find($scope, $cond, $depth = 'Descendants') { $scope.FindFirst([Windows.Automation.TreeScope]::$depth, $cond) }
function ByName($n) { New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, $n) }
function Dialog { $all = $root.FindAll('Children', [Windows.Automation.Condition]::TrueCondition); foreach ($w in $all) { if ($w.Current.Name -like '*Pair phone*' -and $w.Current.ClassName -like 'WindowsForms*') { return $w } } }
function Click($el, [switch]$Right) {
  $r = $el.Current.BoundingRectangle; $x = [int]($r.X + $r.Width / 2); $y = [int]($r.Y + $r.Height / 2)
  [Nat]::SetCursorPos($x, $y) | Out-Null; Start-Sleep -Milliseconds 300
  if ($Right) { [Nat]::mouse_event(8, 0, 0, 0, [UIntPtr]::Zero); [Nat]::mouse_event(16, 0, 0, 0, [UIntPtr]::Zero) }
  else { [Nat]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); [Nat]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero) }
}
if ($Close) { $d = Dialog; if ($d) { [Nat]::SetForegroundWindow([IntPtr]$d.Current.NativeWindowHandle) | Out-Null; Start-Sleep -Milliseconds 300; [Windows.Forms.SendKeys]::SendWait('{ESC}'); L 'closed' } else { L 'no dialog' }; exit 0 }
if (Dialog) { L 'dialog already open' } else {
  $tray = Find $root (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ClassNameProperty, 'Shell_TrayWnd'))
  $btn = $null
  for ($try = 0; $try -lt 2 -and -not $btn; $try++) {
    $btns = $tray.FindAll('Descendants', (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, $C::Button)))
    foreach ($b in $btns) { if ($b.Current.Name -like '*Shamash*') { $btn = $b; break } }
    if (-not $btn) {
      # promoted icons live in the notification area; if it is in the overflow, open the chevron
      foreach ($b in $btns) { L "button: $($b.Current.Name)" }
      $chev = $btns | Where-Object { $_.Current.Name -like '*hidden icons*' -or $_.Current.AutomationId -eq 'NotificationChevron' } | Select-Object -First 1
      if ($chev) { Click $chev; Start-Sleep 1 ; $ov = Find $root (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ClassNameProperty, 'TopLevelWindowForOverflowXamlIsland')); if ($ov) { $tray = $ov } }
    }
  }
  if (-not $btn) { L 'FAIL: no Shamash tray button'; exit 1 }
  L "tray button: $($btn.Current.Name)"
  Click $btn -Right; Start-Sleep 1
  $item = $null
  for ($i = 0; $i -lt 10 -and -not $item; $i++) {
    # match with a wildcard: the file may be read as ANSI by Windows PowerShell, so avoid the literal ellipsis
    $mi = $root.FindAll('Descendants', (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, $C::MenuItem)))
    foreach ($m in $mi) { if ($m.Current.Name -like 'Pair phone*') { $item = $m; break } }
    if ($i -eq 9 -and -not $item) { foreach ($m in $mi) { L "menuitem: $($m.Current.Name)" } }
    if (-not $item) { Start-Sleep -Milliseconds 500 }
  }
  if (-not $item) { L 'FAIL: no Pair phone menu item'; exit 1 }
  try { $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); L 'invoked' } catch { L "invoke failed ($_), clicking"; Click $item }
}
$d = $null
for ($i = 0; $i -lt 30 -and -not $d; $i++) { $d = Dialog; if (-not $d) { Start-Sleep -Milliseconds 500 } }
if (-not $d) { L 'FAIL: dialog did not appear'; exit 1 }
$h = [IntPtr]$d.Current.NativeWindowHandle
if ($NewCode) { $nb = Find $d (ByName 'New code'); if ($nb) { $nb.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); L 'new code requested' } else { L 'no New code button' } }
[Nat]::ShowWindow($h, 9) | Out-Null; [Nat]::SetForegroundWindow($h) | Out-Null
Start-Sleep 4   # the code is fetched from the home server
$sc = [Windows.Forms.Screen]::PrimaryScreen.Bounds
$bmp = New-Object Drawing.Bitmap $sc.Width, $sc.Height
$g = [Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($sc.Location, [Drawing.Point]::Empty, $sc.Size)
$bmp.Save($Out, [Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()
L "saved $Out"
