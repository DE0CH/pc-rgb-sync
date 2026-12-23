$log = "C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync\reset_aura_usb.log"
"$(Get-Date -Format HH:mm:ss) Stopping LightingService & CorsairDeviceControlService..." | Out-File $log -Encoding utf8
Stop-Service LightingService -Force -ErrorAction SilentlyContinue
Stop-Service CorsairDeviceControlService -Force -ErrorAction SilentlyContinue
Stop-Process -Name AacAmbientLighting -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2

"$(Get-Date -Format HH:mm:ss) Disabling USB\VID_0B05&PID_1CD2\9876543210..." | Out-File $log -Append -Encoding utf8
Disable-PnpDevice -InstanceId 'USB\VID_0B05&PID_1CD2\9876543210' -Confirm:$false -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2

"$(Get-Date -Format HH:mm:ss) Re-enabling USB\VID_0B05&PID_1CD2\9876543210..." | Out-File $log -Append -Encoding utf8
Enable-PnpDevice -InstanceId 'USB\VID_0B05&PID_1CD2\9876543210' -Confirm:$false -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3

$tStart = Get-Date
"$(Get-Date -Format HH:mm:ss) Starting LightingService..." | Out-File $log -Append -Encoding utf8
Start-Service LightingService

for ($i = 0; $i -lt 35; $i++) {
    Start-Sleep -Seconds 1
    $item = Get-Item "C:\Program Files (x86)\LightingService\LastProfile.xml" -ErrorAction SilentlyContinue
    if ($item -and $item.LastWriteTime -gt $tStart) {
        "$(Get-Date -Format HH:mm:ss) LastProfile.xml updated! Length=$($item.Length)" | Out-File $log -Append -Encoding utf8
        Start-Sleep -Seconds 2
        break
    }
}
"$(Get-Date -Format HH:mm:ss) Reset complete." | Out-File $log -Append -Encoding utf8
