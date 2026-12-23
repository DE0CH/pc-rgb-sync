$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$slv3 = "C:\Program Files\Lian-Li\L-Connect 3"

& $csc /nologo /optimize+ /unsafe /platform:x64 `
    /r:"$slv3\lianli.slv3.dll" `
    /r:"$slv3\slv3.models.dll" `
    /r:Microsoft.CSharp.dll `
    /r:System.Drawing.dll `
    /out:"$PSScriptRoot\RgbSync.exe" `
    "$PSScriptRoot\RgbSync.cs" `
    "$PSScriptRoot\AioDisplay.cs"

Write-Output "Built $PSScriptRoot\RgbSync.exe successfully."
