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

Replaces ASUS's ~295 MB / ~55%-of-a-core Electron app with a 100% procedurally rendered `720×720` sharp-edged (`0px` radius) **Matrix Halftone + Swiss Grid** telemetry dashboard synced to the exact same RGB wave:

- **GPU (RTX 5070 Ti):** Temp, load, and power draw via native NVIDIA `nvml.dll`
- **CPU (Ryzen 7 9800X3D):** Tctl/Tdie temp via signed `PawnIO` (`AMDFamily17.bin` SMN `0x00059800`) + load & clock via Windows performance counters
- **AIO Pump RPM:** Nuvoton NCT6701D Super-IO Bank 4 via signed `PawnIO` (`LpcIO.bin`)
- **Memory:** Live usage via `GlobalMemoryStatusEx`
- **Live rolling 64-sample thermal sparklines** for CPU & GPU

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
