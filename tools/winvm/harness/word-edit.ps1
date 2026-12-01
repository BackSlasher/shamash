<#
Opens a seed document in Word in the INTERACTIVE session of the VM user (the service attaches to the Word of its own session; a Word
started straight from ssh lives in session 0 and the tools would say "no document is open in Word") and puts the cursor in paragraph 3.

  tools/winvm/ssh.sh 'powershell -NoProfile -ExecutionPolicy Bypass -File "\\host.lan\Data\harness\word-edit.ps1" -Path "C:\Users\shamash\Documents\מאמרים\מאמר על ירושלים - לעריכה.docx"'
  ... -SelectParagraph2   selects paragraph 2 instead (cursor variant "selection")
  ... -TrackOn            opens with track changes on
  ... -Protected          opens the file in Protected View (ProtectedViewWindows.Open), like a mail attachment or a download; mark it first with
                          Set-Content -Path <doc> -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3"; with -Eval, `$pv is ActiveProtectedViewWindow and `$d is null while it is in front
  ... -View readmode|web50  after opening, puts the window in Read Mode, or in Web Layout at 50% zoom (fixtures of the word-view cases)
  -EvalB64 <base64 of UTF-16LE expr>   same as -Eval without any shell quoting problems (the VM cases use this through ssh)
  -Eval '<expr>'          instead of opening: runs the expression in the interactive session with $w (Word), $d (ActiveDocument) and $s (Selection) set, prints the result

Prints one line: cursor paragraph, selection length, track changes. Copy the harness folder to ~/vm/shamash-win11/shared/harness/ first.
#>
param(
    [string]$Path,
    [string]$Eval,
    [string]$EvalB64,
    [switch]$SelectParagraph2,
    [switch]$TrackOn,
    [string]$View,
    [switch]$Protected,
    [switch]$Inner
)
$ErrorActionPreference = 'Stop'

if (-not $Inner) {
    # Re-run this script in the interactive session through a one-shot scheduled task, then wait for it.
    $local = Join-Path $env:TEMP 'word-edit-inner.ps1'
    Copy-Item -Force $PSCommandPath $local
    $out = Join-Path $env:TEMP 'word-edit-inner.out'
    Remove-Item -Force $out -ErrorAction SilentlyContinue
    $args2 = "-NoProfile -ExecutionPolicy Bypass -File `"$local`" -Path `"$Path`" -Inner" + $(if ($Eval) { ' -EvalB64 ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Eval)) } elseif ($EvalB64) { ' -EvalB64 ' + $EvalB64 }) + $(if ($SelectParagraph2) { ' -SelectParagraph2' }) + $(if ($TrackOn) { ' -TrackOn' }) + $(if ($View) { " -View $View" }) + $(if ($Protected) { ' -Protected' })
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $args2
    $principal = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive
    Register-ScheduledTask -TaskName 'ShamashWordEdit' -Action $action -Principal $principal -Force | Out-Null
    Start-ScheduledTask -TaskName 'ShamashWordEdit'
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 1
        if ((Get-ScheduledTask -TaskName 'ShamashWordEdit').State -ne 'Running' -and (Test-Path $out)) { break }
    }
    Unregister-ScheduledTask -TaskName 'ShamashWordEdit' -Confirm:$false
    if (Test-Path $out) { Get-Content -Encoding UTF8 $out } else { 'ERROR: the interactive task did not finish' }
    return
}

$out = Join-Path $env:TEMP 'word-edit-inner.out'
try {
try { $word = [Runtime.InteropServices.Marshal]::GetActiveObject('Word.Application') } catch { $word = New-Object -ComObject Word.Application }
if ($EvalB64) {
    $Eval = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($EvalB64))
    $w = $word; $s = $word.Selection
    $d = try { $word.ActiveDocument } catch { $null }          # throws while a Protected View window is in front
    $pv = try { $word.ActiveProtectedViewWindow } catch { $null }
    (Invoke-Expression $Eval | Out-String).Trim() | Set-Content -Encoding UTF8 $out
    return
}
$word.Visible = $true
if ($Protected) {
    $pvw = $word.ProtectedViewWindows.Open($Path)
    $pvw.Activate()
    "opened in protected view: $($pvw.Document.FullName); protected view windows: $($word.ProtectedViewWindows.Count); documents: $($word.Documents.Count)" | Set-Content -Encoding UTF8 $out
    return
}
$doc = $null
foreach ($d in $word.Documents) { if ($d.FullName -eq $Path) { $doc = $d } }
if (-not $doc) { $doc = $word.Documents.Open($Path) }
$doc.Activate()
$doc.TrackRevisions = [bool]$TrackOn
if ($SelectParagraph2) {
    $r = $doc.Paragraphs.Item(2).Range
    $word.Selection.SetRange($r.Start, $r.End - 1)       # the text of paragraph 2 without its paragraph mark
} else {
    $r = $doc.Paragraphs.Item(3).Range
    $word.Selection.SetRange($r.Start + 10, $r.Start + 10)   # an insertion point inside paragraph 3
}
if ($View -eq 'readmode') { $word.ActiveWindow.View.ReadingLayout = $true }
elseif ($View -eq 'web50') { $word.ActiveWindow.View.Type = 6; $word.ActiveWindow.View.Zoom.Percentage = 50 }
$sel = $word.Selection
$p = $doc.Range(0, $sel.Paragraphs.Item(1).Range.Start).Paragraphs.Count
if ($sel.Paragraphs.Item(1).Range.Start -gt 0) { $p++ } else { $p = 1 }
"opened: $($doc.Name); cursor paragraph: $p; selected characters: $($sel.End - $sel.Start); track changes: $($doc.TrackRevisions)" | Set-Content -Encoding UTF8 $out
} catch { "ERROR: $($_.Exception.Message)" | Set-Content -Encoding UTF8 $out }
