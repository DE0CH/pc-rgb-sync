# pc-rgb-sync

Lightweight, single-clock unified RGB and AIO LCD controller for Windows — built to replace bloated vendor suites (Armoury Crate UI, iCUE UI, L-Connect 3, and the ROG Strix LC IV Electron app) with one tiny native binary.

## What It Drives (Locked to One Master Clock)

All four subsystems lock onto the Lian Li dongle's live 1600 Hz (`0.625 ms`) hardware `SysClock` via a software PLL and share a 30-second cool-side wave (`Cyan #00E5FF → Electric Blue #1E7DFF → Deep Violet #9628FF → Magenta #FF19EB`), with zero dark bands and zero phase drift:

| Subsystem | Transport / API | Rate | Details |
| :--- | :--- | :--- | :--- |
| **Lian Li Strimer Wireless ×2** | Onboard MCU loop uploaded via `RF_RgbSync` (`lianli.slv3.dll`) + 1600 Hz `SysClock` PLL | 16 FPS | Uploads a 480-frame (`62.5 ms/frame = 30.000 s` exact, ~3.6–4.0 KB compressed) onboard loop once at startup; polls `QuerryMasterMac()` every 2 s and syncs both cables every 30 s |
| **ASUS MB, GPU, Case Fans, AIO Strip** | `aura.sdk.1` COM (cached `IAuraRgbLight` handles) | 10 FPS | Tracks the visible front-facing half (`pos 0.5..1.0`, center `0.75`) of the Strimer cables |
| **Corsair Vengeance RGB DDR5 RAM** | Native P/Invoke to `CorsairDeviceControlServiceAPI.dll` (`CDCS*`) | 10 FPS | Direct per-LED control via Corsair's SMBus service without running the iCUE GUI |
| **ASUS ROG Strix LC IV `720×720` LCD** | Raw USB HID (`VID_0B05&PID_1DE8`, 1025-byte reports) | 30 FPS | HTTP-over-HID (`0x5A`) handshake + pipelined `DataFrameTLV` (`0x5C`) JPEG frames (`LockBits` + 2 Hz cached overlay) |

## Procedural AIO Display (`AioDisplay.cs`)

Replaces ASUS's ~295 MB / ~55%-of-a-core Electron app with a 100% procedurally rendered `720×720` sharp-edged (`0px` radius) **3D Perlin Halftone + Swiss Grid** telemetry dashboard synced to the exact same 30 s RGB wave:

- **Background:** 2-octave domain-warped 3D gradient Perlin noise driving a `36×36` halftone square grid with an 18% wave-phase hue falloff from blob core to rim (`< 0.6 ms/frame` via `LockBits`, zero per-frame allocations)
- **Typography & Unified 12° ROG Slant:** Custom pure-90° Razor Square vector numeral engine (`0–9`, `°C`, zero curves) sharing one unified `12°` angle with geometric `//` slashes, slanted tag edges, and slanted segmented bars
- **GPU (RTX 5070 Ti):** Temp, load, power draw, and live fan RPM (`0DB` idle stop) via native NVIDIA `nvml.dll`
- **CPU (Ryzen 7 9800X3D):** Tctl/Tdie temp via signed `PawnIO` (`AMDFamily17.bin` SMN `0x00059800`) + load & clock via Windows performance counters
- **System Fans & Silent Pump Watchdog:** Nuvoton `NCT6701D` (`0xD806`) Super-IO Bank 4 via signed `PawnIO` (`LpcIO.bin`); displays real PWM fan RPM while silently monitoring the AIO pump in the background (surfaces a `PUMP // FAULT CHECK` alert only if a previously active pump stalls)
- **System Uptime & Thermal History:** Quiet `DUR HH:MM:SS` uptime counter in the header + rolling 64-sample thermal sparklines for CPU & GPU

### Measured Footprint (All 692 LEDs + 30 FPS `720×720` LCD Running Live)

- **CPU:** ~0.6% total CPU (~9% of 1 logical thread on a 16-thread 9800X3D; render < 0.5 ms, USB HID ~14 ms)
- **RAM:** ~117 MB total (1 process)
- **Disk I/O:** 0 B/s steady-state writes

## Files

- `RgbSync.cs` — Master clock, palette wave, ASUS Aura / Corsair CDCS / Lian Li Strimer Wireless live RF workers, and graceful `--stop` event hook.
- `AioDisplay.cs` — Raw USB HID (`0x5A` / `0x5C`) protocol client, `NVML` + `PawnIO` sensor reader, and `720×720` procedural Matrix Halftone + Swiss Grid renderer.
- `display-preview/index.html` & `serve.ps1` — Local interactive browser preview used to design the procedural AIO display concepts.
- `build.ps1` — Compiles `RgbSync.cs` + `AioDisplay.cs` via .NET Framework 4.8 `csc.exe`.
- `launch_hidden.vbs` / `run_stream.bat` / `setup_aio_task.ps1` — Hidden launcher and elevated `ONLOGON` Scheduled Task setup (`PcRgbDisplaySync`) that disables ASUS's Electron startup task.
- `disable_unused_dram_hals.ps1` / `disable_dram_exes.ps1` — Disables unused third-party ASUS DRAM HALs that otherwise wedge the AMD B850 SMBus controller and freeze Corsair RAM RGB.
- `disable_armoury_bloat.ps1` — Disables noisy Armoury Crate background services & update tasks (killing popups and freeing ~250 MB RAM) while keeping `LightingService` intact.
- `reset_aura_usb.ps1` / `setup_services.ps1` — Helper scripts for resetting the motherboard USB AURA controller and switching L-Connect 3 services to manual startup.

