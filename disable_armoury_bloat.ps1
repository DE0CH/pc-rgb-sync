$log = "C:\Users\USER\.gemini\antigravity\scratch\pc-rgb-sync\disable_armoury_bloat.log"
"$(Get-Date -Format HH:mm:ss) Disabling noisy Armoury Crate services & tasks (keeping LightingService intact)..." | Out-File $log -Encoding utf8

# Services to disable (NEVER touch LightingService!)
$services = @(
    'ArmouryCrateService',
    'ROG Live Service',
    'Aura Wallpaper Service',
    'AsusUpdateCheck',
    'AsusROGLSLService',
    'asus',
    'asusm'
)

foreach ($svc in $services) {
    $s = Get-Service -Name $svc -ErrorAction SilentlyContinue
    if ($s) {
        Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
        Set-Service -Name $svc -StartupType Disabled -ErrorAction SilentlyContinue
        "$(Get-Date -Format HH:mm:ss) Disabled service: $svc (was $($s.Status)/$($s.StartType))" | Out-File $log -Append -Encoding utf8
    }
}

# Stop stray user-session helpers / popups immediately
$procs = @(
    'ArmouryCrate.UserSessionHelper',
    'ArmourySocketServer',
    'ArmourySwAgent',
    'ASUS DriverHub',
    'AuraWallpaperService',
    'ROGLiveService',
    'asus_framework'
)
foreach ($p in $procs) {
    Stop-Process -Name $p -Force -ErrorAction SilentlyContinue
}

# Disable Armoury Crate & ASUS update/driver scheduled tasks
$tasks = @('ArmourySocketServer', 'AsusDriverHub', 'ScanForUpdatesAsUser')
foreach ($tn in $tasks) {
    $t = Get-ScheduledTask -TaskName $tn -ErrorAction SilentlyContinue
    if ($t) {
        Disable-ScheduledTask -TaskName $tn -ErrorAction SilentlyContinue | Out-Null
        "$(Get-Date -Format HH:mm:ss) Disabled scheduled task: $tn" | Out-File $log -Append -Encoding utf8
    }
}

# Verify LightingService is still healthy and running!
$ls = Get-Service -Name 'LightingService' -ErrorAction SilentlyContinue
"$(Get-Date -Format HH:mm:ss) LightingService status: $($ls.Status) ($($ls.StartType))" | Out-File $log -Append -Encoding utf8
"$(Get-Date -Format HH:mm:ss) Done!" | Out-File $log -Append -Encoding utf8
