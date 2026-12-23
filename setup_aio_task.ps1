$log = "C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync\setup_aio_task.log"
"$(Get-Date -Format HH:mm:ss) Deploying updated RgbSync.exe..." | Out-File $log -Encoding utf8

Stop-Process -Name 'ROG STRIX LC & SLC IV Series' -Force -ErrorAction SilentlyContinue
Disable-ScheduledTask -TaskName 'StartRogstrixlcAndSlcivSeries' -ErrorAction SilentlyContinue | Out-Null

# 1. Gracefully stop old RgbSync (releases ASUS Aura COM cleanly!)
& 'C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync\RgbSync.exe' --stop 2>$null
for ($i = 0; $i -lt 10; $i++) {
    if (-not (Get-Process -Name 'RgbSync' -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 500
}
Stop-ScheduledTask -TaskName 'PcRgbDisplaySync' -ErrorAction SilentlyContinue
Stop-Process -Name 'RgbSync' -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800

# 2. Swap in new build (delete old first so Move-Item never fails with "file exists")
if (Test-Path 'C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync\RgbSync_new.exe') {
    Remove-Item 'C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync\RgbSync.exe' -Force -ErrorAction Stop
    Move-Item 'C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync\RgbSync_new.exe' 'C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync\RgbSync.exe' -Force -ErrorAction Stop
    "$(Get-Date -Format HH:mm:ss) Swapped RgbSync.exe cleanly!" | Out-File $log -Append -Encoding utf8
}

# 3. Ensure task allows clean restarts (StopExisting) and launch now
$action = New-ScheduledTaskAction -Execute "wscript.exe" -Argument '"C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync\launch_hidden.vbs"' -WorkingDirectory "C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync"
$trigger = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Days 0) -MultipleInstances StopExisting
Register-ScheduledTask -TaskName "PcRgbDisplaySync" -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName "PcRgbDisplaySync"
"$(Get-Date -Format HH:mm:ss) Started PcRgbDisplaySync!" | Out-File $log -Append -Encoding utf8