## Building & Running

1. Ensure the vendor runtime dependencies are installed on your machine (no GUIs need to run):
   - `C:\Program Files\Lian-Li\L-Connect 3\lianli.slv3.dll` & `slv3.models.dll`
   - `CorsairDeviceControlServiceAPI.dll` (copied alongside `RgbSync.exe` from iCUE 5)
   - `C:\Program Files\PawnIO\PawnIOLib.dll` + signed `AMDFamily17.bin` & `LpcIO.bin` alongside `RgbSync.exe` (for CPU temp & pump RPM)
2. Update `STRIMER_MACS` and `STRIMER_LEDS` in `RgbSync.cs` to match your own Strimer Wireless devices (found in `C:\ProgramData\Lian-Li\L-Connect 3\slv3\config\BindingSet.Config`).
3. Build with:
   ```powershell
   .\build.ps1
   ```
4. Register the elevated logon task (or run `.\RgbSync.exe` directly):
   ```powershell
   .\setup_aio_task.ps1
   ```
5. Stop cleanly (releasing ASUS Aura COM control):
   ```powershell
   .\RgbSync.exe --stop
   ```

## Engineering & Troubleshooting Lessons

### Standby / Shutdown Lights Off (Without Cutting USB Power)
- **ROG Strix LC IV LCD (`VID_0B05&PID_1DE8`):** Send `POST displayInSleep {"enable":false}` once (persists `"displayInSleep": 0` in AIO flash) and hook Windows shutdown/suspend (`SetConsoleCtrlHandler` + `SystemEvents.SessionEnding` / `PowerModeChanged`) to send `realtimeDisplay {"enable":false}` and `power {"event":"suspend"}` before exit.
- **ASUS Motherboard RGB (`LightingService`):** Hand-editing `<scene key="Non-S0">` in `LastProfile.xml` gets overwritten on cold boot because `LightingService` reads `BIOS_NS0_isEnabled`. Apply `Non-S0 = mode 0` through `IServiceMediator.SetProfile("Mainboard", <funcid=4>)` or set **BIOS → Advanced → Onboard Devices Configuration → LED Lighting → Sleep/Hibernate/Soft Off → Aura Off / Stealth Mode**.

### Hardware-First Bisecting
- **Always bisect hardware vs. OS before diving into driver/HID logs:** Check whether lights turn on during **BIOS POST** (before Windows loads) and verify physical case controls first. On cases with an integrated ARGB hub, holding the front-panel LED button toggles between **Off / Preset / Motherboard Sync** — if the motherboard USB controller (`VID_0B05&PID_1CD2`, `asMediaHal`) logs valid `41 05 00 00` HID writes while all external ARGB headers stay dark, check the hub/button state first.
- **Windows Fast Startup (`HiberbootEnabled=1`)** hibernates `LightingService` across shutdowns and PSU power cycles (`PBT_APMSUSPEND` → `RestoreLed`), keeping the same PID alive until an explicit `Restart-Service LightingService` or Windows **Restart**.

### Hardware Protocol Limits & Gotchas
- **Lian Li Strimer Wireless (`VID_0416&PID_8040/8041`):** The onboard MCU rejects loops above ~512 frames or ~5 KB compressed (`480` frames @ `16.0 FPS` with 5-bit `& 0xF8` channel quantization compresses to `3.6–4.0 KB` and plays smoothly). Send RF data packets `1..N` back-to-back with `0 ms` sleep, and never set `bind_to_master = false` in memory while `MasterDevice.Run()` is running (it transmits an RF unbind command).
- **ROG Strix LC IV `720×720` LCD:** Enforces a strict `5.0 s` watchdog (`"timeout": 5`) after `realtimeDisplay {"enable":true}`. Defer the HID handshake until frame #1 is already rendered in memory (after `PerformanceCounter`/PawnIO init), use a 3-slot handoff (`inFlightSlot`) to prevent buffer tearing, and auto-resync after any >3 s sleep/wake gap.
- **Corsair DDR5 RAM on AMD B850:** Disable unused third-party ASUS DRAM HALs (`disable_unused_dram_hals.ps1`) so they don't contend on the AMD SMBus controller and freeze `CorsairDeviceControlService`.
- **Nuvoton `NCT6701D` (`0xD806`) via PawnIO `LpcIO.bin`:** Direct `ioctl_pio_inb/outb` to `0x295/0x296` returns `0` until you unlock the Super-IO chip (`ioctl_select_slot(0)` → write `0x87, 0x87` to `0x2E` → `ioctl_find_bars()` → read LDN `0x0B` HWM BAR at `0x60` → exit with `0xAA`). On `NCT6798D/NCT6701D`, the 7 Bank-4 16-bit fan RPM registers are `0x4C0, 0x4C2, 0x4C4, 0x4C6, 0x4C8, 0x4CA, 0x4CE` (`0x4CC` is skipped).
