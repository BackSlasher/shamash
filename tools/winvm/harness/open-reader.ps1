# Opens a PDF in Adobe Acrobat Reader on the interactive desktop (through a one-shot scheduled task, since a GUI started over ssh is invisible)
# at the given page, then waits for the window. Needs Reader installed once (see README, "Adobe Acrobat Reader").
param([Parameter(Mandatory)][string]$Path, [int]$Page = 1, [int]$WaitSeconds = 12)
$exe = 'C:\Program Files\Adobe\Acrobat DC\Acrobat\Acrobat.exe'
$a = New-ScheduledTaskAction -Execute $exe -Argument "/A page=$Page `"$Path`""
Register-ScheduledTask -TaskName shamash-test-open-reader -Action $a -Force -User $env:USERNAME | Out-Null
Start-ScheduledTask -TaskName shamash-test-open-reader
Start-Sleep $WaitSeconds
Unregister-ScheduledTask -TaskName shamash-test-open-reader -Confirm:$false -ErrorAction SilentlyContinue
