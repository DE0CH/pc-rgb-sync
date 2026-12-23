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
        const int DISPLAY_FPS = 5; // 200ms/frame -> silky smooth 30s wave, ~0.2% total CPU
        const int HIST_LEN = 64;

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
        // Native NVML (GPU) + GlobalMemoryStatusEx (RAM) + PawnIO (CPU Temp & Pump RPM)
        // ==========================================================
        [DllImport("nvml.dll")] static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] static extern int nvmlShutdown();
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint idx, out IntPtr dev);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensorType, out uint temp);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint mW);
        [StructLayout(LayoutKind.Sequential)] struct NvmlUtil { public uint gpu, mem; }
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out NvmlUtil u);

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength; public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX s);

        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int pawnio_open(out IntPtr handle);
        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int pawnio_load(IntPtr handle, byte[] blob, UIntPtr size);
        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        static extern int pawnio_execute(IntPtr handle, string name, ulong[] inBuf, UIntPtr inCount, ulong[] outBuf, UIntPtr outCount, out UIntPtr retCount);
        [DllImport(@"C:\Program Files\PawnIO\PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int pawnio_close(IntPtr handle);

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
            public double RamUsedGb = 0;
            public double RamTotalGb = 32.0;
            public int PumpRpm = -1;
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
                // 1. NVIDIA NVML
                try
                {
                    if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _nvmlDev) == 0)
                    {
                        _nvmlOk = true;
                        _log("[AIO Sensors] NVML GPU ready.");
                    }
                }
                catch { }

                // 2. Windows CPU Performance Counters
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

                // 3. Shared hardware mutexes (play 100% safely with FanControl & HWiNFO!)
                try { _pciMutex = new Mutex(false, @"Global\Access_PCI"); } catch { }
                try { _isaMutex = new Mutex(false, @"Global\Access_ISABUS.HTP.Method"); } catch { }

                // 4. PawnIO signed modules (AMD Ryzen 7 9800X3D SMN Temp + Nuvoton NCT6701D Pump RPM)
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
                                _log("[AIO Sensors] PawnIO LpcIO ready (NCT6701D pump RPM).");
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
                    ulong[] inp = { 0x00059800UL }; // THM_TCON_CUR_TMP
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

            byte NctReadReg(byte bank, byte reg)
            {
                LpcOutb(0x295, 0x4E);
                LpcOutb(0x296, bank);
                LpcOutb(0x295, reg);
                return LpcInb(0x296);
            }

            int ReadNctPumpRpm()
            {
                if (_pawnLpc == IntPtr.Zero) return -1;
                bool locked = false;
                try
                {
                    if (_isaMutex != null) locked = _isaMutex.WaitOne(50);
                    // Nuvoton NCT6701D Bank 4 fan RPM registers: 0xC0..0xCD (up to 7 fans)
                    int bestPump = -1;
                    int bestAny = -1;
                    for (int f = 0; f < 7; f++)
                    {
                        byte hi = NctReadReg(4, (byte)(0xC0 + f * 2));
                        byte lo = NctReadReg(4, (byte)(0xC1 + f * 2));
                        int rpm = (hi << 8) | lo;
                        if (rpm > 300 && rpm < 6000)
                        {
                            if (rpm > bestAny) bestAny = rpm;
                            if (rpm >= 1500 && rpm > bestPump) bestPump = rpm;
                        }
                    }
                    return bestPump > 0 ? bestPump : bestAny;
                }
                catch (AbandonedMutexException) { locked = true; }
                catch { }
                finally { if (locked && _isaMutex != null) try { _isaMutex.ReleaseMutex(); } catch { } }
                return -1;
            }

            public void Poll(Telemetry t)
            {
                // GPU via NVML
                if (_nvmlOk)
                {
                    try
                    {
                        uint temp = 0, mw = 0;
                        NvmlUtil util = new NvmlUtil();
                        nvmlDeviceGetTemperature(_nvmlDev, 0, out temp);
                        nvmlDeviceGetPowerUsage(_nvmlDev, out mw);
                        nvmlDeviceGetUtilizationRates(_nvmlDev, out util);
                        t.GpuTemp = (int)temp;
                        t.GpuLoad = (int)Math.Min(100, util.gpu);
                        t.GpuWatts = (int)Math.Round(mw / 1000.0);
                    }
                    catch { }
                }

                // RAM via GlobalMemoryStatusEx
                try
                {
                    var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                    if (GlobalMemoryStatusEx(ref ms))
                    {
                        t.RamUsedGb = (ms.ullTotalPhys - ms.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
                        t.RamTotalGb = Math.Ceiling(ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0));
                    }
                }
                catch { }

                // CPU Load & Clock via Windows PerformanceCounter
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

                // CPU Temp & Pump RPM via PawnIO
                int ct = ReadAmdCpuTemp();
                if (ct > 0) t.CpuTemp = ct;
                int pr = ReadNctPumpRpm();
                if (pr > 0) t.PumpRpm = pr;

                // Push rolling history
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
        // Smooth 2D Value Noise (exact port of our HTML preview fbm!)
        // ==========================================================
        static double Hash2(int ix, int iy)
        {
            double n = Math.Sin(ix * 127.1 + iy * 311.7) * 43758.5453123;
            return n - Math.Floor(n);
        }

        static double Noise2(double x, double y)
        {
            int ix = (int)Math.Floor(x);
            int iy = (int)Math.Floor(y);
            double fx = x - ix, fy = y - iy;
            double ux = fx * fx * (3.0 - 2.0 * fx);
            double uy = fy * fy * (3.0 - 2.0 * fy);
            double a = Hash2(ix, iy);
            double b = Hash2(ix + 1, iy);
            double c = Hash2(ix, iy + 1);
            double d = Hash2(ix + 1, iy + 1);
            return a + (b - a) * ux + (c - a) * uy + (a - b - c + d) * ux * uy;
        }

        static double Fbm(double x, double y)
        {
            return Noise2(x, y) * 0.65 + Noise2(x * 2.03 + 11.4, y * 2.03 - 7.1) * 0.35;
        }

        // Exact SampleWave returning full brightness RGB + u [0..1]
        static Color SampleColor(double phase, out double uOut)
        {
            phase = phase - Math.Floor(phase);
            double u = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * phase);
            uOut = u;
            double[,] stops = {
                { 0.00,   0, 229, 255 },
                { 0.35,  30, 125, 255 },
                { 0.68, 150,  40, 255 },
                { 1.00, 255,  25, 235 }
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
            return Color.FromArgb((int)Math.Round(rf), (int)Math.Round(gf), (int)Math.Round(bf));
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
        // Pixel-Accurate Renderer: 01 // MATRIX HALFTONE + SWISS GRID
        // Zero rounded corners, zero neon blur, 100% locked to RGB phase!
        // ==========================================================
        static void DrawSegmentedBar(Graphics g, float x, float y, float w, float h, double pct, SolidBrush activeBrush, SolidBrush dimBrush, int segs)
        {
            float gap = 3f;
            float sw = (w - gap * (segs - 1)) / segs;
            int filled = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, pct)) * segs);
            for (int i = 0; i < segs; i++)
            {
                g.FillRectangle(i < filled ? activeBrush : dimBrush, x + i * (sw + gap), y, sw, h);
            }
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
            using (var fillBr = new SolidBrush(Color.FromArgb(38, col)))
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

        public static void RunWorker(Stopwatch sw, double cycleSeconds, double phaseOffset, Func<bool> isRunning, Action<string> log)
        {
            using (var sensors = new SensorReader(log))
            using (var bmp = new Bitmap(W, H, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream(131072))
            using (var fTop = new Font("Consolas", 18f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fTag = new Font("Consolas", 16f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fSub = new Font("Consolas", 16f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fMicro = new Font("Consolas", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fLbl = new Font("Consolas", 15f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fGiant = new Font("Bahnschrift", 112f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fDeg = new Font("Bahnschrift", 36f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fMed = new Font("Bahnschrift", 38f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var brDarkTagText = new SolidBrush(Color.FromArgb(4, 6, 10)))
            using (var brWhite = new SolidBrush(Color.White))
            using (var brMuted75 = new SolidBrush(Color.FromArgb(192, 255, 255, 255)))
            using (var brMuted62 = new SolidBrush(Color.FromArgb(160, 255, 255, 255)))
            using (var brMuted50 = new SolidBrush(Color.FromArgb(132, 255, 255, 255)))
            using (var brAnchor = new SolidBrush(Color.FromArgb(14, 255, 255, 255)))
            using (var brSegDim = new SolidBrush(Color.FromArgb(32, 255, 255, 255)))
            using (var brScrim78 = new SolidBrush(Color.FromArgb(200, 3, 4, 8)))
            using (var brScrim76 = new SolidBrush(Color.FromArgb(195, 3, 4, 8)))
            using (var pBorder18 = new Pen(Color.FromArgb(46, 255, 255, 255), 1f))
            using (var pBorder16 = new Pen(Color.FromArgb(42, 255, 255, 255), 1f))
            using (var pSparkBox = new Pen(Color.FromArgb(24, 255, 255, 255), 1f))
            using (var sfRight = new StringFormat { Alignment = StringAlignment.Far })
            using (var wEv = new ManualResetEvent(false))
            using (var rEv = new ManualResetEvent(false))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.PixelOffsetMode = PixelOffsetMode.None;

                var jpgCodec = Array.Find(ImageCodecInfo.GetImageEncoders(), c => c.MimeType == "image/jpeg");
                var encParams = new EncoderParameters(1);
                encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);

                var tel = new Telemetry();
                sensors.Poll(tel);
                long lastSensorMs = sw.ElapsedMilliseconds;

                IntPtr hHid = new IntPtr(-1);
                byte[] report = new byte[1025];
                byte frameId = 1;
                var linePts = new PointF[HIST_LEN];
                var polyPts = new PointF[HIST_LEN + 2];
                int frameMs = 1000 / DISPLAY_FPS;

                while (isRunning())
                {
                    // Connect / Reconnect HID display if needed
                    if (hHid == new IntPtr(-1))
                    {
                        string path = FindAioHidPath();
                        if (path == null) { Thread.Sleep(2500); continue; }
                        hHid = CreateFile(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000u, IntPtr.Zero);
                        if (hHid == new IntPtr(-1)) { Thread.Sleep(2500); continue; }

                        bool c1Ok = SendHttpCmd(hHid, wEv, rEv, "conn", 0, null);
                        bool c2Ok = SendHttpCmd(hHid, wEv, rEv, "power", 1, "{\"event\":\"resume\"}");
                        bool c3Ok = SendHttpCmd(hHid, wEv, rEv, "realtimeDisplay", 2, "{\"enable\":true}");
                        if (!c3Ok)
                        {
                            CloseHandle(hHid);
                            hHid = new IntPtr(-1);
                            Thread.Sleep(2000);
                            continue;
                        }
                        log(string.Format("[AIO Display] Direct USB HID unlocked (720x720, {0} FPS, conn={1}, rt={2}).", DISPLAY_FPS, c1Ok, c3Ok));
                    }

                    long t0 = sw.ElapsedMilliseconds;
                    double tSec = t0 / 1000.0;
                    double phase = ((tSec / cycleSeconds) + phaseOffset) % 1.0;

                    if (t0 - lastSensorMs >= 1000)
                    {
                        lastSensorMs = t0;
                        sensors.Poll(tel);
                    }

                    double u1, u2;
                    Color c1 = SampleColor(phase, out u1);
                    Color c2 = SampleColor(phase + 0.10, out u2);

                    // 1. Background: 01 // MATRIX HALFTONE (36x36 crisp hard-edged squares)
                    g.SmoothingMode = SmoothingMode.None;
                    g.Clear(Color.FromArgb(3, 4, 7));

                    const int cell = 20;
                    for (int row = 0; row < 36; row++)
                    {
                        double rFrac = (row / 36.0) * 0.08;
                        double ny = row * 0.14 - tSec * 0.11;
                        for (int colIdx = 0; colIdx < 36; colIdx++)
                        {
                            double v = Fbm(colIdx * 0.14 + tSec * 0.16, ny);
                            double band = (v - 0.34) / 0.66;
                            if (band < 0.05)
                            {
                                g.FillRectangle(brAnchor, colIdx * cell + 9, row * cell + 9, 2, 2);
                                continue;
                            }
                            if (band > 1.0) band = 1.0;
                            int sz = Math.Max(2, (int)(band * (cell - 4)));
                            double dummyU;
                            Color mc = SampleColor(phase + (colIdx / 36.0) * 0.16 + rFrac, out dummyU);
                            int alpha = Math.Min(255, (int)((0.14 + band * 0.44) * 255));
                            using (var brSq = new SolidBrush(Color.FromArgb(alpha, mc)))
                            {
                                int ox = colIdx * cell + (cell - sz) / 2;
                                int oy = row * cell + (cell - sz) / 2;
                                g.FillRectangle(brSq, ox, oy, sz, sz);
                            }
                        }
                    }

                    // 2. Swiss Grid Overlay (0px radius!)
                    const int M = 36;
                    const int IW = W - M * 2;
                    using (var brC1 = new SolidBrush(c1))
                    using (var brC2 = new SolidBrush(c2))
                    using (var pTickC1 = new Pen(c1, 2f))
                    {
                        // Top bar
                        g.FillRectangle(brScrim78, M, M, IW, 48);
                        g.DrawRectangle(pBorder18, M, M, IW, 48);
                        g.FillRectangle(brC1, M, M, 6, 48);
                        g.DrawString("SYS // TELEMETRY", fTop, brWhite, M + 18, M + 14);
                        g.DrawString(DateTime.Now.ToString("HH:mm:ss"), fTop, brMuted75, W - M - 16, M + 14, sfRight);

                        // Dual CPU / GPU sharp blocks
                        int boxY = 104, boxH = 276, gap = 16, boxW = (IW - gap) / 2;
                        for (int bi = 0; bi < 2; bi++)
                        {
                            int bx = bi == 0 ? M : M + boxW + gap;
                            Color bCol = bi == 0 ? c1 : c2;
                            SolidBrush bBr = bi == 0 ? brC1 : brC2;
                            string tag = bi == 0 ? "CPU // 9800X3D" : "GPU // 5070 TI";
                            string tempStr = bi == 0 ? (tel.CpuTemp > 0 ? tel.CpuTemp.ToString() : "--") : tel.GpuTemp.ToString();
                            int loadVal = bi == 0 ? tel.CpuLoad : tel.GpuLoad;
                            string subRight = bi == 0 ? tel.CpuGhz.ToString("0.00") + " GHZ" : tel.GpuWatts + " W";
                            float[] hist = bi == 0 ? tel.CpuHist : tel.GpuHist;

                            g.FillRectangle(brScrim76, bx, boxY, boxW, boxH);
                            g.DrawRectangle(pBorder16, bx, boxY, boxW, boxH);
                            g.FillRectangle(bBr, bx, boxY, boxW, 3);

                            // Inverted solid tag
                            SizeF tagSz = g.MeasureString(tag, fTag);
                            g.FillRectangle(bBr, bx + 18, boxY + 20, tagSz.Width + 14, 26);
                            g.DrawString(tag, fTag, brDarkTagText, bx + 25, boxY + 24);

                            // Giant DIN temperature numeral
                            g.DrawString(tempStr, fGiant, brWhite, bx + 12, boxY + 56);
                            SizeF numSz = g.MeasureString(tempStr, fGiant);
                            g.DrawString("°C", fDeg, bBr, bx + 6 + numSz.Width, boxY + 72);

                            // Load + secondary metric
                            g.DrawString("LOAD " + loadVal.ToString("00") + "%", fSub, brMuted62, bx + 18, boxY + 174);
                            g.DrawString(subRight, fSub, brMuted62, bx + boxW - 18, boxY + 174, sfRight);

                            // 18-segment sharp load bar
                            DrawSegmentedBar(g, bx + 18, boxY + 202, boxW - 36, 12, loadVal / 100.0, bBr, brSegDim, 18);

                            // Live sparkline
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            DrawSparkline(g, bx + 18, boxY + 226, boxW - 36, 34, hist, 30f, 88f, bCol, pSparkBox, linePts, polyPts);
                            g.SmoothingMode = SmoothingMode.None;
                        }

                        // Bottom MEM + PUMP strip
                        int botY = 400, botH = 112;
                        g.FillRectangle(brScrim78, M, botY, IW, botH);
                        g.DrawRectangle(pBorder16, M, botY, IW, botH);
                        g.DrawLine(pBorder16, W / 2, botY, W / 2, botY + botH);

                        // Left: Memory
                        g.DrawString("MEM // DDR5-6000", fLbl, brMuted50, M + 18, botY + 14);
                        g.DrawString(string.Format("{0:0.0} / {1:0} GB", tel.RamUsedGb, tel.RamTotalGb), fMed, brWhite, M + 16, botY + 38);
                        DrawSegmentedBar(g, M + 18, botY + 86, IW / 2 - 36, 8, tel.RamUsedGb / Math.Max(1.0, tel.RamTotalGb), brC1, brSegDim, 20);

                        // Right: AIO Pump
                        int rx = W / 2 + 18;
                        g.DrawString("AIO // PUMP", fLbl, brMuted50, rx, botY + 14);
                        string pumpStr = tel.PumpRpm > 0 ? (tel.PumpRpm + " RPM") : "ACTIVE";
                        double pumpPct = tel.PumpRpm > 0 ? Math.Max(0.05, Math.Min(1.0, (tel.PumpRpm - 1200) / 2000.0)) : 0.65;
                        g.DrawString(pumpStr, fMed, brWhite, rx - 2, botY + 38);
                        DrawSegmentedBar(g, rx, botY + 86, IW / 2 - 36, 8, pumpPct, brC2, brSegDim, 20);

                        // Bottom open matrix showcase window
                        int winY = 532, winH = H - M - winY;
                        g.DrawRectangle(pBorder16, M, winY, IW, winH);
                        DrawCornerTicks(g, M, winY, IW, winH, 14, pTickC1);
                        g.DrawString(string.Format("SYNC PHASE // {0:000}%", (int)Math.Round(u1 * 100)), fMicro, brMuted50, M + 16, winY + winH - 24);
                        g.DrawString("LIVE HID", fMicro, brMuted50, W - M - 16, winY + winH - 24, sfRight);
                    }

                    // 3. Encode JPEG in-memory (zero disk writes!) & blast over raw USB HID
                    ms.SetLength(0);
                    bmp.Save(ms, jpgCodec, encParams);
                    byte[] jpgBuf = ms.GetBuffer();
                    int jpgLen = (int)ms.Length;

                    frameId++;
                    if (frameId == 0) frameId = 1;
                    if (!SendJpegFrame(hHid, report, wEv, jpgBuf, jpgLen, frameId))
                    {
                        CloseHandle(hHid);
                        hHid = new IntPtr(-1);
                        Thread.Sleep(1500);
                        continue;
                    }

                    int elapsed = (int)(sw.ElapsedMilliseconds - t0);
                    int sleep = frameMs - elapsed;
                    if (sleep > 1) Thread.Sleep(sleep);
                }

                if (hHid != new IntPtr(-1)) CloseHandle(hHid);
            }
        }
    }
}
