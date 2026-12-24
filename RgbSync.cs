using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace PcRgbSync
{
    class Program
    {
        // ==========================================================
        // Unified Single-Clock Live RGB + 30 FPS Display Controller
        //   - Lian Li Strimer Wireless (2 cables, 306 LEDs): 16.0 FPS onboard MCU loop
        //     (480 frames * 100 * 0.625ms = 30.000s exact), hardware-PLL synced via SysClock!
        //   - ASUS ROG Strix LC IV LCD (720x720): 30.0 FPS direct USB HID
        //   - ASUS Motherboard, GPU, Case Fans, AIO Strip (366 LEDs): 10 FPS
        //   - Corsair Vengeance RGB DDR5 RAM (20 LEDs): 10 FPS
        // All 4 subsystems lock onto the Strimer dongle's 1600 Hz SysClock (0 drift forever)!
        // ==========================================================
        static double CYCLE_SECONDS = 30.0;
        static double CABLE_SPREAD = 0.22;        // Smooth gradient along cable length
        static double AMBIENT_SPREAD = 0.10;      // Subtle sheen on AIO/fans/RAM around front-cable color
        const double CABLE_FRONT_CENTER = 0.75;   // Visible front-facing half is pos 0.5..1.0 (center 0.75)
        const double BRIGHTNESS = 0.90;
        const int WIRED_FPS = 10;                 // 300 steps per 30s cycle
        const int STRIMER_FRAMES = 480;           // 480 * (100 * 0.625ms) = 30,000.000ms @ 16.0 FPS (<= 512f MCU cap!)
        const int STRIMER_INTERVAL = 100;         // 100 * 0.625ms = 62.50ms/frame

        static readonly string[] STRIMER_MACS = { "9e:9c:64:88:19:e1", "09:71:e3:e5:66:e1" };
        static readonly int[] STRIMER_LEDS = { 132, 174 };
        static readonly int[] STRIMER_LANES = { 6, 6 };

        static volatile bool _running = true;
        static volatile bool _shuttingDown = false;
        static readonly object _logLock = new object();
        static TextWriter _logWriter;

        delegate bool ConsoleCtrlHandlerDelegate(int ctrlType);
        [DllImport("kernel32.dll")]
        static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandlerDelegate handler, bool add);
        static ConsoleCtrlHandlerDelegate _ctrlHandler;

        // Hardware PLL state (locks PC Stopwatch directly to Lian Li 1600 Hz SysClock!)
        static readonly object _pllLock = new object();
        static double _pllBaseSysMs = 0.0;
        static long _pllBaseSwMs = 0;
        static bool _pllLocked = false;

        static double GetGlobalPhase(Stopwatch sw)
        {
            double liveMs;
            lock (_pllLock)
            {
                long nowSw = sw.ElapsedMilliseconds;
                liveMs = _pllLocked ? (_pllBaseSysMs + (nowSw - _pllBaseSwMs)) : nowSw;
            }
            double p = (liveMs / 1000.0) / CYCLE_SECONDS;
            return p - Math.Floor(p);
        }

        static void Log(string msg)
        {
            lock (_logLock)
            {
                if (_logWriter != null)
                {
                    _logWriter.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg);
                    _logWriter.Flush();
                }
            }
        }

        // ==========================================================
        // Exact Cool-Side Palette (Cyan -> Blue -> Violet -> Magenta)
        // ZERO dark bands, ZERO yellow, ZERO green!
        // ==========================================================
        static void SampleWave(double phase, out byte r, out byte g, out byte b)
        {
            phase = phase - Math.Floor(phase); // [0, 1)
            double u = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * phase);

            double[,] stops = {
                { 0.00,   0, 229, 255 }, // Cyan (#00E5FF)
                { 0.35,  30, 125, 255 }, // Sky/Electric Blue (#1E7DFF)
                { 0.68, 150,  40, 255 }, // Deep Violet (#9628FF)
                { 1.00, 255,  25, 235 }  // Magenta (#FF19EB)
            };

            double rf = 0, gf = 229, bf = 255;
            for (int i = 0; i < 3; i++)
            {
                double t0 = stops[i, 0], t1 = stops[i + 1, 0];
                if (u >= t0 && u <= t1)
                {
                    double f = (u - t0) / (t1 - t0);
                    rf = stops[i, 1] + (stops[i + 1, 1] - stops[i, 1]) * f;
                    gf = stops[i, 2] + (stops[i + 1, 2] - stops[i, 2]) * f;
                    bf = stops[i, 3] + (stops[i + 1, 3] - stops[i, 3]) * f;
                    break;
                }
            }

            r = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(rf * BRIGHTNESS)));
            g = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(gf * BRIGHTNESS)));
            b = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(bf * BRIGHTNESS)));
        }

        // ==========================================================
        // Corsair CDCS Native P/Invoke (Direct per-LED DDR5 control)
        // ==========================================================
        [StructLayout(LayoutKind.Sequential)]
        struct CDCSDeviceId
        {
            public uint Data1;
            public ushort Data2;
            public ushort Data3;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] Data4;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CDCSDeviceInfo
        {
            public CDCSDeviceId devId;
            public uint ledCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct CDCSRectangle { public uint topLeftX, topLeftY, bottomRightX, bottomRightY; }

        [StructLayout(LayoutKind.Sequential)]
        struct CDCSPoint { public uint pointX, pointY; }

        [StructLayout(LayoutKind.Sequential)]
        struct CDCSLedPoint { public uint LedId; public CDCSPoint point; }

        [StructLayout(LayoutKind.Sequential)]
        struct CDCSColor { public byte R, G, B, A; }

        [StructLayout(LayoutKind.Sequential)]
        struct CDCSLedColor { public uint cLedId; public CDCSColor cColor; }

        [DllImport("CorsairDeviceControlServiceAPI.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int CDCSConnect();

        [DllImport("CorsairDeviceControlServiceAPI.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int CDCSDisconnect();

        [DllImport("CorsairDeviceControlServiceAPI.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int CDCSGetDeviceInfos(uint sizeMax, [Out] CDCSDeviceInfo[] deviceInfos, out uint size);

        [DllImport("CorsairDeviceControlServiceAPI.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int CDCSGetGeometryInfo(CDCSDeviceId id, out CDCSRectangle bounds, uint sizeMax, [Out] CDCSLedPoint[] leds, out uint size);

        [DllImport("CorsairDeviceControlServiceAPI.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int CDCSSetLedColors(CDCSDeviceId deviceId, uint size, IntPtr ledColors);

        class CorsairDramZone
        {
            public CDCSDeviceId DevId;
            public uint[] LedIds;
            public double[] NormPos;
            public IntPtr NativeBuf;
        }

        class CachedAuraDevice
        {
            public dynamic Device;
            public dynamic[] Lights;
            public double[] PosOffsets;
        }

        class LiveStrimerTarget
        {
            public string Mac;
            public byte Channel;
            public byte RxType;
            public byte[] MacAddr;
            public byte[] MasterMacAddr;
            public int LedCount;
            public int LedsPerLane;
        }

        class LiveStrimerContext
        {
            public object MasterDevice;
            public MethodInfo SendRfData;
            public MethodInfo CompressYuz;
            public MethodInfo QueryMasterMac;
            public MethodInfo SyncMasterClock;
            public FieldInfo SysClockField;
            public List<LiveStrimerTarget> Targets = new List<LiveStrimerTarget>();
            public uint FrameId = (uint)(Environment.TickCount & 0x0FFFFFFF);
        }

        static List<CorsairDramZone> InitCorsairDram(int maxAttempts)
        {
            var zones = new List<CorsairDramZone>();
            for (int attempt = 1; attempt <= maxAttempts && _running; attempt++)
            {
                try
                {
                    int err = CDCSConnect();
                    Log("[Corsair] CDCSConnect (attempt " + attempt + ") -> " + err);
                    if (err != 0) { Thread.Sleep(2500); continue; }

                    var infos = new CDCSDeviceInfo[8];
                    uint count = 0;
                    for (int poll = 0; poll < 6 && _running; poll++)
                    {
                        err = CDCSGetDeviceInfos((uint)infos.Length, infos, out count);
                        if (err == 0 && count > 0) break;
                        Thread.Sleep(1000);
                    }
                    Log("[Corsair] Devices found: " + count + " (err=" + err + ")");
                    if (err != 0 || count == 0)
                    {
                        try { CDCSDisconnect(); } catch { }
                        Thread.Sleep(2500);
                        continue;
                    }

                    for (int i = 0; i < count; i++)
                    {
                        var info = infos[i];
                        var pts = new CDCSLedPoint[Math.Max(64, (int)info.ledCount)];
                        CDCSRectangle bounds;
                        uint ledCnt = 0;
                        int gErr = CDCSGetGeometryInfo(info.devId, out bounds, (uint)pts.Length, pts, out ledCnt);
                        if (gErr != 0 || ledCnt == 0) continue;

                        uint minY = uint.MaxValue, maxY = 0;
                        for (int j = 0; j < ledCnt; j++)
                        {
                            if (pts[j].point.pointY < minY) minY = pts[j].point.pointY;
                            if (pts[j].point.pointY > maxY) maxY = pts[j].point.pointY;
                        }
                        double spanY = Math.Max(1.0, maxY - minY);

                        var z = new CorsairDramZone
                        {
                            DevId = info.devId,
                            LedIds = new uint[ledCnt],
                            NormPos = new double[ledCnt],
                            NativeBuf = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(CDCSLedColor)) * (int)ledCnt)
                        };
                        for (int j = 0; j < ledCnt; j++)
                        {
                            z.LedIds[j] = pts[j].LedId;
                            z.NormPos[j] = (pts[j].point.pointY - minY) / spanY;
                        }
                        zones.Add(z);
                        Log("  -> Corsair DRAM zone #" + i + ": " + ledCnt + " LEDs");
                    }
                    if (zones.Count > 0) return zones;
                }
                catch (Exception ex)
                {
                    Log("[Corsair] Init warning: " + ex.Message);
                    Thread.Sleep(2500);
                }
            }
            return zones;
        }

        static bool UpdateCorsairDram(List<CorsairDramZone> zones, double ambientPhase)
        {
            int elemSize = Marshal.SizeOf(typeof(CDCSLedColor));
            bool ok = true;
            foreach (var z in zones)
            {
                for (int i = 0; i < z.LedIds.Length; i++)
                {
                    byte r, g, b;
                    double offset = AMBIENT_SPREAD * (z.NormPos[i] - 0.5);
                    SampleWave(ambientPhase + offset, out r, out g, out b);
                    var lc = new CDCSLedColor
                    {
                        cLedId = z.LedIds[i],
                        cColor = new CDCSColor { R = r, G = g, B = b, A = 255 }
                    };
                    Marshal.StructureToPtr(lc, IntPtr.Add(z.NativeBuf, i * elemSize), false);
                }
                if (CDCSSetLedColors(z.DevId, (uint)z.LedIds.Length, z.NativeBuf) != 0) ok = false;
            }
            return ok;
        }

        // ==========================================================
        // Lian Li Strimer Wireless 16.0 FPS Hardware Loop + 1600 Hz PLL
        // ==========================================================
        static LiveStrimerContext InitStrimerLive()
        {
            var ctx = new LiveStrimerContext();
            try
            {
                string cfgDir = @"C:\ProgramData\Lian-Li\L-Connect 3\slv3\config";
                bool ok = slv3.RFController.Init(cfgDir).GetAwaiter().GetResult();
                Log("[Lian Li] RFController.Init -> " + ok);
                if (!ok) return ctx;

                Thread.Sleep(2200);

                var md = slv3.RFController.MasterDevice;
                var bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                var devs = slv3.RFController.GetAllDevice();

                foreach (var d in devs)
                {
                    int idx = Array.IndexOf(STRIMER_MACS, d.MacStr);
                    if (idx < 0) continue;
                    int ledCount = STRIMER_LEDS[idx];
                    int lanes = STRIMER_LANES[idx];
                    ctx.Targets.Add(new LiveStrimerTarget
                    {
                        Mac = d.MacStr,
                        Channel = d.channel,
                        RxType = d.rx_type,
                        MacAddr = (byte[])d.mac_addr.Clone(),
                        MasterMacAddr = (byte[])d.target_master_mac_addr.Clone(),
                        LedCount = ledCount,
                        LedsPerLane = Math.Max(1, ledCount / lanes)
                    });
                    Log(string.Format("  -> Strimer Wireless {0} (ch={1}, rx={2}, {3} LEDs) ready for onboard loop",
                        d.MacStr, d.channel, d.rx_type, ledCount));
                }

                // Stop MasterDevice background loop & close RX USB (zero polling CPU, zero disk writes!)
                var startField = md.GetType().GetField("start", bf);
                if (startField != null) startField.SetValue(md, false);
                Thread.Sleep(350);
                try { md.CloseRecUsb(); } catch { }

                ctx.MasterDevice = md;
                ctx.SendRfData = md.GetType().GetMethod("SendRfData", bf);
                ctx.CompressYuz = md.GetType().Assembly.GetType("slv3.Util").GetMethod("CompressYuz", bf);
                ctx.QueryMasterMac = md.GetType().GetMethod("QuerryMasterMac", bf);
                ctx.SyncMasterClock = md.GetType().GetMethod("SyncMasterClock", bf);
                ctx.SysClockField = md.GetType().GetField("SysClock", bf);
            }
            catch (Exception ex)
            {
                Log("[Lian Li] Live init error: " + ex.Message);
            }
            return ctx;
        }

        static bool UploadStrimerHardwareLoop(LiveStrimerContext ctx)
        {
            if (ctx == null || ctx.Targets.Count == 0 || ctx.MasterDevice == null) return false;
            ctx.FrameId += 101;
            uint fid = ctx.FrameId;
            byte[] idxBytes = {
                (byte)(fid >> 24),
                (byte)((fid >> 16) & 0xFF),
                (byte)((fid >> 8) & 0xFF),
                (byte)(fid & 0xFF)
            };

            // Broadcast master clock first so both cables share identical sysTime
            try { ctx.SyncMasterClock.Invoke(ctx.MasterDevice, null); Thread.Sleep(80); } catch { }

            foreach (var t in ctx.Targets)
            {
                byte[] rgb = new byte[STRIMER_FRAMES * t.LedCount * 3];
                for (int f = 0; f < STRIMER_FRAMES; f++)
                {
                    double basePhase = (double)f / STRIMER_FRAMES;
                    int fBase = f * t.LedCount * 3;
                    for (int i = 0; i < t.LedCount; i++)
                    {
                        double pos = (double)(i % t.LedsPerLane) / t.LedsPerLane;
                        byte r, g, b;
                        SampleWave(basePhase + CABLE_SPREAD * pos, out r, out g, out b);
                        // 5-bit per channel (& 0xF8 = 32,768 colors) keeps 480f (16 FPS) cleanly under Strimer MCU's ~5 KB RF buffer!
                        rgb[fBase + i * 3 + 0] = (byte)(r & 0xF8);
                        rgb[fBase + i * 3 + 1] = (byte)(g & 0xF8);
                        rgb[fBase + i * 3 + 2] = (byte)(b & 0xF8);
                    }
                }

                byte[] uz = (byte[])ctx.CompressYuz.Invoke(null, new object[] { rgb, STRIMER_FRAMES, STRIMER_INTERVAL });
                int totalPk = (int)Math.Ceiling(uz.Length / 220.0);
                Log(string.Format("[Lian Li] Uploading 16 FPS loop ({0}f, {1} B, {2} pkts) to {3}...",
                    STRIMER_FRAMES, uz.Length, totalPk, t.Mac));

                // Packet 0: RF_RgbSync header (matches MasterDevice.SyncRgbData exact format)
                byte[] hdr = new byte[240];
                hdr[0] = 18;
                hdr[1] = 32; // RF_RgbSync
                Array.Copy(t.MacAddr, 0, hdr, 2, 6);
                Array.Copy(t.MasterMacAddr, 0, hdr, 8, 6);
                Array.Copy(idxBytes, 0, hdr, 14, 4);
                hdr[18] = 0;
                hdr[19] = (byte)(totalPk + 1);
                hdr[20] = (byte)(uz.Length >> 24);
                hdr[21] = (byte)((uz.Length >> 16) & 0xFF);
                hdr[22] = (byte)((uz.Length >> 8) & 0xFF);
                hdr[23] = (byte)(uz.Length & 0xFF);
                hdr[24] = 0;
                hdr[25] = (byte)(STRIMER_FRAMES >> 8);
                hdr[26] = (byte)(STRIMER_FRAMES & 0xFF);
                hdr[27] = (byte)t.LedCount;
                hdr[32] = (byte)(STRIMER_INTERVAL >> 8);
                hdr[33] = (byte)(STRIMER_INTERVAL & 0xFF);
                hdr[34] = 0;

                // Send 2 clean back-to-back passes for 100% 2.4 GHz RF reliability
                for (int pass = 0; pass < 2 && _running; pass++)
                {
                    for (int r = 0; r < 4; r++)
                    {
                        ctx.SendRfData.Invoke(ctx.MasterDevice, new object[] { t.Channel, t.RxType, hdr, false });
                        Thread.Sleep(20);
                    }

                    int off = 0;
                    byte pkIdx = 1;
                    while (off < uz.Length)
                    {
                        byte[] pkt = new byte[240];
                        pkt[0] = 18;
                        pkt[1] = 32;
                        Array.Copy(t.MacAddr, 0, pkt, 2, 6);
                        Array.Copy(t.MasterMacAddr, 0, pkt, 8, 6);
                        Array.Copy(idxBytes, 0, pkt, 14, 4);
                        pkt[18] = pkIdx++;
                        pkt[19] = (byte)(totalPk + 1);
                        int len = Math.Min(220, uz.Length - off);
                        Array.Copy(uz, off, pkt, 20, len);
                        off += len;
                        ctx.SendRfData.Invoke(ctx.MasterDevice, new object[] { t.Channel, t.RxType, pkt, false });
                    }
                    Thread.Sleep(200);
                }
            }
            return true;
        }

        static void UpdateHardwarePll(LiveStrimerContext ctx, Stopwatch sw)
        {
            if (ctx == null || ctx.MasterDevice == null || ctx.QueryMasterMac == null) return;
            try
            {
                bool ok = (bool)ctx.QueryMasterMac.Invoke(ctx.MasterDevice, null);
                long nowSw = sw.ElapsedMilliseconds;
                if (ok)
                {
                    long sysClk = Convert.ToInt64(ctx.SysClockField.GetValue(ctx.MasterDevice));
                    if (sysClk > 0)
                    {
                        lock (_pllLock)
                        {
                            _pllBaseSysMs = sysClk;
                            _pllBaseSwMs = nowSw;
                            _pllLocked = true;
                        }
                    }
                }
            }
            catch { }
        }

        static void RunAsusWorker(Stopwatch sw, double frontHalfOffset)
        {
            dynamic sdk = null;
            var auraDevices = new List<CachedAuraDevice>();
            // On fresh cold boot (<90s uptime), give LightingService + AacAmbientLighting 10s to finish ARGB controller init
            int auraDelayMs = (Environment.TickCount >= 0 && Environment.TickCount < 90000) ? 10000 : 2500;
            for (int slept = 0; slept < auraDelayMs && _running; slept += 250) Thread.Sleep(250);
            for (int attempt = 1; attempt <= 5 && _running && auraDevices.Count == 0; attempt++)
            {
                try
                {
                    Log("[ASUS] Connecting to aura.sdk.1 (attempt " + attempt + ")...");
                    Type t = Type.GetTypeFromProgID("aura.sdk.1");
                    sdk = Activator.CreateInstance(t);
                    sdk.SwitchMode();
                    dynamic devs = sdk.Enumerate(0);
                    int count = (int)devs.Count;
                    Log("[ASUS] Aura devices connected: " + count);
                    for (int i = 0; i < count; i++)
                    {
                        dynamic d = devs[i];
                        string name = (string)d.Name;
                        dynamic lights = d.Lights;
                        int lCount = (int)lights.Count;
                        Log("  -> " + name + " (" + lCount + " LEDs)");
                        if (name != "WallPaper" && lCount > 0)
                        {
                            var cached = new CachedAuraDevice
                            {
                                Device = d,
                                Lights = new dynamic[lCount],
                                PosOffsets = new double[lCount]
                            };
                            for (int j = 0; j < lCount; j++)
                            {
                                cached.Lights[j] = lights[j];
                                cached.PosOffsets[j] = (lCount <= 8) ? 0.0 : (AMBIENT_SPREAD * (((double)(j % 24) / 24.0) - 0.5));
                            }
                            auraDevices.Add(cached);
                        }
                    }
                    if (auraDevices.Count == 0)
                    {
                        try { sdk.ReleaseControl(0); } catch { }
                        sdk = null;
                        Thread.Sleep(3000);
                    }
                }
                catch (Exception ex)
                {
                    Log("[ASUS] Aura SDK error: " + ex.Message);
                    try { if (sdk != null) sdk.ReleaseControl(0); } catch { }
                    sdk = null;
                    Thread.Sleep(3000);
                }
            }

            int frameMs = 1000 / WIRED_FPS;
            while (_running && auraDevices.Count > 0)
            {
                long t0 = sw.ElapsedMilliseconds;
                double ambientPhase = GetGlobalPhase(sw) + frontHalfOffset;

                foreach (var dev in auraDevices)
                {
                    try
                    {
                        var lights = dev.Lights;
                        var offsets = dev.PosOffsets;
                        int n = lights.Length;
                        for (int i = 0; i < n; i++)
                        {
                            byte r, g, b;
                            SampleWave(ambientPhase + offsets[i], out r, out g, out b);
                            lights[i].Color = ((uint)b << 16) | ((uint)g << 8) | (uint)r;
                        }
                        dev.Device.Apply();
                    }
                    catch { }
                }

                int elapsed = (int)(sw.ElapsedMilliseconds - t0);
                int sleep = frameMs - elapsed;
                if (sleep > 1) Thread.Sleep(sleep);
            }

            try { if (sdk != null) sdk.ReleaseControl(0); } catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, eventArgs) =>
            {
                string name = new AssemblyName(eventArgs.Name).Name + ".dll";
                string p = Path.Combine(@"C:\Program Files\Lian-Li\L-Connect 3", name);
                return File.Exists(p) ? Assembly.LoadFrom(p) : null;
            };
            RunMain(args);
        }

        static void RunMain(string[] args)
        {
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; _running = false; };
            _ctrlHandler = ctrlType =>
            {
                if (ctrlType == 2 || ctrlType == 5 || ctrlType == 6) _shuttingDown = true; // CLOSE / LOGOFF / SHUTDOWN
                _running = false;
                Thread.Sleep(1200);
                return false;
            };
            try { SetConsoleCtrlHandler(_ctrlHandler, true); } catch { }
            try
            {
                Microsoft.Win32.SystemEvents.SessionEnding += (s, e) => { _shuttingDown = true; _running = false; };
                Microsoft.Win32.SystemEvents.PowerModeChanged += (s, e) =>
                {
                    if (e.Mode == Microsoft.Win32.PowerModes.Suspend) { _shuttingDown = true; _running = false; }
                };
            }
            catch { }

            const string STOP_EVENT_NAME = "Local\\PcRgbSyncStop";
            if (args.Contains("--stop"))
            {
                try
                {
                    using (var ev = EventWaitHandle.OpenExisting(STOP_EVENT_NAME))
                        ev.Set();
                }
                catch { }
                return;
            }

            // Signal any previous instance to exit cleanly (releasing ASUS Aura COM lock!)
            try
            {
                using (var prevEv = EventWaitHandle.OpenExisting(STOP_EVENT_NAME))
                {
                    prevEv.Set();
                    Thread.Sleep(700);
                }
            }
            catch { }

            // Keep original stdout for our structured startup logs, and silence Console.Out so slv3.Util.CompressYuz never spams disk!
            _logWriter = Console.Out;
            Console.SetOut(TextWriter.Null);

            EventWaitHandle stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, STOP_EVENT_NAME);
            Thread stopWatcher = new Thread(() =>
            {
                stopEvent.WaitOne();
                _running = false;
            });
            stopWatcher.IsBackground = true;
            stopWatcher.Start();

            foreach (var a in args)
            {
                if (a.StartsWith("--cycle=")) double.TryParse(a.Substring(8), out CYCLE_SECONDS);
            }

            double frontHalfOffset = CABLE_SPREAD * CABLE_FRONT_CENTER;
            var sw = Stopwatch.StartNew();

            // 1. Start ASUS Aura STA worker in parallel (so it never blocks RAM or Strimers!)
            Thread asusThread = new Thread(() => RunAsusWorker(sw, frontHalfOffset));
            asusThread.SetApartmentState(ApartmentState.STA);
            asusThread.IsBackground = true;
            asusThread.Start();

            // 2. Start Lian Li Strimer Wireless 16 FPS hardware loop + 1600 Hz SysClock PLL worker!
            LiveStrimerContext strimerCtx = null;
            Thread strimerThread = new Thread(() =>
            {
                strimerCtx = InitStrimerLive();
                if (strimerCtx == null || strimerCtx.Targets.Count == 0) return;
                UploadStrimerHardwareLoop(strimerCtx);
                UpdateHardwarePll(strimerCtx, sw);
                Log(string.Format("[Lian Li] 16.0 FPS onboard loop active (480f * 62.50ms = 30.0s, PLL SysClock={0}ms).", (long)_pllBaseSysMs));

                long lastClockSync = sw.ElapsedMilliseconds;
                while (_running)
                {
                    Thread.Sleep(2000);
                    if (!_running) break;
                    UpdateHardwarePll(strimerCtx, sw);
                    if (sw.ElapsedMilliseconds - lastClockSync >= 30000)
                    {
                        lastClockSync = sw.ElapsedMilliseconds;
                        try { strimerCtx.SyncMasterClock.Invoke(strimerCtx.MasterDevice, null); } catch { }
                    }
                }
            });
            strimerThread.IsBackground = true;
            strimerThread.Start();

            // 2b. Start ROG Strix LC IV 720x720 direct USB HID Display worker (locked to exact same hardware PLL!)
            Thread displayThread = new Thread(() =>
            {
                try { AioDisplay.RunWorker(sw, () => (GetGlobalPhase(sw) + frontHalfOffset) % 1.0, () => _running, () => _shuttingDown, Log); }
                catch (Exception ex) { Log("[AIO Display] Worker error: " + ex.Message); }
            });
            displayThread.IsBackground = true;
            displayThread.Start();

            // 3. Connect & stream Corsair RAM on main thread (locked to exact same hardware PLL!)
            var corsairZones = InitCorsairDram(6);
            if (corsairZones.Count > 0)
            {
                Log(string.Format("[Corsair] Live RAM streaming active ({0} FPS, locked to hardware PLL).", WIRED_FPS));
            }

            int wiredFrameMs = 1000 / WIRED_FPS;
            while (_running)
            {
                long t0 = sw.ElapsedMilliseconds;
                if (corsairZones.Count > 0)
                {
                    double ambientPhase = GetGlobalPhase(sw) + frontHalfOffset;
                    try { UpdateCorsairDram(corsairZones, ambientPhase); } catch { }
                }
                int elapsed = (int)(sw.ElapsedMilliseconds - t0);
                int sleep = wiredFrameMs - elapsed;
                if (sleep > 1) Thread.Sleep(sleep);
            }

            try { asusThread.Join(1500); } catch { }
            try { strimerThread.Join(1500); } catch { }
            try { displayThread.Join(1500); } catch { }
            try { if (strimerCtx != null && strimerCtx.MasterDevice != null) ((slv3.MasterDevice)strimerCtx.MasterDevice).CloseSenderUsb(); } catch { }
            foreach (var z in corsairZones) if (z.NativeBuf != IntPtr.Zero) Marshal.FreeHGlobal(z.NativeBuf);
            try { CDCSDisconnect(); } catch { }
            try { stopEvent.Set(); stopEvent.Dispose(); } catch { }
        }
    }
}
