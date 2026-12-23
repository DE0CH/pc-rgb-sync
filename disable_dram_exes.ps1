$ErrorActionPreference = 'Stop'
Stop-Service -Name 'LightingService' -Force -ErrorAction SilentlyContinue
Get-Process -Name 'Aac3572DramHal_x64','Aac3572DramHal_x86','AacKingstonDramHal_x64','AacKingstonDramHal_x86','RgbSync' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

$exes = @(
  'C:\Program Files\ASUS\ASUS_Aac_DRAM\Aac3572DramHal_x64.exe',
  'C:\Program Files\ASUS\ASUS_Aac_DRAM\Aac3572DramHal_x86.exe',
  'C:\Program Files\ASUS\KINGSTON_Aac_DRAM\AacKingstonDramHal_x64.exe',
  'C:\Program Files\ASUS\KINGSTON_Aac_DRAM\AacKingstonDramHal_x86.exe'
)
foreach ($e in $exes) {
  if (Test-Path $e) {
    Rename-Item -Path $e -NewName ((Split-Path $e -Leaf) + '.disabled') -Force
    Write-Output "Disabled: $e"
  }
}

Start-Service -Name 'LightingService'
Write-Output "LightingService restarted cleanly with ZERO unused DRAM HALs!"
