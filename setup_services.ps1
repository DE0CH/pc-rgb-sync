$ErrorActionPreference = 'Stop'
# Set Lian Li L-Connect services to Manual so they don't overwrite our custom 30s Strimer wave on boot
Set-Service -Name 'LConnectService' -StartupType Manual -ErrorAction SilentlyContinue
Set-Service -Name 'LConnectServiceWatcher' -StartupType Manual -ErrorAction SilentlyContinue
Stop-Service -Name 'LConnectServiceWatcher' -Force -ErrorAction SilentlyContinue
Stop-Service -Name 'LConnectService' -Force -ErrorAction SilentlyContinue

# Remove L-Connect 3 from HKLM Run if present
Remove-ItemProperty -Path 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'L-Connect 3' -ErrorAction SilentlyContinue
Remove-ItemProperty -Path 'HKLM:\Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Run' -Name 'L-Connect 3' -ErrorAction SilentlyContinue

# Verify
Get-Service -Name 'LConnectService','LConnectServiceWatcher','CorsairDeviceControlService','LightingService' | ForEach-Object {
  "$($_.Name): Status=$($_.Status) StartType=$($_.StartType)"
}
