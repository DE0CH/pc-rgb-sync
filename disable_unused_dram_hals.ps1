$ErrorActionPreference = 'Stop'

# Stop LightingService briefly so none of the unused DRAM HAL DLLs are locked
Stop-Service -Name 'LightingService' -Force -ErrorAction SilentlyContinue
Get-Process -Name 'RgbSync','ArmouryCrate' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

$unusedDramHals = @(
  'C:\Program Files\ENE\Aac_ENE RGB HAL\x64\AacHal_x64.dll',
  'C:\Program Files\ENE\Aac_ENE RGB HAL\x86\AacHal_x86.dll',
  'C:\Program Files\ENE\Aac_ENE_AIC_Marvell_HAL\AacHal_x64.dll',
  'C:\Program Files\ENE\Aac_ENE_AIC_Marvell_HAL\AacHal_x86.dll',
  'C:\Program Files\ENE\Aac_ENE_EHD_M2_HAL\AacHal_x64.dll',
  'C:\Program Files\ENE\Aac_ENE_EHD_M2_HAL\AacHal_x86.dll',
  'C:\Program Files\PD\Aac_Universal Holtek RGB DRAM\AacHal_x64.dll',
  'C:\Program Files\PD\Aac_Universal Holtek RGB DRAM\AacHal_x86.dll',
  'C:\Program Files\NUVOTON\Aac_NuDDR5Light\AacHal_x64.dll',
  'C:\Program Files\NUVOTON\Aac_NuDDR5Light\AacHal_x86.dll',
  'C:\Program Files\Patriot\Aac_Patriot Viper M2 SSD RGB\AacHal_x64.dll',
  'C:\Program Files\Patriot\Aac_Patriot Viper M2 SSD RGB\AacHal_x86.dll',
  'C:\Program Files\Patriot\Aac_Patriot Viper DRAM RGB\AacHal_x64.dll',
  'C:\Program Files\Patriot\Aac_Patriot Viper DRAM RGB\AacHal_x86.dll',
  'C:\Program Files\SONiX\Aac_SnDDR\AacSnDDRHal_x64.dll',
  'C:\Program Files\SONiX\Aac_SnDDR\AacSnDDRHal_x86.dll'
)

$count = 0
foreach ($dll in $unusedDramHals) {
  if (Test-Path $dll) {
    Rename-Item -Path $dll -NewName ((Split-Path $dll -Leaf) + '.disabled') -Force
    Write-Output "Disabled: $dll"
    $count++
  }
}

# Also disable SONiXDDR_ASUS kernel driver if present
Set-Service -Name 'SONiXDDR_ASUS_0_0_0_1' -StartupType Disabled -ErrorAction SilentlyContinue

Start-Service -Name 'LightingService'
Write-Output "Disabled $count unused third-party DRAM/SSD HAL DLLs and restarted LightingService."
