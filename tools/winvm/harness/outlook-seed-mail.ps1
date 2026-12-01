<#
Puts two test mails into the Inbox of the running Outlook (the interactive session, so it is the Outlook the service talks to) and removes
them again. The repo ships no PST (see tools/winvm/README.md), so the mail scenario data is created here instead of in a fixture.

  tools/winvm/ssh.sh 'powershell -NoProfile -ExecutionPolicy Bypass -File "\\host.lan\Data\harness\outlook-seed-mail.ps1" -Docx "C:\Users\shamash\Documents\מכתבים\מכתב לעירייה.docx"'
  ... -Count       prints how many test mails the Inbox holds (2 after seeding, and still 2 after a scenario: the tools never delete mail)
  ... -Remove      deletes the test mails (subjects starting "בדיקת קובץ מצורף") from the Inbox and Deleted Items

Mail 1, subject "בדיקת קובץ מצורף": body that points at the attachment, a .docx attachment named "חוות דעת בדיקה.docx" (a copy of -Docx).
Mail 2, subject "בדיקת קובץ מצורף שני": a dummy "tool.exe" attachment (the tool must refuse it by its extension).
Both are saved now, so Outlook stamps them as received now and they are the newest in the Inbox. Prints one line, "ERROR: ..." on failure.
Copy the harness folder to ~/vm/shamash-win11/shared/harness/ first.
#>
param(
    [string]$Docx,
    [switch]$Remove,
    [switch]$Count,
    [switch]$Inner
)
$ErrorActionPreference = 'Stop'
$prefix = -join ([char[]](0x05D1,0x05D3,0x05D9,0x05E7,0x05EA))   # "בדיקת"
$subject1 = "$prefix " + (-join ([char[]](0x05E7,0x05D5,0x05D1,0x05E5,0x20,0x05DE,0x05E6,0x05D5,0x05E8,0x05E3)))   # "בדיקת קובץ מצורף"
$subject2 = "$subject1 " + (-join ([char[]](0x05E9,0x05E0,0x05D9)))                                           # "... שני"
$attName = (-join ([char[]](0x05D7,0x05D5,0x05D5,0x05EA,0x20,0x05D3,0x05E2,0x05EA,0x20,0x05D1,0x05D3,0x05D9,0x05E7,0x05D4))) + ".docx"      # "חוות דעת בדיקה.docx"

if (-not $Inner) {
    $local = Join-Path $env:TEMP 'outlook-seed-mail-inner.ps1'
    Copy-Item -Force $PSCommandPath $local
    $out = Join-Path $env:TEMP 'outlook-seed-mail.out'
    Remove-Item -Force $out -ErrorAction SilentlyContinue
    $args2 = "-NoProfile -ExecutionPolicy Bypass -File `"$local`" -Inner" + $(if ($Docx) { " -Docx `"$Docx`"" }) + $(if ($Remove) { ' -Remove' }) + $(if ($Count) { ' -Count' })
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $args2
    $principal = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive
    Register-ScheduledTask -TaskName 'ShamashSeedMail' -Action $action -Principal $principal -Force | Out-Null
    Start-ScheduledTask -TaskName 'ShamashSeedMail'
    for ($i = 0; $i -lt 90; $i++) {
        Start-Sleep -Seconds 1
        if ((Get-ScheduledTask -TaskName 'ShamashSeedMail').State -ne 'Running' -and (Test-Path $out)) { break }
    }
    Unregister-ScheduledTask -TaskName 'ShamashSeedMail' -Confirm:$false
    if (Test-Path $out) { Get-Content -Encoding UTF8 $out } else { 'ERROR: the interactive task did not finish' }
    return
}

$out = Join-Path $env:TEMP 'outlook-seed-mail.out'
try {
    try { $ol = [Runtime.InteropServices.Marshal]::GetActiveObject('Outlook.Application') } catch { $ol = New-Object -ComObject Outlook.Application }
    $ns = $ol.GetNamespace('MAPI')
    $inbox = $ns.GetDefaultFolder(6)
    if ($Count) {
        $n = 0
        foreach ($it in $inbox.Items) { if ($it.Subject -like "$subject1*") { $n++ } }
        "$n" | Set-Content -Encoding UTF8 $out
        return
    }
    $removed = 0
    foreach ($folder in @($inbox, $ns.GetDefaultFolder(3))) {
        for ($i = $folder.Items.Count; $i -ge 1; $i--) {
            $it = $folder.Items.Item($i)
            if ($it.Subject -like "$subject1*") { $it.Delete(); $removed++ }
        }
    }
    if ($Remove) { "removed $removed test mails" | Set-Content -Encoding UTF8 $out; return }

    $tmp = Join-Path $env:TEMP 'shamash-seed-att'
    New-Item -Force -ItemType Directory $tmp | Out-Null
    $docxCopy = Join-Path $tmp $attName
    Copy-Item -Force $Docx $docxCopy
    $exe = Join-Path $tmp 'tool.exe'
    Set-Content -Path $exe -Value 'not a program'

    foreach ($spec in @(@($subject1, $docxCopy), @($subject2, $exe))) {
        # Inbox.Items.Add(olMailItem) throws "Value does not fall within the expected range" here; a created item
        # lands in Drafts and is moved into the Inbox after saving.
        $m = $ol.CreateItem(0)
        $m.Subject = $spec[0]
        $m.Body = $spec[0]
        $null = $m.Attachments.Add($spec[1])
        $m.Save()
        $m = $m.Move($inbox)
        # PR_MESSAGE_DELIVERY_TIME is read-only once the item exists ("Value does not fall within the expected range"),
        # so the received time is whatever Outlook stamps at Save (the creation time, i.e. now).
    }
    "seeded 2 test mails" | Set-Content -Encoding UTF8 $out
} catch { "ERROR: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))" | Set-Content -Encoding UTF8 $out }
