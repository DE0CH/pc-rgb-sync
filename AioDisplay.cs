using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PcRgbSync
{
    public static class AioDisplay
    {
        const int W = 720;
        const int H = 720;
        const int DISPLAY_FPS = 30;      // True 30 FPS (33.3ms budget) via LockBits + cached overlay!
        const long JPEG_QUALITY = 72L;   // Crisp razor edges (~50 KB -> ~17ms HID < 33.3ms budget = locked 30 FPS)
        const int HIST_LEN = 64;
        const int LUT_SIZE = 1024;

        // ==========================================================
        // Win32 USB HID + Overlapped I/O
        // ==========================================================
        [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid hidGuid);
        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInterfaces(IntPtr devInfo, IntPtr devInfoData, ref Guid ifaceGuid, uint idx, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr devInfo, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint detailSize, out uint reqSize, IntPtr devInfoData);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr devInfo);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(IntPtr h, byte[] buf, uint len, out uint written, ref NativeOverlapped ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(IntPtr h, byte[] buf, uint len, out uint read, ref NativeOverlapped ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetOverlappedResult(IntPtr h, ref NativeOverlapped ov, out uint bytes, bool wait);
        [DllImport("kernel32.dll")] static extern bool CancelIoEx(IntPtr h, IntPtr ov);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr ppd);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr ppd);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr ppd, out HIDP_CAPS caps);

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid InterfaceClassGuid; public uint Flags; public IntPtr Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices;
            public ushort NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }

        // ==========================================================
        // Native NVML (GPU) + GlobalMemoryStatusEx (RAM) + PawnIO (CPU Temp & Fans)
        // ==========================================================
        [DllImport("nvml.dll")] static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] static extern int nvmlShutdown();
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint idx, out IntPtr dev);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensorType, out uint temp);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint mW);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetFanSpeed(IntPtr dev, out uint speedPct);
        [StructLayout(LayoutKind.Sequential)] struct NvmlFanSpeedInfo { public uint version; public uint fan; public uint speed; }
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetFanSpeedRPM(IntPtr dev, ref NvmlFanSpeedInfo info);
        [StructLayout(LayoutKind.Sequential)] struct NvmlUtil { public uint gpu, mem; }
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out NvmlUtil u);
        [DllImport("kernel32.dll")] static extern ulong GetTickCount64();

        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int pawnio_open(out IntPtr handle);
        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int pawnio_load(IntPtr handle, byte[] blob, UIntPtr size);
        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        static extern int pawnio_execute(IntPtr handle, string name, ulong[] inBuf, UIntPtr inCount, ulong[] outBuf, UIntPtr outCount, out UIntPtr retCount);
        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int pawnio_close(IntPtr handle);

        // ==========================================================
        // Precomputed 1024-entry Color LUT (zero per-square trig!)
        // ==========================================================
        static readonly byte[] _lutR = new byte[LUT_SIZE];
        static readonly byte[] _lutG = new byte[LUT_SIZE];
        static readonly byte[] _lutB = new byte[LUT_SIZE];
        static readonly double[] _lutU = new double[LUT_SIZE];

        static AioDisplay()
        {
            double[,] stops = {
                { 0.00,   0, 229, 255 },
                { 0.35,  30, 125, 255 },
                { 0.68, 150,  40, 255 },
                { 1.00, 255,  25, 235 }
            };
            for (int k = 0; k < LUT_SIZE; k++)
            {
                double phase = (double)k / LUT_SIZE;
                double u = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * phase);
                _lutU[k] = u;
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
                _lutR[k] = (byte)Math.Round(rf);
                _lutG[k] = (byte)Math.Round(gf);
                _lutB[k] = (byte)Math.Round(bf);
            }
        }

        static Color SampleColorLut(double phase, out double uOut)
        {
            int idx = ((int)(phase * LUT_SIZE)) & (LUT_SIZE - 1);
            uOut = _lutU[idx];
            return Color.FromArgb(_lutR[idx], _lutG[idx], _lutB[idx]);
        }

        // ==========================================================
        // Telemetry State (polled at 1 Hz, <0.02% CPU)
        // ==========================================================
        class Telemetry
        {
            public int CpuTemp = -1;
            public int CpuLoad = 0;
            public double CpuGhz = 4.70;
            public int GpuTemp = 0;
            public int GpuLoad = 0;
            public int GpuWatts = 0;
            public int GpuFanRpm = 0;
            public int GpuFanPct = 0;
            public int RadFanRpm = -1;
            public int CaseFanRpm = -1;
            public int PumpRpm = -1;
            public bool PumpSeenActive = false;
            public int PumpLowStreak = 0;
            public bool PumpFault = false;
            public float[] CpuHist = new float[HIST_LEN];
            public float[] GpuHist = new float[HIST_LEN];
            public int HistCount = 0;
        }

        class SensorReader : IDisposable
        {
            bool _nvmlOk;
            IntPtr _nvmlDev;
            IntPtr _pawnAmd = IntPtr.Zero;
            IntPtr _pawnLpc = IntPtr.Zero;
            Mutex _pciMutex;
            Mutex _isaMutex;
            PerformanceCounter _pcCpuUtil;
            PerformanceCounter _pcCpuFreq;
            PerformanceCounter _pcCpuPerf;
            Action<string> _log;

            public SensorReader(Action<string> log)
            {
                _log = log;
                try
                {
                    if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _nvmlDev) == 0)
                    {
                        _nvmlOk = true;
                        _log("[AIO Sensors] NVML GPU ready.");
                    }
                }
                catch { }

                try
                {
                    _pcCpuUtil = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total");
                    _pcCpuFreq = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total");
                    _pcCpuPerf = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total");
                    _pcCpuUtil.NextValue();
                    _pcCpuFreq.NextValue();
                    _pcCpuPerf.NextValue();
                }
                catch { }

                try { _pciMutex = new Mutex(false, @"Global\Access_PCI"); } catch { }
                try { _isaMutex = new Mutex(false, @"Global\Access_ISABUS.HTP.Method"); } catch { }

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                try
                {
                    string amdBin = Path.Combine(baseDir, "AMDFamily17.bin");
                    if (File.Exists(amdBin))
                    {
                        IntPtr h;
                        if (pawnio_open(out h) == 0)
                        {
                            byte[] blob = File.ReadAllBytes(amdBin);
                            if (pawnio_load(h, blob, (UIntPtr)blob.Length) == 0)
                            {
                                _pawnAmd = h;
                                _log("[AIO Sensors] PawnIO AMDFamily17 ready (9800X3D temp).");
                            }
                            else pawnio_close(h);
                        }
                    }
                }
                catch (Exception ex) { _log("[AIO Sensors] PawnIO AMD skipped: " + ex.Message); }

                try
                {
                    string lpcBin = Path.Combine(baseDir, "LpcIO.bin");
                    if (File.Exists(lpcBin))
                    {
                        IntPtr h;
                        if (pawnio_open(out h) == 0)
                        {
                            byte[] blob = File.ReadAllBytes(lpcBin);
                            if (pawnio_load(h, blob, (UIntPtr)blob.Length) == 0)
                            {
                                _pawnLpc = h;
                                _log("[AIO Sensors] PawnIO LpcIO ready (Super-IO fans).");
                                InitNctHwm();
                            }
                            else pawnio_close(h);
                        }
                    }
                }
                catch (Exception ex) { _log("[AIO Sensors] PawnIO LpcIO skipped: " + ex.Message); }
            }

            int ReadAmdCpuTemp()
            {
                if (_pawnAmd == IntPtr.Zero) return -1;
                bool locked = false;
                try
                {
                    if (_pciMutex != null) locked = _pciMutex.WaitOne(50);
                    ulong[] inp = { 0x00059800UL };
                    ulong[] outp = new ulong[1];
                    UIntPtr ret;
                    if (pawnio_execute(_pawnAmd, "ioctl_read_smn", inp, (UIntPtr)1, outp, (UIntPtr)1, out ret) == 0)
                    {
                        uint raw = (uint)(outp[0] & 0xFFFFFFFFUL);
                        double t = ((raw >> 21) & 0x7FFu) * 0.125;
                        if ((raw & 0x80000u) != 0) t -= 49.0;
                        if (t > 10 && t < 120) return (int)Math.Round(t);
                    }
                }
                catch (AbandonedMutexException) { locked = true; }
                catch { }
                finally { if (locked && _pciMutex != null) try { _pciMutex.ReleaseMutex(); } catch { } }
                return -1;
            }

            ushort _hwmAddrPort = 0x295;
            ushort _hwmDataPort = 0x296;
            bool _fansLoggedOnce = false;

            byte LpcInb(ushort port)
            {
                ulong[] inp = { port };
                ulong[] outp = new ulong[1];
                UIntPtr ret;
                if (pawnio_execute(_pawnLpc, "ioctl_pio_inb", inp, (UIntPtr)1, outp, (UIntPtr)1, out ret) == 0)
                    return (byte)(outp[0] & 0xFF);
                return 0;
            }

            void LpcOutb(ushort port, byte val)
            {
                ulong[] inp = { port, val };
                ulong[] outp = new ulong[1];
                UIntPtr ret;
                pawnio_execute(_pawnLpc, "ioctl_pio_outb", inp, (UIntPtr)2, outp, (UIntPtr)0, out ret);
            }

            void InitNctHwm()
            {
                if (_pawnLpc == IntPtr.Zero) return;
                bool locked = false;
                try
                {
                    if (_isaMutex != null) locked = _isaMutex.WaitOne(100);
                    ulong[] outp = new ulong[8];
                    UIntPtr ret;
                    for (ulong slot = 0; slot <= 1; slot++)
                    {
                        ushort regPort = (slot == 0) ? (ushort)0x2E : (ushort)0x4E;
                        int rcSel = pawnio_execute(_pawnLpc, "ioctl_select_slot", new ulong[] { slot }, (UIntPtr)1, outp, (UIntPtr)0, out ret);
                        if (rcSel != 0) continue;

                        // Unlock Winbond / Nuvoton Super-IO Extended Function Mode (0x87, 0x87)
                        LpcOutb(regPort, 0x87);
                        LpcOutb(regPort, 0x87);

                        int rcBars = pawnio_execute(_pawnLpc, "ioctl_find_bars", new ulong[0], (UIntPtr)0, outp, (UIntPtr)0, out ret);
                        if (rcBars != 0)
                            rcBars = pawnio_execute(_pawnLpc, "ioctl_find_bars", new ulong[0], (UIntPtr)0, outp, (UIntPtr)8, out ret);

                        // Read Chip ID (reg 0x20) and HWM BAR (LDN 0x0B, reg 0x60)
                        ulong[] idOut = new ulong[1];
                        int rcId = pawnio_execute(_pawnLpc, "ioctl_superio_inw", new ulong[] { 0x20 }, (UIntPtr)1, idOut, (UIntPtr)1, out ret);
                        ulong chipId = (rcId == 0) ? (idOut[0] & 0xFFFFUL) : 0;

                        // Select LDN 0x0B (Hardware Monitor) and read base address at 0x60
                        pawnio_execute(_pawnLpc, "ioctl_superio_outb", new ulong[] { 0x07, 0x0B }, (UIntPtr)2, outp, (UIntPtr)0, out ret);
                        ulong[] barOut = new ulong[1];
                        int rcBar = pawnio_execute(_pawnLpc, "ioctl_superio_inw", new ulong[] { 0x60 }, (UIntPtr)1, barOut, (UIntPtr)1, out ret);
                        ushort hwmBase = (rcBar == 0) ? (ushort)(barOut[0] & 0xFFFFUL) : (ushort)0;

                        // Exit Extended Function Mode (0xAA)
                        LpcOutb(regPort, 0xAA);

                        _log(string.Format("[AIO LPC] slot={0} sel={1} bars={2} chipId=0x{3:X4} hwmBase=0x{4:X4}",
                            slot, rcSel, rcBars, chipId, hwmBase));

                        if (chipId != 0 && chipId != 0xFFFF && hwmBase >= 0x0100 && hwmBase < 0xFF00)
                        {
                            _hwmAddrPort = (ushort)(hwmBase + 5);
                            _hwmDataPort = (ushort)(hwmBase + 6);
                            _log(string.Format("[AIO LPC] Using Super-IO HWM ports 0x{0:X4}/0x{1:X4} (chip 0x{2:X4})",
                                _hwmAddrPort, _hwmDataPort, chipId));
                            break;
                        }
                    }
                }
                catch (AbandonedMutexException) { locked = true; }
                catch (Exception ex) { _log("[AIO LPC] Init err: " + ex.Message); }
                finally { if (locked && _isaMutex != null) try { _isaMutex.ReleaseMutex(); } catch { } }
            }

            byte NctReadReg(byte bank, byte reg)
            {
                LpcOutb(_hwmAddrPort, 0x4E);
                LpcOutb(_hwmDataPort, bank);
                LpcOutb(_hwmAddrPort, reg);
                return LpcInb(_hwmDataPort);
            }

            void ReadNctFans(Telemetry t)
            {
                if (_pawnLpc == IntPtr.Zero) return;
                bool locked = false;
                try
                {
                    if (_isaMutex != null) locked = _isaMutex.WaitOne(50);
                    byte[] fanRegs = { 0xC0, 0xC2, 0xC4, 0xC6, 0xC8, 0xCA, 0xCE };
                    int[] rpms = new int[7];
                    for (int f = 0; f < 7; f++)
                    {
                        byte hi = NctReadReg(4, fanRegs[f]);
                        byte lo = NctReadReg(4, (byte)(fanRegs[f] + 1));
                        int r = (hi << 8) | lo;
                        rpms[f] = (r > 150 && r < 6500) ? r : 0;
                    }

                    if (!_fansLoggedOnce)
                    {
                        _fansLoggedOnce = true;
                        _log(string.Format("[AIO Fans] NCT6701D ch0..6 RPM = [{0}, {1}, {2}, {3}, {4}, {5}, {6}]",
                            rpms[0], rpms[1], rpms[2], rpms[3], rpms[4], rpms[5], rpms[6]));
                    }

                    // Identify AIO pump channel (typically >= 2000 RPM, or ch5 AIO_PUMP if spinning fast)
                    int pumpIdx = -1;
                    int pumpRpm = -1;
                    for (int f = 0; f < 7; f++)
                    {
                        if (rpms[f] >= 2000 && rpms[f] > pumpRpm)
                        {
                            pumpRpm = rpms[f];
                            pumpIdx = f;
                        }
                    }
                    if (pumpIdx < 0 && rpms[5] >= 1500) { pumpIdx = 5; pumpRpm = rpms[5]; }

                    // Silent background pump watchdog (alert ONLY if a previously active pump stalls)
                    if (pumpRpm >= 1200)
                    {
                        t.PumpRpm = pumpRpm;
                        t.PumpSeenActive = true;
                        t.PumpLowStreak = 0;
                        t.PumpFault = false;
                    }
                    else if (t.PumpSeenActive)
                    {
                        t.PumpLowStreak++;
                        if (t.PumpLowStreak >= 5) t.PumpFault = true;
                    }

                    // Radiator fan: ASUS CPU_FAN is channel 1; fallback to highest active non-pump fan
                    int radIdx = -1;
                    if (pumpIdx != 1 && rpms[1] > 0) radIdx = 1;
                    else
                    {
                        int best = 0;
                        for (int f = 0; f < 7; f++)
                        {
                            if (f != pumpIdx && rpms[f] > best) { best = rpms[f]; radIdx = f; }
                        }
                    }
                    if (radIdx >= 0) t.RadFanRpm = rpms[radIdx];

                    // Case fans: average of remaining active non-pump, non-rad chassis headers
                    int caseSum = 0, caseCnt = 0;
                    for (int f = 0; f < 7; f++)
                    {
                        if (f != pumpIdx && f != radIdx && rpms[f] > 0)
                        {
                            caseSum += rpms[f];
                            caseCnt++;
                        }
                    }
                    if (caseCnt > 0) t.CaseFanRpm = (int)Math.Round((double)caseSum / caseCnt);
                }
                catch (AbandonedMutexException) { locked = true; }
                catch { }
                finally { if (locked && _isaMutex != null) try { _isaMutex.ReleaseMutex(); } catch { } }
            }

            public void Poll(Telemetry t)
            {
                if (_nvmlOk)
                {
                    try
                    {
                        uint temp = 0, mw = 0, fanPct = 0;
                        NvmlUtil util = new NvmlUtil();
                        nvmlDeviceGetTemperature(_nvmlDev, 0, out temp);
                        nvmlDeviceGetPowerUsage(_nvmlDev, out mw);
                        nvmlDeviceGetUtilizationRates(_nvmlDev, out util);
                        nvmlDeviceGetFanSpeed(_nvmlDev, out fanPct);
                        t.GpuTemp = (int)temp;
                        t.GpuLoad = (int)Math.Min(100, util.gpu);
                        t.GpuWatts = (int)Math.Round(mw / 1000.0);
                        t.GpuFanPct = (int)Math.Min(100, fanPct);

                        var fanInfo = new NvmlFanSpeedInfo { version = (1u << 24) | 12u, fan = 0, speed = 0 };
                        if (nvmlDeviceGetFanSpeedRPM(_nvmlDev, ref fanInfo) == 0)
                            t.GpuFanRpm = (int)fanInfo.speed;
                        else
                            t.GpuFanRpm = fanPct == 0 ? 0 : (int)Math.Round(fanPct * 28.0);
                    }
                    catch { }
                }

                try
                {
                    if (_pcCpuUtil != null)
                        t.CpuLoad = Math.Max(0, Math.Min(100, (int)Math.Round(_pcCpuUtil.NextValue())));
                    if (_pcCpuFreq != null && _pcCpuPerf != null)
                    {
                        float baseMhz = _pcCpuFreq.NextValue();
                        float perfPct = _pcCpuPerf.NextValue();
                        double ghz = (baseMhz * (perfPct / 100.0)) / 1000.0;
                        if (ghz > 0.4 && ghz < 7.0) t.CpuGhz = ghz;
                    }
                }
                catch { }

                int ct = ReadAmdCpuTemp();
                if (ct > 0) t.CpuTemp = ct;
                ReadNctFans(t);

                float cVal = t.CpuTemp > 0 ? t.CpuTemp : 45f;
                float gVal = t.GpuTemp > 0 ? t.GpuTemp : 40f;
                if (t.HistCount == 0)
                {
                    for (int i = 0; i < HIST_LEN; i++) { t.CpuHist[i] = cVal; t.GpuHist[i] = gVal; }
                    t.HistCount = HIST_LEN;
                }
                else
                {
                    Array.Copy(t.CpuHist, 1, t.CpuHist, 0, HIST_LEN - 1);
                    Array.Copy(t.GpuHist, 1, t.GpuHist, 0, HIST_LEN - 1);
                    t.CpuHist[HIST_LEN - 1] = cVal;
                    t.GpuHist[HIST_LEN - 1] = gVal;
                }
            }

            public void Dispose()
            {
                if (_nvmlOk) try { nvmlShutdown(); } catch { }
                if (_pawnAmd != IntPtr.Zero) try { pawnio_close(_pawnAmd); } catch { }
                if (_pawnLpc != IntPtr.Zero) try { pawnio_close(_pawnLpc); } catch { }
                if (_pcCpuUtil != null) _pcCpuUtil.Dispose();
                if (_pcCpuFreq != null) _pcCpuFreq.Dispose();
                if (_pcCpuPerf != null) _pcCpuPerf.Dispose();
                if (_pciMutex != null) _pciMutex.Dispose();
                if (_isaMutex != null) _isaMutex.Dispose();
            }
        }

        // ==========================================================
        // Improved 3D Gradient Perlin Noise (Ken Perlin 2002, zero allocations!)
        // ==========================================================
        static readonly byte[] _perm = BuildPerlinPerm();

        static byte[] BuildPerlinPerm()
        {
            byte[] p = {
                151,160,137,91,90,15,131,13,201,95,96,53,194,233,7,225,140,36,103,30,69,142,8,99,37,240,21,10,23,
                190,6,148,247,120,234,75,0,26,197,62,94,252,219,203,117,35,11,32,57,177,33,88,237,149,56,87,174,20,
                125,136,171,168,68,175,74,165,71,134,139,48,27,166,77,146,158,231,83,111,229,122,60,211,133,230,220,
                105,92,41,55,46,245,40,244,102,143,54,65,25,63,161,1,216,80,73,209,76,132,187,208,89,18,169,200,196,
                135,130,116,188,159,86,164,100,109,198,173,186,3,64,52,217,226,250,124,123,5,202,38,147,118,126,255,
                82,85,212,207,206,59,227,47,16,58,17,182,189,28,42,223,183,170,213,119,248,152,2,44,154,163,70,221,
                153,101,155,167,43,172,9,129,22,39,253,19,98,108,110,79,113,224,232,178,185,112,104,218,246,97,228,
                251,34,242,193,238,210,144,12,191,179,162,241,81,51,145,235,249,14,239,107,49,192,214,31,181,199,106,
                157,184,84,204,176,115,121,50,45,127,4,150,254,138,236,205,93,222,114,67,29,24,72,243,141,128,195,78,
                66,215,61,156,180
            };
            byte[] res = new byte[512];
            for (int i = 0; i < 256; i++) res[i] = res[i + 256] = p[i];
            return res;
        }

        static double PerlinGrad(int hash, double x, double y, double z)
        {
            int h = hash & 15;
            double u = h < 8 ? x : y;
            double v = h < 4 ? y : (h == 12 || h == 14 ? x : z);
            return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
        }

        static double Perlin3(double x, double y, double z)
        {
            int fx = (int)Math.Floor(x);
            int fy = (int)Math.Floor(y);
            int fz = (int)Math.Floor(z);
            int X = fx & 255, Y = fy & 255, Z = fz & 255;
            x -= fx; y -= fy; z -= fz;
            double u = x * x * x * (x * (x * 6.0 - 15.0) + 10.0);
            double v = y * y * y * (y * (y * 6.0 - 15.0) + 10.0);
            double w = z * z * z * (z * (z * 6.0 - 15.0) + 10.0);
            int A = _perm[X] + Y, AA = _perm[A] + Z, AB = _perm[A + 1] + Z;
            int B = _perm[X + 1] + Y, BA = _perm[B] + Z, BB = _perm[B + 1] + Z;

            double x1 = PerlinGrad(_perm[AA], x, y, z);
            double x2 = PerlinGrad(_perm[BA], x - 1, y, z);
            double y1 = x1 + u * (x2 - x1);

            x1 = PerlinGrad(_perm[AB], x, y - 1, z);
            x2 = PerlinGrad(_perm[BB], x - 1, y - 1, z);
            double y2 = x1 + u * (x2 - x1);
            double z1 = y1 + v * (y2 - y1);

            x1 = PerlinGrad(_perm[AA + 1], x, y, z - 1);
            x2 = PerlinGrad(_perm[BA + 1], x - 1, y, z - 1);
            y1 = x1 + u * (x2 - x1);

            x1 = PerlinGrad(_perm[AB + 1], x, y - 1, z - 1);
            x2 = PerlinGrad(_perm[BB + 1], x - 1, y - 1, z - 1);
            y2 = x1 + u * (x2 - x1);
            double z2 = y1 + v * (y2 - y1);

            return z1 + w * (z2 - z1);
        }

        static double Smoothstep(double edge0, double edge1, double x)
        {
            double t = (x - edge0) / (edge1 - edge0);
            if (t <= 0.0) return 0.0;
            if (t >= 1.0) return 1.0;
            return t * t * (3.0 - 2.0 * t);
        }

        // ==========================================================
        // HID Device Helpers (VID_0B05 PID_1DE8 MI_00, OutLen=1025)
        // ==========================================================
        static string FindAioHidPath()
        {
            Guid g; HidD_GetHidGuid(out g);
            IntPtr info = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
            if (info == new IntPtr(-1)) return null;
            var did = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA)) };
            string found = null;
            for (uint i = 0; SetupDiEnumDeviceInterfaces(info, IntPtr.Zero, ref g, i, ref did); i++)
            {
                uint req; SetupDiGetDeviceInterfaceDetail(info, ref did, IntPtr.Zero, 0, out req, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal((int)req);
                Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                if (SetupDiGetDeviceInterfaceDetail(info, ref did, buf, req, out req, IntPtr.Zero))
                {
                    string path = Marshal.PtrToStringAuto(IntPtr.Add(buf, 4));
                    if (path.IndexOf("vid_0b05", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        path.IndexOf("pid_1de8", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        IntPtr h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                        if (h != new IntPtr(-1))
                        {
                            IntPtr ppd;
                            if (HidD_GetPreparsedData(h, out ppd))
                            {
                                HIDP_CAPS caps;
                                HidP_GetCaps(ppd, out caps);
                                HidD_FreePreparsedData(ppd);
                                if (caps.OutputReportByteLength == 1025) found = path;
                            }
                            CloseHandle(h);
                        }
                    }
                }
                Marshal.FreeHGlobal(buf);
                if (found != null) break;
            }
            SetupDiDestroyDeviceInfoList(info);
            return found;
        }

        static bool WriteReport(IntPtr h, byte[] report, ManualResetEvent ev)
        {
            ev.Reset();
            var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
            uint wr;
            if (!WriteFile(h, report, 1025, out wr, ref ov))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 997)
                {
                    if (!ev.WaitOne(1000)) { CancelIoEx(h, IntPtr.Zero); return false; }
                    return GetOverlappedResult(h, ref ov, out wr, false);
                }
                return false;
            }
            return true;
        }

        static bool ReadReply(IntPtr h, ManualResetEvent ev, int timeoutMs)
        {
            byte[] rx = new byte[1025];
            ev.Reset();
            var ov = new NativeOverlapped { EventHandle = ev.SafeWaitHandle.DangerousGetHandle() };
            uint rd = 0;
            bool ok = ReadFile(h, rx, 1025, out rd, ref ov);
            if (!ok && Marshal.GetLastWin32Error() == 997)
            {
                if (ev.WaitOne(timeoutMs)) { GetOverlappedResult(h, ref ov, out rd, false); ok = true; }
                else { CancelIoEx(h, IntPtr.Zero); return false; }
            }
            return ok && rd > 0;
        }

        static bool SendHttpCmd(IntPtr h, ManualResetEvent wEv, ManualResetEvent rEv, string cmd, int seq, string body)
        {
            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var sb = new StringBuilder();
            sb.Append("POST ").Append(cmd).Append(" 1\r\n");
            sb.Append("SeqNumber=").Append(seq).Append("\r\n");
            sb.Append("Date=").Append(ms).Append("\r\n");
            if (!string.IsNullOrEmpty(body))
            {
                sb.Append("ContentType=json\r\n");
                sb.Append("ContentLength=").Append(Encoding.ASCII.GetByteCount(body)).Append("\r\n");
            }
            sb.Append("\r\n");
            if (!string.IsNullOrEmpty(body)) sb.Append(body);

            byte[] pay = Encoding.ASCII.GetBytes(sb.ToString());
            int totalLen = pay.Length + 5;
            byte[] report = new byte[1025];
            report[0] = 0x00;
            report[1] = 0x5A;
            report[2] = (byte)(totalLen >> 8);
            report[3] = (byte)(totalLen & 0xFF);
            Buffer.BlockCopy(pay, 0, report, 4, pay.Length);
            int sum = report[2] + report[3];
            for (int i = 0; i < pay.Length; i++) sum += pay[i];
            report[4 + pay.Length] = (byte)(sum & 0xFF);
            report[5 + pay.Length] = 0x5A;

            if (!WriteReport(h, report, wEv)) return false;
            return ReadReply(h, rEv, 1000);
        }

        static bool SendJpegFrame(IntPtr h, byte[] report, ManualResetEvent wEv, byte[] jpg, int jpgLen, byte frameId)
        {
            int totalBlocks = (jpgLen + 999) / 1000;
            for (int idx = 0; idx < totalBlocks; idx++)
            {
                Array.Clear(report, 0, 1025);
                int off = idx * 1000;
                int chunkLen = Math.Min(1000, jpgLen - off);
                int tlvLen = 21 + chunkLen;
                report[0] = 0x00;
                report[1] = 0x5C;
                report[2] = (byte)(tlvLen >> 8);
                report[3] = (byte)(tlvLen & 0xFF);
                report[4] = frameId;
                report[5] = (byte)(totalBlocks >> 8);
                report[6] = (byte)(totalBlocks & 0xFF);
                report[7] = (byte)(idx >> 8);
                report[8] = (byte)(idx & 0xFF);
                report[9] = 0x01;
                Buffer.BlockCopy(jpg, off, report, 25, chunkLen);
                if (!WriteReport(h, report, wEv)) return false;
            }
            return true;
        }

        // ==========================================================
        // Cached Swiss Grid Overlay + Pure 90° Razor Square Typography (Unified 12° ROG Slant)
        // ==========================================================
        const float SLANT_DEG = 12f;
        static readonly float SLANT_TAN = (float)Math.Tan(SLANT_DEG * Math.PI / 180.0);

        static void DrawSlantedSegBar(Graphics g, float x, float y, float w, float h, double pct, SolidBrush activeBrush, SolidBrush dimBrush, int segs)
        {
            float gap = 3f;
            float dx = SLANT_TAN * h;
            float sw = (w - dx - gap * (segs - 1)) / segs;
            int filled = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, pct)) * segs);
            var prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            PointF[] quad = new PointF[4];
            for (int i = 0; i < segs; i++)
            {
                float sx = x + i * (sw + gap);
                quad[0] = new PointF(sx + dx, y);
                quad[1] = new PointF(sx + sw + dx, y);
                quad[2] = new PointF(sx + sw, y + h);
                quad[3] = new PointF(sx, y + h);
                g.FillPolygon(i < filled ? activeBrush : dimBrush, quad);
            }
            g.SmoothingMode = prev;
        }

        static void DrawSlantedTag(Graphics g, float x, float y, float w, float h, Brush fillBr)
        {
            float dx = SLANT_TAN * h;
            var prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            PointF[] pts = {
                new PointF(x, y),
                new PointF(x + w + dx, y),
                new PointF(x + w, y + h),
                new PointF(x, y + h)
            };
            g.FillPolygon(fillBr, pts);
            g.SmoothingMode = prev;
        }

        // Draws "LEFT // RIGHT" with geometric // parallelograms locked to exact 12° master slant!
        static void DrawLabelWithUnifiedSlash(Graphics g, string leftTxt, string rightTxt, Font font, Brush textBr, Brush slashBr, float x, float yCenter, StringFormat sfTight)
        {
            float fontPx = font.Size;
            SizeF s1 = g.MeasureString(leftTxt, font, PointF.Empty, sfTight);
            float ty = yCenter - s1.Height * 0.5f;
            g.DrawString(leftTxt, font, textBr, x, ty, sfTight);

            float sh = fontPx * 0.78f;
            float sw = Math.Max(1.8f, fontPx * 0.13f);
            float dx = SLANT_TAN * sh;
            float gapBefore = fontPx * 0.44f;
            float slashGap = sw * 2.4f;
            float sy = yCenter - sh * 0.52f;
            float sx0 = x + s1.Width + gapBefore;

            var prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            PointF[] quad = new PointF[4];
            for (int i = 0; i < 2; i++)
            {
                float bx = sx0 + i * slashGap;
                quad[0] = new PointF(bx + dx, sy);
                quad[1] = new PointF(bx + dx + sw, sy);
                quad[2] = new PointF(bx + sw, sy + sh);
                quad[3] = new PointF(bx, sy + sh);
                g.FillPolygon(slashBr, quad);
            }
            g.SmoothingMode = prev;

            float rightX = sx0 + slashGap + sw + dx + fontPx * 0.52f;
            g.DrawString(rightTxt, font, textBr, rightX, ty, sfTight);
        }

        // Pure 90° Razor Square Vector Numeral Engine (0-9, -, °, C) with exact 12° ROG slant
        static float DrawRazorDigits(Graphics g, string text, float x, float y, float height, Color color)
        {
            float scale = height / 100f;
            float slantShift = SLANT_TAN * height * 0.72f;
            const float charW = 66f;
            const float gap = 13f;
            const float sw = 14.5f;
            const float h = sw * 0.5f;
            const float H = 100f;
            const float M = 50f;

            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var mat = new Matrix())
            {
                mat.Translate(x + slantShift, y);
                mat.Shear(-SLANT_TAN, 0f);
                mat.Scale(scale, scale);
                g.MultiplyTransform(mat);
            }

            float cx = 0f;
            using (var pen = new Pen(color, sw))
            using (var penDeg = new Pen(color, sw * 0.72f))
            using (var br = new SolidBrush(color))
            {
                pen.StartCap = LineCap.Flat;
                pen.EndCap = LineCap.Flat;
                pen.LineJoin = LineJoin.Miter;
                pen.MiterLimit = 6f;
                penDeg.LineJoin = LineJoin.Miter;
                penDeg.MiterLimit = 6f;

                foreach (char ch in text)
                {
                    float l = cx + h, r = cx + charW - h, t = h, b = H - h, m = M;
                    float adv = charW;

                    switch (ch)
                    {
                        case '0':
                            g.DrawPolygon(pen, new[] { new PointF(l, t), new PointF(r, t), new PointF(r, b), new PointF(l, b) });
                            break;
                        case '1':
                            {
                                float rx = r - 6f;
                                g.DrawLine(pen, l + 8f, t + 18f, rx, t + 2f);
                                g.FillRectangle(br, rx - sw * 0.5f, t, sw, H - t);
                                g.FillRectangle(br, l + 6f, H - sw, charW - 12f, sw);
                                break;
                            }
                        case '2':
                            g.DrawLines(pen, new[] { new PointF(l, t), new PointF(r, t), new PointF(r, m), new PointF(l, m), new PointF(l, b), new PointF(r, b) });
                            break;
                        case '3':
                            g.DrawLines(pen, new[] { new PointF(l, t), new PointF(r, t), new PointF(r, b), new PointF(l, b) });
                            g.DrawLine(pen, l + 12f, m, r, m);
                            break;
                        case '4':
                            g.DrawLines(pen, new[] { new PointF(l, t), new PointF(l, m + 4f), new PointF(r, m + 4f) });
                            g.FillRectangle(br, r - sw * 0.5f, 0f, sw, H);
                            break;
                        case '5':
                            g.DrawLines(pen, new[] { new PointF(r, t), new PointF(l, t), new PointF(l, m), new PointF(r, m), new PointF(r, b), new PointF(l, b) });
                            break;
                        case '6':
                            g.DrawLines(pen, new[] { new PointF(r, t), new PointF(l, t), new PointF(l, b), new PointF(r, b), new PointF(r, m), new PointF(l, m) });
                            break;
                        case '7':
                            g.DrawLines(pen, new[] { new PointF(l, t), new PointF(r, t), new PointF(r, t + 12f), new PointF(l + 12f, b) });
                            break;
                        case '8':
                            g.DrawPolygon(pen, new[] { new PointF(l, t), new PointF(r, t), new PointF(r, b), new PointF(l, b) });
                            g.DrawLine(pen, l, m, r, m);
                            break;
                        case '9':
                            g.DrawLines(pen, new[] { new PointF(l, b), new PointF(r, b), new PointF(r, t), new PointF(l, t), new PointF(l, m), new PointF(r, m) });
                            break;
                        case '-':
                            g.DrawLine(pen, l + 4f, m, r - 4f, m);
                            break;
                        case '°':
                            adv = 28f;
                            g.DrawRectangle(penDeg, cx + 4f, t + 2f, 22f, 22f);
                            break;
                        case 'C':
                            {
                                adv = charW * 0.92f;
                                float cr = cx + adv - h;
                                g.DrawLines(pen, new[] { new PointF(cr, t), new PointF(l, t), new PointF(l, b), new PointF(cr, b) });
                                break;
                            }
                    }
                    cx += adv + gap;
                }
            }

            g.Restore(state);
            return (cx - gap) * scale + slantShift * 0.35f;
        }

        static void DrawSparkline(Graphics g, float x, float y, float w, float h, float[] data, float minV, float maxV, Color col, Pen borderPen, PointF[] linePts, PointF[] polyPts)
        {
            g.DrawRectangle(borderPen, x, y, w, h);
            int n = data.Length;
            for (int i = 0; i < n; i++)
            {
                float px = x + ((float)i / (n - 1)) * w;
                float norm = Math.Max(0f, Math.Min(1f, (data[i] - minV) / (maxV - minV)));
                float py = y + h - norm * h;
                linePts[i] = new PointF(px, py);
                polyPts[i] = new PointF(px, py);
            }
            polyPts[n] = new PointF(x + w, y + h);
            polyPts[n + 1] = new PointF(x, y + h);
            using (var fillBr = new SolidBrush(Color.FromArgb(36, col)))
                g.FillPolygon(fillBr, polyPts);
            using (var linePen = new Pen(col, 2f))
                g.DrawLines(linePen, linePts);
        }

        static void DrawCornerTicks(Graphics g, float x, float y, float w, float h, float len, Pen p)
        {
            g.DrawLine(p, x, y + len, x, y); g.DrawLine(p, x, y, x + len, y);
            g.DrawLine(p, x + w - len, y, x + w, y); g.DrawLine(p, x + w, y, x + w, y + len);
            g.DrawLine(p, x, y + h - len, x, y + h); g.DrawLine(p, x, y + h, x + len, y + h);
            g.DrawLine(p, x + w - len, y + h, x + w, y + h); g.DrawLine(p, x + w, y + h, x + w, y + h - len);
        }

        // Ultra-fast unsafe 3D Perlin Blob Halftone + Premultiplied Overlay Composite (< 1.0 ms for 720x720!)
        static unsafe void RenderFastFrame(Bitmap outBmp, byte[] baseTemplate, byte[] overlayPArgb, double tSec, double phase)
        {
            var rect = new Rectangle(0, 0, W, H);
            BitmapData bd = outBmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                int stride = bd.Stride;
                byte* dstBase = (byte*)bd.Scan0;

                // 1. Blit pre-filled #030407 + 2x2 anchor dots template (~0.08 ms)
                Marshal.Copy(baseTemplate, 0, bd.Scan0, baseTemplate.Length);

                // 2. Draw 36x36 Slow Caldera 3D Perlin Blobs directly into pixel buffer (~0.25 ms, ZERO allocations!)
                const int cell = 20;
                const int bgR = 3, bgG = 4, bgB = 7;
                const double scale = 0.085;
                const double speed = 0.08;
                const double warpAmp = 0.28 * 1.4;
                const double thresh = 0.42;
                const double colorSpread = 0.18;

                double z = tSec * speed;
                double zWarp = z * 0.65;
                double zOct2 = z * 1.35;
                double driftX = z * 0.35;
                double driftY = -z * 0.22;

                for (int row = 0; row < 36; row++)
                {
                    double ny0 = row * scale + driftY;
                    int yCell = row * cell;
                    for (int colIdx = 0; colIdx < 36; colIdx++)
                    {
                        double nx = colIdx * scale + driftX;
                        double ny = ny0;

                        // Gentle domain warp for organic fluid blob silhouettes
                        double wx = Perlin3(nx * 0.85 + 5.2, ny * 0.85 + 1.3, zWarp);
                        double wy = Perlin3(nx * 0.85 - 3.7, ny * 0.85 + 8.1, zWarp + 4.0);
                        nx += wx * warpAmp;
                        ny += wy * warpAmp;

                        // Smooth 2-octave 3D Perlin field -> [0, 1]
                        double n1 = Perlin3(nx, ny, z);
                        double n2 = Perlin3(nx * 2.05 + 13.1, ny * 2.05 - 6.4, zOct2);
                        double raw = (n1 * 0.78 + n2 * 0.22) * 0.5 + 0.5;

                        double band = Smoothstep(thresh, 0.88, raw);
                        if (band < 0.04) continue;

                        int sz = (int)Math.Round(band * (cell - 3));
                        if (sz < 2) sz = 2;

                        // Wave-phase offset: blob cores hit live RGB accent, rims shift 18% along the 30s wave
                        double p = phase + (1.0 - band) * colorSpread + (colIdx / 36.0) * 0.06;
                        int lutIdx = ((int)(p * LUT_SIZE)) & (LUT_SIZE - 1);
                        int a = (int)((0.14 + band * 0.54) * 255.0);
                        int invA = 255 - a;

                        byte rOut = (byte)((_lutR[lutIdx] * a + bgR * invA) >> 8);
                        byte gOut = (byte)((_lutG[lutIdx] * a + bgG * invA) >> 8);
                        byte bOut = (byte)((_lutB[lutIdx] * a + bgB * invA) >> 8);

                        int x0 = colIdx * cell + ((cell - sz) >> 1);
                        int y0 = yCell + ((cell - sz) >> 1);
                        int xEnd = x0 + sz;
                        int yEnd = y0 + sz;

                        for (int py = y0; py < yEnd; py++)
                        {
                            byte* rowPtr = dstBase + py * stride + x0 * 3;
                            for (int px = x0; px < xEnd; px++)
                            {
                                rowPtr[0] = bOut;
                                rowPtr[1] = gOut;
                                rowPtr[2] = rOut;
                                rowPtr += 3;
                            }
                        }
                    }
                }

                // 3. Composite cached 32bppPArgb Swiss Grid overlay (~0.5 ms, early-skip transparent pixels!)
                fixed (byte* ovBase = overlayPArgb)
                {
                    int ovStride = W * 4;
                    for (int y = 0; y < H; y++)
                    {
                        byte* src = ovBase + y * ovStride;
                        byte* dst = dstBase + y * stride;
                        for (int x = 0; x < W; x++)
                        {
                            byte a = src[3];
                            if (a != 0)
                            {
                                if (a == 255)
                                {
                                    dst[0] = src[0];
                                    dst[1] = src[1];
                                    dst[2] = src[2];
                                }
                                else
                                {
                                    int invA = 255 - a;
                                    int b = src[0] + ((dst[0] * invA) >> 8);
                                    int g = src[1] + ((dst[1] * invA) >> 8);
                                    int r = src[2] + ((dst[2] * invA) >> 8);
                                    dst[0] = b > 255 ? (byte)255 : (byte)b;
                                    dst[1] = g > 255 ? (byte)255 : (byte)g;
                                    dst[2] = r > 255 ? (byte)255 : (byte)r;
                                }
                            }
                            src += 4;
                            dst += 3;
                        }
                    }
                }
            }
            finally
            {
                outBmp.UnlockBits(bd);
            }
        }

        // Double-buffered pipelined HID sender so JPEG encode & USB HID overlap cleanly at 30 FPS!
        class HidFrameSlot
        {
            public byte[] Data = new byte[131072];
            public int Length = 0;
            public byte FrameId = 1;
        }

        public static void RunWorker(Stopwatch sw, Func<double> getPhase, Func<bool> isRunning, Func<bool> isShuttingDown, Action<string> log)
        {
            // Build static #030407 + 2x2 anchor dots template ONCE (stride = 720 * 3 = 2160, divisible by 4!)
            byte[] baseTemplate = new byte[W * H * 3];
            for (int i = 0; i < baseTemplate.Length; i += 3)
            {
                baseTemplate[i + 0] = 7; // B
                baseTemplate[i + 1] = 4; // G
                baseTemplate[i + 2] = 3; // R
            }
            for (int r = 0; r < 36; r++)
            {
                for (int c = 0; c < 36; c++)
                {
                    int ax = c * 20 + 9, ay = r * 20 + 9;
                    for (int dy = 0; dy < 2; dy++)
                        for (int dx = 0; dx < 2; dx++)
                        {
                            int off = ((ay + dy) * W + (ax + dx)) * 3;
                            baseTemplate[off + 0] = 20;
                            baseTemplate[off + 1] = 17;
                            baseTemplate[off + 2] = 16;
                        }
                }
            }

            byte[] overlayPArgb = new byte[W * H * 4];

            // Race-free 3-slot handoff for async USB HID transmission (render thread never touches inFlightSlot!)
            var slotLock = new object();
            var slotReady = new AutoResetEvent(false);
            var slots = new[] { new HidFrameSlot(), new HidFrameSlot(), new HidFrameSlot() };
            HidFrameSlot pendingSlot = null;
            HidFrameSlot inFlightSlot = null;
            long hidTotalMs = 0;
            int hidFramesSent = 0;

            Thread hidThread = new Thread(() =>
            {
                IntPtr hHid = new IntPtr(-1);
                byte[] report = new byte[1025];
                var hidSw = new Stopwatch();
                long lastSentMs = -10000;
                int seqNum = 0;
                using (var wEv = new ManualResetEvent(false))
                using (var rEv = new ManualResetEvent(false))
                {
                    while (isRunning())
                    {
                        // Wait until a rendered JPEG frame is actually ready BEFORE unlocking realtimeDisplay
                        // (prevents hitting the AIO's 5s watchdog timeout during SensorReader/PawnIO init!)
                        if (!slotReady.WaitOne(200)) continue;
                        HidFrameSlot toSend = null;
                        lock (slotLock)
                        {
                            toSend = pendingSlot;
                            pendingSlot = null;
                            inFlightSlot = toSend;
                        }
                        if (toSend == null || toSend.Length <= 0)
                        {
                            lock (slotLock) { inFlightSlot = null; }
                            continue;
                        }

                        try
                        {
                            long nowMs = sw.ElapsedMilliseconds;
                            bool needRehandshake = (hHid != new IntPtr(-1)) && (nowMs - lastSentMs > 3000);
                            if (hHid == new IntPtr(-1) || needRehandshake)
                            {
                                if (hHid == new IntPtr(-1))
                                {
                                    string path = FindAioHidPath();
                                    if (path == null) { Thread.Sleep(2500); continue; }
                                    hHid = CreateFile(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000u, IntPtr.Zero);
                                    if (hHid == new IntPtr(-1)) { Thread.Sleep(2500); continue; }
                                }

                                bool c1Ok = SendHttpCmd(hHid, wEv, rEv, "conn", seqNum++, null);
                                SendHttpCmd(hHid, wEv, rEv, "displayInSleep", seqNum++, "{\"enable\":false}");
                                bool c2Ok = SendHttpCmd(hHid, wEv, rEv, "power", seqNum++, "{\"event\":\"resume\"}");
                                bool c3Ok = SendHttpCmd(hHid, wEv, rEv, "realtimeDisplay", seqNum++, "{\"enable\":true}");
                                if (!c3Ok)
                                {
                                    CloseHandle(hHid);
                                    hHid = new IntPtr(-1);
                                    Thread.Sleep(2000);
                                    continue;
                                }
                                log(string.Format("[AIO Display] Direct USB HID unlocked (720x720, {0} FPS pipelined, conn={1}, rt={2}{3}).",
                                    DISPLAY_FPS, c1Ok, c3Ok, needRehandshake ? ", wake-resync" : ""));
                            }

                            hidSw.Restart();
                            bool ok = SendJpegFrame(hHid, report, wEv, toSend.Data, toSend.Length, toSend.FrameId);
                            hidSw.Stop();
                            if (!ok)
                            {
                                CloseHandle(hHid);
                                hHid = new IntPtr(-1);
                                Thread.Sleep(1500);
                                continue;
                            }
                            lastSentMs = sw.ElapsedMilliseconds;
                            Interlocked.Add(ref hidTotalMs, hidSw.ElapsedMilliseconds);
                            Interlocked.Increment(ref hidFramesSent);
                        }
                        finally
                        {
                            lock (slotLock) { inFlightSlot = null; }
                        }
                    }
                    if (hHid != new IntPtr(-1))
                    {
                        if (isShuttingDown != null && isShuttingDown())
                        {
                            try
                            {
                                SendHttpCmd(hHid, wEv, rEv, "realtimeDisplay", seqNum++, "{\"enable\":false}");
                                SendHttpCmd(hHid, wEv, rEv, "power", seqNum++, "{\"event\":\"suspend\"}");
                                log("[AIO Display] Suspended screen for shutdown/sleep.");
                            }
                            catch { }
                        }
                        CloseHandle(hHid);
                    }
                }
            });
            hidThread.IsBackground = true;
            hidThread.Start();

            string uiMono = "Cascadia Mono";
            try { using (var tf = new Font(uiMono, 12f)) { if (!tf.Name.Equals(uiMono, StringComparison.OrdinalIgnoreCase)) uiMono = "Consolas"; } }
            catch { uiMono = "Consolas"; }

            using (var sensors = new SensorReader(log))
            using (var outBmp = new Bitmap(W, H, PixelFormat.Format24bppRgb))
            using (var ovBmp = new Bitmap(W, H, PixelFormat.Format32bppPArgb))
            using (var og = Graphics.FromImage(ovBmp))
            using (var ms = new MemoryStream(131072))
            using (var fTop = new Font(uiMono, 18f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fTag = new Font(uiMono, 15f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fSub = new Font(uiMono, 14f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fFanTitle = new Font(uiMono, 13f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fMicro = new Font(uiMono, 12f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fTiny = new Font(uiMono, 11f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var brDarkTagText = new SolidBrush(Color.FromArgb(4, 6, 10)))
            using (var brWhite = new SolidBrush(Color.White))
            using (var brFault = new SolidBrush(Color.FromArgb(255, 72, 92)))
            using (var brMuted72 = new SolidBrush(Color.FromArgb(184, 255, 255, 255)))
            using (var brMuted62 = new SolidBrush(Color.FromArgb(160, 255, 255, 255)))
            using (var brGrey55 = new SolidBrush(Color.FromArgb(142, 180, 188, 204)))
            using (var brGrey48 = new SolidBrush(Color.FromArgb(124, 180, 188, 204)))
            using (var brGrey44 = new SolidBrush(Color.FromArgb(114, 180, 188, 204)))
            using (var brSegDim = new SolidBrush(Color.FromArgb(30, 255, 255, 255)))
            using (var brScrim80 = new SolidBrush(Color.FromArgb(204, 3, 4, 8)))
            using (var brScrim78 = new SolidBrush(Color.FromArgb(199, 3, 4, 8)))
            using (var brScrim76 = new SolidBrush(Color.FromArgb(194, 3, 4, 8)))
            using (var pBorder18 = new Pen(Color.FromArgb(46, 255, 255, 255), 1f))
            using (var pBorder16 = new Pen(Color.FromArgb(42, 255, 255, 255), 1f))
            using (var pSparkBox = new Pen(Color.FromArgb(24, 255, 255, 255), 1f))
            using (var sfRight = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far })
            using (var sfTight = new StringFormat(StringFormat.GenericTypographic))
            {
                og.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                og.PixelOffsetMode = PixelOffsetMode.None;

                var jpgCodec = Array.Find(ImageCodecInfo.GetImageEncoders(), c => c.MimeType == "image/jpeg");
                var encParams = new EncoderParameters(1);
                encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JPEG_QUALITY);

                var tel = new Telemetry();
                sensors.Poll(tel);
                long lastSensorMs = sw.ElapsedMilliseconds;
                long lastOverlayMs = -10000;

                byte frameId = 1;
                var linePts = new PointF[HIST_LEN];
                var polyPts = new PointF[HIST_LEN + 2];

                // One-time 3-second startup benchmark stats
                bool benchLogged = false;
                long benchStartMs = sw.ElapsedMilliseconds;
                long sumRenderMs = 0, sumJpgMs = 0, sumBytes = 0;
                int benchFrames = 0;
                var profSw = new Stopwatch();

                double frameIntervalMs = 1000.0 / DISPLAY_FPS;
                double nextFrameMs = sw.ElapsedMilliseconds;

                while (isRunning())
                {
                    long t0 = sw.ElapsedMilliseconds;
                    double tSec = t0 / 1000.0;
                    double phase = getPhase();

                    if (t0 - lastSensorMs >= 1000)
                    {
                        lastSensorMs = t0;
                        sensors.Poll(tel);
                    }

                    // Re-render Swiss Grid overlay at 2 Hz (every 500ms) instead of 30 Hz!
                    if (t0 - lastOverlayMs >= 500)
                    {
                        lastOverlayMs = t0;
                        double u1, u2;
                        Color c1 = SampleColorLut(phase, out u1);
                        Color c2 = SampleColorLut(phase + 0.12, out u2);

                        og.SmoothingMode = SmoothingMode.None;
                        og.Clear(Color.Transparent);

                        const int pad = 28;
                        const int IW = W - pad * 2;
                        using (var brC1 = new SolidBrush(c1))
                        using (var brC2 = new SolidBrush(c2))
                        using (var pTickC1 = new Pen(c1, 2f))
                        {
                            // --- 1. Header Bar (y=26, h=44) ---
                            const int hdrY = 26, hdrH = 44;
                            og.FillRectangle(brScrim80, pad, hdrY, IW, hdrH);
                            og.DrawRectangle(pBorder18, pad, hdrY, IW, hdrH);

                            // Unified 12° slanted left accent bar
                            og.SmoothingMode = SmoothingMode.AntiAlias;
                            float hdrDx = SLANT_TAN * hdrH * 0.45f;
                            og.FillPolygon(brC1, new[] {
                                new PointF(pad, hdrY),
                                new PointF(pad + 6f + hdrDx, hdrY),
                                new PointF(pad + 6f, hdrY + hdrH),
                                new PointF(pad, hdrY + hdrH)
                            });
                            og.SmoothingMode = SmoothingMode.None;

                            DrawLabelWithUnifiedSlash(og, "SYS", "TELEMETRY", fTop, brWhite, brC1, pad + 20f, hdrY + hdrH * 0.5f, sfTight);

                            // System uptime duration in small text (HH:MM:SS)
                            ulong upSec = GetTickCount64() / 1000UL;
                            string durStr = string.Format("{0:00}:{1:00}:{2:00}", upSec / 3600UL, (upSec % 3600UL) / 60UL, upSec % 60UL);
                            SizeF durSz = og.MeasureString(durStr, fTop, PointF.Empty, sfTight);
                            og.DrawString(durStr, fTop, brWhite, W - pad - 16f, hdrY + (hdrH - durSz.Height) * 0.5f, sfRight);
                            SizeF durLblSz = og.MeasureString("DUR", fMicro, PointF.Empty, sfTight);
                            og.DrawString("DUR", fMicro, brGrey55, W - pad - 16f - durSz.Width - 10f, hdrY + (hdrH - durLblSz.Height) * 0.5f + 1f, sfRight);

                            // --- 2. Hero Temp Cards (CPU & GPU, y=86, h=264) ---
                            const int cardY = 86, cardH = 264, cardGap = 14;
                            int cardW = (IW - cardGap) / 2;
                            for (int bi = 0; bi < 2; bi++)
                            {
                                int cx = bi == 0 ? pad : pad + cardW + cardGap;
                                Color bCol = bi == 0 ? c1 : c2;
                                SolidBrush bBr = bi == 0 ? brC1 : brC2;
                                string tagL = bi == 0 ? "CPU" : "GPU";
                                string tagR = bi == 0 ? "9800X3D" : "5070 TI";
                                string microTxt = bi == 0 ? "SMN:0x59800" : "NVML:PCI-E";
                                string tempStr = bi == 0 ? (tel.CpuTemp > 0 ? tel.CpuTemp.ToString() : "--") : tel.GpuTemp.ToString();
                                int loadVal = bi == 0 ? tel.CpuLoad : tel.GpuLoad;
                                string subRight = bi == 0 ? tel.CpuGhz.ToString("0.00") + " GHZ" : tel.GpuWatts + " W";
                                float[] hist = bi == 0 ? tel.CpuHist : tel.GpuHist;

                                og.FillRectangle(brScrim78, cx, cardY, cardW, cardH);
                                og.DrawRectangle(pBorder16, cx, cardY, cardW, cardH);
                                og.FillRectangle(bBr, cx, cardY, cardW, 2);

                                // 12° slanted pill tag + unified // slash
                                DrawSlantedTag(og, cx + 14f, cardY + 14f, 166f, 26f, bBr);
                                DrawLabelWithUnifiedSlash(og, tagL, tagR, fTag, brDarkTagText, brDarkTagText, cx + 22f, cardY + 27f, sfTight);

                                // Small grey hardware register micro-label
                                SizeF mSz = og.MeasureString(microTxt, fMicro, PointF.Empty, sfTight);
                                og.DrawString(microTxt, fMicro, brGrey48, cx + cardW - 14f, cardY + 27f - mSz.Height * 0.5f, sfRight);

                                // Pure 90° Razor Square 12° slanted hero temp + matching squared °C
                                float numW = DrawRazorDigits(og, tempStr, cx + 16f, cardY + 60f, 92f, Color.White);
                                DrawRazorDigits(og, "°C", cx + 16f + numW + 10f, cardY + 62f, 34f, bCol);

                                // Secondary small readouts
                                og.DrawString("LOAD " + loadVal.ToString("00") + "%", fSub, brMuted72, cx + 14f, cardY + 174f, sfTight);
                                og.DrawString(subRight, fSub, brMuted72, cx + cardW - 14f, cardY + 174f, sfRight);

                                // 12° slanted 18-segment load bar
                                DrawSlantedSegBar(og, cx + 14f, cardY + 198f, cardW - 28f, 12f, loadVal / 100.0, bBr, brSegDim, 18);

                                // Calm thermal sparkline
                                og.SmoothingMode = SmoothingMode.AntiAlias;
                                DrawSparkline(og, cx + 14f, cardY + 220f, cardW - 28f, 30f, hist, 30f, 90f, bCol, pSparkBox, linePts, polyPts);
                                og.SmoothingMode = SmoothingMode.None;
                            }

                            // --- 3. Middle Row: Fan Cards (2 aligned cards if 1 PWM hub, 3 if separate RAD + CASE) ---
                            const int fanY = 366, fanH = 104;
                            bool hasTwoMoboFans = tel.RadFanRpm >= 0 && tel.CaseFanRpm >= 0;
                            if (hasTwoMoboFans)
                            {
                                const int fanGap = 12;
                                float fanW = (IW - fanGap * 2) / 3f;
                                string[] fRight = { "RAD", "CASE", "GPU" };
                                string[] fMicros = { "PWM1", "PWM2", "NVML" };
                                int[] fRpms = { tel.RadFanRpm, tel.CaseFanRpm, tel.GpuFanRpm };
                                double[] fPcts = {
                                    Math.Min(1.0, tel.RadFanRpm / 2200.0),
                                    Math.Min(1.0, tel.CaseFanRpm / 1800.0),
                                    tel.GpuFanPct / 100.0
                                };
                                SolidBrush[] fBrushes = { brC1, brC1, brC2 };
                                for (int fi = 0; fi < 3; fi++)
                                {
                                    float fx = pad + fi * (fanW + fanGap);
                                    og.FillRectangle(brScrim76, fx, fanY, fanW, fanH);
                                    og.DrawRectangle(pBorder16, fx, fanY, fanW, fanH);

                                    DrawLabelWithUnifiedSlash(og, "FAN", fRight[fi], fFanTitle, brMuted62, brMuted62, fx + 12f, fanY + 18f, sfTight);
                                    SizeF fmSz = og.MeasureString(fMicros[fi], fTiny, PointF.Empty, sfTight);
                                    og.DrawString(fMicros[fi], fTiny, brGrey44, fx + fanW - 12f, fanY + 18f - fmSz.Height * 0.5f, sfRight);

                                    string rpmTxt = fRpms[fi] >= 0 ? fRpms[fi].ToString() : "--";
                                    string unitTxt = (fi == 2 && fRpms[fi] == 0) ? "0DB" : "RPM";
                                    float rw = DrawRazorDigits(og, rpmTxt, fx + 12f, fanY + 36f, 32f, Color.White);
                                    og.DrawString(unitTxt, fMicro, brGrey55, fx + 12f + rw + 6f, fanY + 55f, sfTight);

                                    DrawSlantedSegBar(og, fx + 12f, fanY + 80f, fanW - 24f, 10f, fPcts[fi], fBrushes[fi], brSegDim, 12);
                                }
                            }
                            else
                            {
                                // Aligns directly to the exact 2-column CPU / GPU vertical centerline!
                                string[] fRight = { "SYS", "GPU" };
                                string[] fMicros = { "NCT6701D · PWM", "NVML · 0DB" };
                                int[] fRpms = { tel.RadFanRpm, tel.GpuFanRpm };
                                double[] fPcts = {
                                    tel.RadFanRpm > 0 ? Math.Min(1.0, tel.RadFanRpm / 2000.0) : 0.0,
                                    tel.GpuFanPct / 100.0
                                };
                                SolidBrush[] fBrushes = { brC1, brC2 };
                                for (int fi = 0; fi < 2; fi++)
                                {
                                    float fx = fi == 0 ? pad : pad + cardW + cardGap;
                                    og.FillRectangle(brScrim76, fx, fanY, cardW, fanH);
                                    og.DrawRectangle(pBorder16, fx, fanY, cardW, fanH);

                                    DrawLabelWithUnifiedSlash(og, "FAN", fRight[fi], fFanTitle, brMuted62, brMuted62, fx + 14f, fanY + 18f, sfTight);
                                    string microLabel = (fi == 1 && fRpms[fi] > 0) ? "NVML · ACTIVE" : fMicros[fi];
                                    SizeF fmSz = og.MeasureString(microLabel, fTiny, PointF.Empty, sfTight);
                                    og.DrawString(microLabel, fTiny, brGrey44, fx + cardW - 14f, fanY + 18f - fmSz.Height * 0.5f, sfRight);

                                    string rpmTxt = fRpms[fi] >= 0 ? fRpms[fi].ToString() : "--";
                                    string unitTxt = (fi == 1 && fRpms[fi] == 0) ? "RPM · 0DB" : "RPM";
                                    float rw = DrawRazorDigits(og, rpmTxt, fx + 14f, fanY + 35f, 34f, Color.White);
                                    og.DrawString(unitTxt, fMicro, brGrey55, fx + 14f + rw + 8f, fanY + 56f, sfTight);

                                    DrawSlantedSegBar(og, fx + 14f, fanY + 80f, cardW - 28f, 10f, fPcts[fi], fBrushes[fi], brSegDim, 18);
                                }
                            }

                            // --- 4. Bottom Open Perlin Viewport (y=486, h=198, ZERO motion inside!) ---
                            const int botY = 486, botH = 198;
                            og.DrawRectangle(pBorder16, pad, botY, IW, botH);
                            DrawCornerTicks(og, pad, botY, IW, botH, 16f, pTickC1);

                            if (tel.PumpFault)
                                DrawLabelWithUnifiedSlash(og, "PUMP", "FAULT CHECK", fMicro, brFault, brFault, pad + 16f, botY + 20f, sfTight);
                            else
                                DrawLabelWithUnifiedSlash(og, "THERMAL", "NOMINAL", fMicro, brGrey48, brGrey48, pad + 16f, botY + 20f, sfTight);

                            SizeF trSz = og.MeasureString("3D PERLIN FIELD · 30HZ", fMicro, PointF.Empty, sfTight);
                            og.DrawString("3D PERLIN FIELD · 30HZ", fMicro, brGrey48, W - pad - 16f, botY + 20f - trSz.Height * 0.5f, sfRight);

                            string syncStr = string.Format("{0:000}%  ·  ROG STRIX B850-A", (int)Math.Round(phase * 100.0) % 100);
                            DrawLabelWithUnifiedSlash(og, "SYNC PHASE", syncStr, fMicro, brGrey48, brGrey48, pad + 16f, botY + botH - 18f, sfTight);
                            SizeF brSz = og.MeasureString("NCT6701D · LIVE HID", fMicro, PointF.Empty, sfTight);
                            og.DrawString("NCT6701D · LIVE HID", fMicro, brGrey48, W - pad - 16f, botY + botH - 18f - brSz.Height * 0.5f, sfRight);
                        }

                        BitmapData ovData = ovBmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                        Marshal.Copy(ovData.Scan0, overlayPArgb, 0, overlayPArgb.Length);
                        ovBmp.UnlockBits(ovData);
                    }

                    // 1. Ultra-fast LockBits render + alpha composite (~0.8 ms!)
                    profSw.Restart();
                    RenderFastFrame(outBmp, baseTemplate, overlayPArgb, tSec, phase);
                    long rMs = profSw.ElapsedMilliseconds;

                    // 2. Encode JPEG in-memory
                    profSw.Restart();
                    ms.SetLength(0);
                    outBmp.Save(ms, jpgCodec, encParams);
                    int jpgLen = (int)ms.Length;
                    long jMs = profSw.ElapsedMilliseconds;

                    // 3. Hand off to pipelined USB HID sender thread (pick a slot not in flight and not pending!)
                    HidFrameSlot slot = null;
                    lock (slotLock)
                    {
                        for (int si = 0; si < slots.Length; si++)
                        {
                            if (!ReferenceEquals(slots[si], inFlightSlot) && !ReferenceEquals(slots[si], pendingSlot))
                            {
                                slot = slots[si];
                                break;
                            }
                        }
                    }
                    if (slot != null)
                    {
                        if (slot.Data.Length < jpgLen) slot.Data = new byte[jpgLen + 4096];
                        Buffer.BlockCopy(ms.GetBuffer(), 0, slot.Data, 0, jpgLen);
                        slot.Length = jpgLen;
                        frameId++;
                        if (frameId == 0) frameId = 1;
                        slot.FrameId = frameId;

                        lock (slotLock) { pendingSlot = slot; }
                        slotReady.Set();
                    }

                    if (!benchLogged)
                    {
                        sumRenderMs += rMs;
                        sumJpgMs += jMs;
                        sumBytes += jpgLen;
                        benchFrames++;
                        long bElapsed = sw.ElapsedMilliseconds - benchStartMs;
                        if (bElapsed >= 3000 && benchFrames > 10)
                        {
                            benchLogged = true;
                            int hCnt = Math.Max(1, Volatile.Read(ref hidFramesSent));
                            double avgHid = (double)Volatile.Read(ref hidTotalMs) / hCnt;
                            double actualFps = hCnt / (bElapsed / 1000.0);
                            log(string.Format("[AIO Bench 3s] actual={0:F1} FPS | render={1:F1}ms | jpg={2:F1}ms ({3:F1} KB) | hid={4:F1}ms",
                                actualFps, (double)sumRenderMs / benchFrames, (double)sumJpgMs / benchFrames,
                                (double)sumBytes / benchFrames / 1024.0, avgHid));
                        }
                    }

                    // Pace cleanly to exact 30 FPS
                    nextFrameMs += frameIntervalMs;
                    long now = sw.ElapsedMilliseconds;
                    if (nextFrameMs < now - 100) nextFrameMs = now;
                    int sleep = (int)(nextFrameMs - now);
                    if (sleep > 1) Thread.Sleep(sleep);
                }
            }

            slotReady.Set();
            try { hidThread.Join(1500); } catch { }
            slotReady.Dispose();
        }
    }
}
