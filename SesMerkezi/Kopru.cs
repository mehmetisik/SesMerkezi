﻿// Ses Merkezi - Ses Köprüsü bölümü ve ana pencere.
// Bir bilgisayarda çalan sesi aynı ağdaki başka bir bilgisayarda çalar.
// Ek kütüphane gerektirmez. Windows'un içindeki .NET Framework derleyicisiyle derlenir (Derle.bat).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SesKoprusu
{
    // ================================================================== Ortak
    static class Proto
    {
        public const int DefaultPort = 24680;      // ses portu; uzaktan kontrol = port + 1
        public const int HeaderSize = 16;
        public const int MaxPayload = 1152;        // 288 stereo 16-bit kare
        public const int MaxPayloadFec = 640;      // korumalı modda paket küçük tutulur (MTU aşılmasın)
        public const int FlagRedundant = 1;

        public static readonly byte[] AudioMagic = Encoding.ASCII.GetBytes("SKA1");
        public static readonly byte[] DiscoverQ = Encoding.ASCII.GetBytes("SKD?");
        public static readonly byte[] DiscoverR = Encoding.ASCII.GetBytes("SKD!");
        public static readonly byte[] PingQ = Encoding.ASCII.GetBytes("SKP?");
        public static readonly byte[] PingR = Encoding.ASCII.GetBytes("SKP!");
        public static readonly byte[] CtlQuery = Encoding.ASCII.GetBytes("SKC?");
        public static readonly byte[] CtlStatus = Encoding.ASCII.GetBytes("SKC!");
        public static readonly byte[] CtlStart = Encoding.ASCII.GetBytes("SKCS");
        public static readonly byte[] CtlStop = Encoding.ASCII.GetBytes("SKCT");
        public static readonly byte[] CtlDenied = Encoding.ASCII.GetBytes("SKCX");

        public static bool StartsWith(byte[] buf, int len, byte[] magic)
        {
            if (len < magic.Length) return false;
            for (int i = 0; i < magic.Length; i++) if (buf[i] != magic[i]) return false;
            return true;
        }

        public static byte[] Concat(byte[] a, byte[] b)
        {
            byte[] r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        // Ping cevabı: SKP! + gelen 4 baytlık numara + bilgisayar adı
        public static byte[] PingReply(byte[] req, int len)
        {
            byte[] name = Encoding.UTF8.GetBytes(Environment.MachineName);
            byte[] r = new byte[8 + name.Length];
            Buffer.BlockCopy(PingR, 0, r, 0, 4);
            if (len >= 8) Buffer.BlockCopy(req, 4, r, 4, 4);
            Buffer.BlockCopy(name, 0, r, 8, name.Length);
            return r;
        }

        public static void DisableConnReset(Socket s)
        {
            // SIO_UDP_CONNRESET: karşı taraf kapalıyken gelen ICMP hatası soketi bozmasın
            try { s.IOControl(unchecked((int)0x9800000C), new byte[] { 0, 0, 0, 0 }, null); } catch { }
        }

        public static void WriteU32(byte[] b, int o, uint v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
        }

        public static uint ReadU32(byte[] b, int o)
        {
            return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        }

        public static List<IPAddress> LocalIPv4()
        {
            List<IPAddress> list = new List<IPAddress>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork) list.Add(ua.Address);
                }
            }
            catch { }
            return list;
        }

        public static List<IPAddress> BroadcastAddresses()
        {
            List<IPAddress> list = new List<IPAddress>();
            list.Add(IPAddress.Broadcast);
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        byte[] ip = ua.Address.GetAddressBytes();
                        byte[] mask = ua.IPv4Mask.GetAddressBytes();
                        byte[] bc = new byte[4];
                        for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                        list.Add(new IPAddress(bc));
                    }
                }
            }
            catch { }
            return list;
        }

        // "AD - 192.168.1.20", "192.168.1.20" veya bilgisayar adı -> IPv4
        public static IPAddress Resolve(string text)
        {
            text = (text ?? "").Trim();
            int dash = text.LastIndexOf(" - ");
            if (dash >= 0) text = text.Substring(dash + 3).Trim();
            int paren = text.IndexOf(" (");
            if (paren > 0) text = text.Substring(0, paren).Trim();
            if (text.Length == 0) throw new Exception("Adres yazılmamış");
            IPAddress ip;
            if (IPAddress.TryParse(text, out ip)) return ip;
            foreach (IPAddress a in Dns.GetHostAddresses(text))
                if (a.AddressFamily == AddressFamily.InterNetwork) return a;
            throw new Exception("Adres bulunamadı: " + text);
        }

        // Bağlantı testi: cevap veren bilgisayarın adı, yoksa null
        public static string Ping(IPAddress ip, int port, out int ms)
        {
            ms = -1;
            using (UdpClient u = new UdpClient(0))
            {
                DisableConnReset(u.Client);
                u.Client.ReceiveTimeout = 200;
                byte[] nonce = BitConverter.GetBytes(Environment.TickCount ^ 0x5A17C3E1);
                byte[] q = Concat(PingQ, nonce);
                Stopwatch sw = new Stopwatch();
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    sw.Restart();
                    try { u.Send(q, q.Length, new IPEndPoint(ip, port)); } catch { }
                    while (sw.ElapsedMilliseconds < 500)
                    {
                        try
                        {
                            IPEndPoint from = null;
                            byte[] r = u.Receive(ref from);
                            if (r.Length >= 8 && StartsWith(r, r.Length, PingR) &&
                                r[4] == nonce[0] && r[5] == nonce[1] && r[6] == nonce[2] && r[7] == nonce[3])
                            {
                                ms = (int)sw.ElapsedMilliseconds;
                                return Encoding.UTF8.GetString(r, 8, r.Length - 8);
                            }
                        }
                        catch (SocketException) { }
                    }
                }
            }
            return null;
        }
    }

    static class WinMM
    {
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        public struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public int nSamplesPerSec;
            public int nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEHDR
        {
            public IntPtr lpData;
            public int dwBufferLength;
            public int dwBytesRecorded;
            public IntPtr dwUser;
            public int dwFlags;
            public int dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WAVEOUTCAPS
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
            public uint dwSupport;
        }

        public const int WHDR_DONE = 1;
        public const int CALLBACK_EVENT = 0x00050000;

        [DllImport("winmm.dll")] public static extern int waveOutGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "waveOutGetDevCapsW")]
        public static extern int waveOutGetDevCaps(IntPtr uDeviceID, ref WAVEOUTCAPS caps, int size);
        [DllImport("winmm.dll")]
        public static extern int waveOutOpen(out IntPtr hWaveOut, IntPtr uDeviceID, ref WAVEFORMATEX fmt, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] public static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveOutReset(IntPtr h);
        [DllImport("winmm.dll")] public static extern int waveOutClose(IntPtr h);

        public static List<string> OutputDeviceNames()
        {
            List<string> names = new List<string>();
            int n = waveOutGetNumDevs();
            for (int i = 0; i < n; i++)
            {
                WAVEOUTCAPS c = new WAVEOUTCAPS();
                if (waveOutGetDevCaps(new IntPtr(i), ref c, Marshal.SizeOf(typeof(WAVEOUTCAPS))) == 0)
                    names.Add(c.szPname);
                else
                    names.Add("Cihaz " + i);
            }
            return names;
        }
    }

    // Windows'un ses iş parçacıklarına öncelik veren servisi (MMCSS)
    static class MmThread
    {
        [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr AvSetMmThreadCharacteristics(string taskName, ref int taskIndex);
        [DllImport("avrt.dll")]
        static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

        public static IntPtr Enter(string task)
        {
            try { int idx = 0; return AvSetMmThreadCharacteristics(task, ref idx); }
            catch { return IntPtr.Zero; }
        }

        public static void Leave(IntPtr h)
        {
            if (h == IntPtr.Zero) return;
            try { AvRevertMmThreadCharacteristics(h); } catch { }
        }
    }

    static class OsInfo
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OSVERSIONINFOW
        {
            public int dwOSVersionInfoSize;
            public int dwMajorVersion;
            public int dwMinorVersion;
            public int dwBuildNumber;
            public int dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szCSDVersion;
        }

        [DllImport("ntdll.dll")]
        static extern int RtlGetVersion(ref OSVERSIONINFOW v);

        // Program bazlı ses yakalama Windows 10 2004 (yapı 19041) ile geldi
        public static bool ProcessLoopbackSupported
        {
            get
            {
                try
                {
                    OSVERSIONINFOW v = new OSVERSIONINFOW();
                    v.dwOSVersionInfoSize = Marshal.SizeOf(typeof(OSVERSIONINFOW));
                    if (RtlGetVersion(ref v) == 0) return v.dwMajorVersion >= 10 && v.dwBuildNumber >= 19041;
                }
                catch { }
                return false;
            }
        }
    }

    // ================================================================== WASAPI
    // Not: Windows ses cihazı listesi (MMDeviceEnumerator) sınıfı Mikrofon.cs'de tanımlı
    // (MicMuter.MMDeviceEnumeratorCom). Aynı COM sınıfı programda iki kez tanımlanırsa
    // Windows ikisine aynı nesneyi verir ve "tür atanamadı" hatası oluşur; bu yüzden tek tanım var.

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    // --- Program bazlı ses yakalama (Windows 10 2004+)
    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Done = new ManualResetEvent(false);
        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            Done.Set();
            return 0;
        }
    }

    static class ProcessLoopback
    {
        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
        public static extern int ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);
    }

    class ProcessNotFoundException : Exception
    {
        public ProcessNotFoundException(string msg) : base(msg) { }
    }

    class AudioFormat
    {
        public int Channels, Rate, BlockAlign, Bits, BytesPerSample;
        public bool IsFloat;

        static readonly Guid PcmGuid = new Guid("00000001-0000-0010-8000-00aa00389b71");
        static readonly Guid FloatGuid = new Guid("00000003-0000-0010-8000-00aa00389b71");

        public static AudioFormat Parse(IntPtr p)
        {
            AudioFormat f = new AudioFormat();
            int tag = (ushort)Marshal.ReadInt16(p, 0);
            f.Channels = (ushort)Marshal.ReadInt16(p, 2);
            f.Rate = Marshal.ReadInt32(p, 4);
            f.BlockAlign = (ushort)Marshal.ReadInt16(p, 12);
            f.Bits = (ushort)Marshal.ReadInt16(p, 14);
            if (tag == 0xFFFE)
            {
                byte[] g = new byte[16];
                Marshal.Copy(IntPtr.Add(p, 24), g, 0, 16);
                Guid sub = new Guid(g);
                if (sub == FloatGuid) f.IsFloat = true;
                else if (sub != PcmGuid) throw new Exception("Desteklenmeyen ses biçimi");
            }
            else if (tag == 3) f.IsFloat = true;
            else if (tag != 1) throw new Exception("Desteklenmeyen ses biçimi (" + tag + ")");

            f.BytesPerSample = f.Bits / 8;
            if (f.IsFloat && f.Bits != 32) throw new Exception("Desteklenmeyen float biçimi");
            if (!f.IsFloat && f.Bits != 16 && f.Bits != 24 && f.Bits != 32) throw new Exception("Desteklenmeyen bit derinliği");
            if (f.Channels < 1) throw new Exception("Geçersiz kanal sayısı");
            return f;
        }

        public short ReadSample(byte[] b, int off)
        {
            if (IsFloat)
            {
                float v = BitConverter.ToSingle(b, off);
                if (!(v > -1f)) v = -1f; // NaN da buraya düşer
                else if (v > 1f) v = 1f;
                return (short)(v * 32767f);
            }
            switch (Bits)
            {
                case 16: return (short)(b[off] | (b[off + 1] << 8));
                case 24: return (short)(b[off + 1] | (b[off + 2] << 8));
                case 32: return (short)(b[off + 2] | (b[off + 3] << 8));
            }
            return 0;
        }

        public override string ToString()
        {
            return Rate + " Hz, " + Channels + " kanal, " + (IsFloat ? "float" : Bits + "-bit");
        }
    }

    // ================================================================== Gönderici
    class AudioSender
    {
        volatile bool running;
        Thread thread;
        IPEndPoint target;
        string processName;
        uint seq;
        ushort session;
        readonly byte[] prevBuf = new byte[Proto.MaxPayload];
        int prevLen;

        public long BytesSent;
        public volatile string FormatText = "";
        public volatile string Error;
        public volatile bool Paused;        // kısayol ile susturma
        public volatile bool Redundancy;    // paket kaybı koruması
        public volatile bool MeterEnabled;
        public int PeakL, PeakR;

        public bool Running { get { return running; } }

        public void Start(IPEndPoint ep, string procName)
        {
            target = ep;
            processName = string.IsNullOrEmpty(procName) ? null : procName;
            seq = 0;
            prevLen = 0;
            session = (ushort)new Random().Next(1, 65535);
            Interlocked.Exchange(ref BytesSent, 0);
            Error = null;
            FormatText = "";
            running = true;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Priority = ThreadPriority.AboveNormal;
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            if (thread != null) thread.Join(3000);
            thread = null;
        }

        void Run()
        {
            IntPtr mmcss = MmThread.Enter("Audio");
            UdpClient udp = new UdpClient();
            Proto.DisableConnReset(udp.Client);
            byte[] pkt = new byte[Proto.HeaderSize + Proto.MaxPayload * 2 + 2];
            try
            {
                while (running)
                {
                    int waitMs = 0;
                    try
                    {
                        if (processName != null) CaptureProcess(udp, pkt);
                        else CaptureSystem(udp, pkt);
                    }
                    catch (ProcessNotFoundException ex) { Error = ex.Message; waitMs = 3000; }
                    catch (Exception ex) { Error = ex.Message; waitMs = 1000; }
                    for (int i = 0; i < waitMs / 100 && running; i++) Thread.Sleep(100);
                }
            }
            finally
            {
                udp.Close();
                MmThread.Leave(mmcss);
            }
        }

        static void Check(int hr, string what)
        {
            if (hr < 0) throw new Exception(what + " (hata 0x" + hr.ToString("X8") + ")");
        }

        static string DefaultDeviceId(IMMDeviceEnumerator en)
        {
            IMMDevice d;
            if (en.GetDefaultAudioEndpoint(0, 0, out d) < 0 || d == null) return null;
            string id;
            int hr = d.GetId(out id);
            Marshal.ReleaseComObject(d);
            return hr < 0 ? null : id;
        }

        // ---- Tüm sistem sesi
        void CaptureSystem(UdpClient udp, byte[] pkt)
        {
            object enumObj = null;
            IMMDevice dev = null;
            IAudioClient client = null;
            IAudioCaptureClient cap = null;
            IntPtr fmtPtr = IntPtr.Zero;
            try
            {
                enumObj = new MicMuter.MMDeviceEnumeratorCom();
                IMMDeviceEnumerator en = (IMMDeviceEnumerator)enumObj;
                Check(en.GetDefaultAudioEndpoint(0, 0, out dev), "Varsayılan ses çıkışı bulunamadı");
                string devId;
                dev.GetId(out devId);

                Guid iidClient = typeof(IAudioClient).GUID;
                object o;
                Check(dev.Activate(ref iidClient, 23, IntPtr.Zero, out o), "Ses cihazı açılamadı");
                client = (IAudioClient)o;

                Check(client.GetMixFormat(out fmtPtr), "Ses biçimi okunamadı");
                AudioFormat f = AudioFormat.Parse(fmtPtr);

                const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
                Check(client.Initialize(0, AUDCLNT_STREAMFLAGS_LOOPBACK, 1000000, 0, fmtPtr, IntPtr.Zero), "Ses yakalama başlatılamadı");

                Guid iidCap = typeof(IAudioCaptureClient).GUID;
                Check(client.GetService(ref iidCap, out o), "Yakalama servisi alınamadı");
                cap = (IAudioCaptureClient)o;

                Check(client.Start(), "Yakalama başlatılamadı");
                FormatText = "Tüm sistem sesi, " + f;
                Error = null;

                // Windows'ta varsayılan çıkış değişirse yeni cihaza geç
                Pump(cap, f, udp, pkt, null, delegate
                {
                    string now = DefaultDeviceId(en);
                    return now != null && now != devId;
                });
                client.Stop();
            }
            finally
            {
                if (cap != null) Marshal.ReleaseComObject(cap);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
                // enumObj bırakılmıyor: bu nesne mikrofon bölümüyle ortak (Windows tek bir nesne veriyor);
                // burada serbest bırakmak mikrofon bölümünün aynı nesnesini bozabilir.
                if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
            }
        }

        // ---- Sadece seçilen programın sesi
        static Process FindProcess(string name)
        {
            Process[] ps = Process.GetProcessesByName(name);
            Process pick = null;
            foreach (Process p in ps)
            {
                bool hasWindow = false;
                try { hasWindow = p.MainWindowHandle != IntPtr.Zero; } catch { }
                if (hasWindow && pick == null) pick = p;
            }
            if (pick == null && ps.Length > 0) pick = ps[0];
            foreach (Process p in ps) if (p != pick) p.Dispose();
            if (pick == null)
                throw new ProcessNotFoundException("\"" + name + "\" çalışmıyor. Program açılınca kendiliğinden bağlanacak.");
            return pick;
        }

        void CaptureProcess(UdpClient udp, byte[] pkt)
        {
            Process proc = FindProcess(processName);
            IntPtr blob = IntPtr.Zero, propVar = IntPtr.Zero, fmtPtr = IntPtr.Zero;
            object opObj = null;
            IAudioClient client = null;
            IAudioCaptureClient cap = null;
            AutoResetEvent evt = new AutoResetEvent(false);
            try
            {
                // AUDIOCLIENT_ACTIVATION_PARAMS: tür = işlem geri döngüsü, hedef işlem + alt işlemleri
                blob = Marshal.AllocHGlobal(12);
                Marshal.WriteInt32(blob, 0, 1);
                Marshal.WriteInt32(blob, 4, proc.Id);
                Marshal.WriteInt32(blob, 8, 0);

                // PROPVARIANT (VT_BLOB)
                propVar = Marshal.AllocHGlobal(24);
                for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(propVar, i, 0);
                Marshal.WriteInt16(propVar, 0, 65);
                Marshal.WriteInt32(propVar, 8, 12);
                Marshal.WriteIntPtr(propVar, IntPtr.Size == 8 ? 16 : 12, blob);

                ActivationHandler handler = new ActivationHandler();
                IActivateAudioInterfaceAsyncOperation op;
                Check(ProcessLoopback.ActivateAudioInterfaceAsync("VAD\\Process_Loopback", typeof(IAudioClient).GUID, propVar, handler, out op),
                    "Program sesi yakalanamadı");
                opObj = op;
                if (!handler.Done.WaitOne(5000)) throw new Exception("Program sesine bağlanılamadı (zaman aşımı)");
                int hr;
                object iface;
                Check(op.GetActivateResult(out hr, out iface), "Program sesine bağlanılamadı");
                Check(hr, "Program sesine bağlanılamadı");
                client = (IAudioClient)iface;

                // Bu modda biçimi biz belirleriz: 48 kHz, stereo, 16-bit
                fmtPtr = Marshal.AllocHGlobal(18);
                Marshal.WriteInt16(fmtPtr, 0, 1);
                Marshal.WriteInt16(fmtPtr, 2, 2);
                Marshal.WriteInt32(fmtPtr, 4, 48000);
                Marshal.WriteInt32(fmtPtr, 8, 48000 * 4);
                Marshal.WriteInt16(fmtPtr, 12, 4);
                Marshal.WriteInt16(fmtPtr, 14, 16);
                Marshal.WriteInt16(fmtPtr, 16, 0);
                AudioFormat f = AudioFormat.Parse(fmtPtr);

                int flags = 0x00020000 /*LOOPBACK*/ | 0x00040000 /*EVENTCALLBACK*/ | unchecked((int)0x80000000) /*AUTOCONVERTPCM*/;
                Check(client.Initialize(0, flags, 200000, 0, fmtPtr, IntPtr.Zero), "Program sesi başlatılamadı");
                Check(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()), "Program sesi başlatılamadı");

                Guid iidCap = typeof(IAudioCaptureClient).GUID;
                object o;
                Check(client.GetService(ref iidCap, out o), "Yakalama servisi alınamadı");
                cap = (IAudioCaptureClient)o;
                Check(client.Start(), "Yakalama başlatılamadı");
                FormatText = "Sadece \"" + processName + "\" programı, " + f;
                Error = null;

                // Program kapanırsa yeniden bulmak için çık
                Pump(cap, f, udp, pkt, evt, delegate
                {
                    try { proc.Refresh(); return proc.HasExited; } catch { return false; }
                });
                client.Stop();
            }
            finally
            {
                if (cap != null) Marshal.ReleaseComObject(cap);
                if (client != null) Marshal.ReleaseComObject(client);
                if (opObj != null) Marshal.ReleaseComObject(opObj);
                if (fmtPtr != IntPtr.Zero) Marshal.FreeHGlobal(fmtPtr);
                if (propVar != IntPtr.Zero) Marshal.FreeHGlobal(propVar);
                if (blob != IntPtr.Zero) Marshal.FreeHGlobal(blob);
                evt.Close();
                proc.Dispose();
            }
        }

        // Yakalanan sesi okuyup gönderir. needRestart 2 sn'de bir sorulur.
        void Pump(IAudioCaptureClient cap, AudioFormat f, UdpClient udp, byte[] pkt, WaitHandle evt, Func<bool> needRestart)
        {
            byte[] raw = new byte[0];
            int lastCheck = Environment.TickCount;
            while (running)
            {
                if (evt != null) evt.WaitOne(100); else Thread.Sleep(10);
                uint packetFrames;
                Check(cap.GetNextPacketSize(out packetFrames), "Ses cihazı değişti");
                while (packetFrames > 0 && running)
                {
                    IntPtr data; uint frames, flags; ulong p1, p2;
                    Check(cap.GetBuffer(out data, out frames, out flags, out p1, out p2), "Ses cihazı değişti");
                    int bytes = (int)frames * f.BlockAlign;
                    if (raw.Length < bytes) raw = new byte[bytes];
                    bool silent = (flags & 2) != 0; // AUDCLNT_BUFFERFLAGS_SILENT
                    if (!silent && bytes > 0) Marshal.Copy(data, raw, 0, bytes);
                    cap.ReleaseBuffer(frames);
                    SendFrames(udp, pkt, raw, (int)frames, f, silent);
                    Check(cap.GetNextPacketSize(out packetFrames), "Ses cihazı değişti");
                }
                if (Environment.TickCount - lastCheck > 2000)
                {
                    lastCheck = Environment.TickCount;
                    if (needRestart()) return;
                }
            }
        }

        void SendFrames(UdpClient udp, byte[] pkt, byte[] raw, int frames, AudioFormat f, bool silent)
        {
            if (Paused) { prevLen = 0; return; }
            int max = Redundancy ? Proto.MaxPayloadFec : Proto.MaxPayload;
            bool meter = MeterEnabled;
            int pl = 0, pr = 0;
            int pos = 0;
            for (int i = 0; i < frames; i++)
            {
                short l = 0, r = 0;
                if (!silent)
                {
                    int b = i * f.BlockAlign;
                    l = f.ReadSample(raw, b);
                    r = f.Channels > 1 ? f.ReadSample(raw, b + f.BytesPerSample) : l;
                    if (meter)
                    {
                        int al = l < 0 ? -l : l, ar = r < 0 ? -r : r;
                        if (al > pl) pl = al;
                        if (ar > pr) pr = ar;
                    }
                }
                int o = Proto.HeaderSize + pos;
                pkt[o] = (byte)l; pkt[o + 1] = (byte)(l >> 8);
                pkt[o + 2] = (byte)r; pkt[o + 3] = (byte)(r >> 8);
                pos += 4;
                if (pos >= max) { SendPacket(udp, pkt, pos, f.Rate); pos = 0; }
            }
            if (pos > 0) SendPacket(udp, pkt, pos, f.Rate);
            if (meter)
            {
                if (pl > PeakL) PeakL = pl;
                if (pr > PeakR) PeakR = pr;
            }
        }

        // Paket: [başlık 16][ses][varsa: önceki paketin sesi][varsa: önceki uzunluk 2 bayt]
        void SendPacket(UdpClient udp, byte[] pkt, int payload, int rate)
        {
            Buffer.BlockCopy(Proto.AudioMagic, 0, pkt, 0, 4);
            Proto.WriteU32(pkt, 4, seq++);
            Proto.WriteU32(pkt, 8, (uint)rate);
            pkt[12] = 2;
            pkt[14] = (byte)session; pkt[15] = (byte)(session >> 8);
            int total = Proto.HeaderSize + payload;
            if (Redundancy)
            {
                pkt[13] = Proto.FlagRedundant;
                if (prevLen > 0) { Buffer.BlockCopy(prevBuf, 0, pkt, total, prevLen); total += prevLen; }
                pkt[total] = (byte)prevLen; pkt[total + 1] = (byte)(prevLen >> 8);
                total += 2;
                Buffer.BlockCopy(pkt, Proto.HeaderSize, prevBuf, 0, payload);
                prevLen = payload;
            }
            else
            {
                pkt[13] = 0;
                prevLen = 0;
            }
            try
            {
                udp.Send(pkt, total, target);
                Interlocked.Add(ref BytesSent, total);
            }
            catch (SocketException) { }
        }

        // Ağdaki alıcıları bul: "ad - ip" listesi döner
        public static List<string> Discover(int port)
        {
            List<string> found = new List<string>();
            using (UdpClient u = new UdpClient(0))
            {
                u.EnableBroadcast = true;
                Proto.DisableConnReset(u.Client);
                foreach (IPAddress a in Proto.BroadcastAddresses())
                {
                    try { u.Send(Proto.DiscoverQ, Proto.DiscoverQ.Length, new IPEndPoint(a, port)); } catch { }
                }
                u.Client.ReceiveTimeout = 250;
                DateTime end = DateTime.Now.AddMilliseconds(1500);
                while (DateTime.Now < end)
                {
                    try
                    {
                        IPEndPoint from = null;
                        byte[] r = u.Receive(ref from);
                        if (!Proto.StartsWith(r, r.Length, Proto.DiscoverR)) continue;
                        string name = Encoding.UTF8.GetString(r, 4, r.Length - 4);
                        string entry = name + " - " + from.Address;
                        if (!found.Contains(entry)) found.Add(entry);
                    }
                    catch (SocketException) { }
                }
            }
            return found;
        }
    }

    // ================================================================== Alıcı
    class AudioReceiver
    {
        volatile bool running;
        Thread netThread, playThread;
        Socket sock;
        readonly AutoResetEvent wake = new AutoResetEvent(false);

        public volatile int DeviceId = -1;   // -1 = Windows varsayılanı
        public volatile int Volume = 100;    // yüzde
        public volatile int TargetMs = 50;
        public volatile bool Muted;
        public volatile bool AutoLatency;
        public volatile bool MeterEnabled;

        public long Packets, Lost, Recovered, Underruns;
        public int PeakL, PeakR;
        public volatile int IncomingRate;
        public volatile int BufferedMs;
        public volatile string Error;
        public volatile string LastSender;
        public volatile int LastPacketTick;

        readonly object sync = new object();
        readonly short[] ring = new short[1 << 17]; // 65536 kare = 48 kHz'de ~1,4 sn
        int rHead, rCount, ringRate;               // short cinsinden (her zaman çift)
        bool buffering = true;

        // Yeniden örnekleme: iki bilgisayarın saat farkını tık sesi olmadan kapatır
        double pos = 1.0, emaMs = -1;
        int prevL, prevR, nextL, nextR;

        // Otomatik gecikme
        volatile bool glitchPending;
        volatile int underrunTick;
        int lastRaiseTick, lastLowerTick;

        uint lastSeq; int lastSession = -1;

        public bool Running { get { return running; } }

        public void Start(int port)
        {
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try { sock.Bind(new IPEndPoint(IPAddress.Any, port)); }
            catch { sock.Close(); throw; }
            Proto.DisableConnReset(sock);
            sock.ReceiveTimeout = 500;
            try { sock.ReceiveBufferSize = 256 * 1024; } catch { }
            Interlocked.Exchange(ref Packets, 0);
            Interlocked.Exchange(ref Lost, 0);
            Interlocked.Exchange(ref Recovered, 0);
            Interlocked.Exchange(ref Underruns, 0);
            lock (sync) { rHead = 0; rCount = 0; ringRate = 0; buffering = true; ResetResampler(); }
            lastSession = -1;
            IncomingRate = 0;
            LastSender = null;
            Error = null;
            glitchPending = false;
            lastRaiseTick = lastLowerTick = Environment.TickCount;
            running = true;
            netThread = new Thread(NetLoop); netThread.IsBackground = true; netThread.Priority = ThreadPriority.AboveNormal; netThread.Start();
            playThread = new Thread(PlayLoop); playThread.IsBackground = true; playThread.Priority = ThreadPriority.Highest; playThread.Start();
        }

        public void Stop()
        {
            running = false;
            try { sock.Close(); } catch { }
            wake.Set();
            if (netThread != null) netThread.Join(2000);
            if (playThread != null) playThread.Join(2000);
            netThread = playThread = null;
        }

        void ResetResampler() { pos = 1.0; emaMs = -1; prevL = prevR = nextL = nextR = 0; }

        void NetLoop()
        {
            byte[] hostName = Encoding.UTF8.GetBytes(Environment.MachineName);
            byte[] reply = new byte[4 + hostName.Length];
            Buffer.BlockCopy(Proto.DiscoverR, 0, reply, 0, 4);
            Buffer.BlockCopy(hostName, 0, reply, 4, hostName.Length);
            byte[] d = new byte[4096]; // tekrar kullanılan tampon: paket başına bellek ayrılmaz
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            string lastSenderStr = null; IPAddress lastSenderIp = null;

            while (running)
            {
                EndPoint from = any;
                int len;
                try { len = sock.ReceiveFrom(d, ref from); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                catch (Exception) { if (!running) break; continue; }

                if (Proto.StartsWith(d, len, Proto.DiscoverQ))
                {
                    try { sock.SendTo(reply, from); } catch { }
                    continue;
                }
                if (Proto.StartsWith(d, len, Proto.PingQ))
                {
                    try { sock.SendTo(Proto.PingReply(d, len), from); } catch { }
                    continue;
                }
                if (len <= Proto.HeaderSize || !Proto.StartsWith(d, len, Proto.AudioMagic)) continue;

                uint seq = Proto.ReadU32(d, 4);
                int rate = (int)Proto.ReadU32(d, 8);
                int flags = d[13];
                int session = d[14] | (d[15] << 8);
                if (rate < 8000 || rate > 384000) continue;

                int curLen, prevLen = 0;
                if ((flags & Proto.FlagRedundant) != 0)
                {
                    if (len < Proto.HeaderSize + 2) continue;
                    prevLen = d[len - 2] | (d[len - 1] << 8);
                    curLen = len - Proto.HeaderSize - 2 - prevLen;
                    if (curLen < 0 || prevLen < 0) continue;
                }
                else curLen = len - Proto.HeaderSize;
                curLen &= ~3;
                prevLen &= ~3;

                bool recover = false;
                if (session == lastSession)
                {
                    int diff = (int)(seq - lastSeq);
                    if (diff <= 0) continue; // geç ya da tekrar gelen paket
                    if (diff == 2 && prevLen > 0) { recover = true; Interlocked.Increment(ref Recovered); }
                    else if (diff > 1) Interlocked.Add(ref Lost, diff - 1);
                }
                lastSession = session;
                lastSeq = seq;

                int now = Environment.TickCount;
                Interlocked.Increment(ref Packets);
                IPAddress ip = ((IPEndPoint)from).Address;
                if (!ip.Equals(lastSenderIp)) { lastSenderIp = ip; lastSenderStr = ip.ToString(); }
                LastSender = lastSenderStr;
                LastPacketTick = now;
                IncomingRate = rate;

                // Otomatik gecikme: ses akarken tampon boşaldıysa (ağ takılması) tamponu büyüt,
                // uzun süre sorun yoksa yavaşça küçült
                if (glitchPending)
                {
                    glitchPending = false;
                    if (AutoLatency && now - underrunTick < 300)
                    {
                        TargetMs = Math.Min(300, TargetMs + 20);
                        lastRaiseTick = now;
                    }
                }
                else if (AutoLatency && TargetMs > 30 && now - lastRaiseTick > 60000 && now - lastLowerTick > 30000)
                {
                    TargetMs = Math.Max(30, TargetMs - 10);
                    lastLowerTick = now;
                }

                lock (sync)
                {
                    if (rate != ringRate) { ringRate = rate; rHead = 0; rCount = 0; buffering = true; ResetResampler(); }
                    if (recover) RingWrite(d, Proto.HeaderSize + curLen, prevLen); // kaybolan paketi yedekten tamamla
                    RingWrite(d, Proto.HeaderSize, curLen);
                }
            }
        }

        void RingWrite(byte[] src, int off, int nBytes)
        {
            int n = nBytes / 2; // short sayısı
            if (n <= 0) return;
            int cap = ring.Length;
            if (n > cap) { off += (n - cap) * 2; n = cap; }
            int overflow = rCount + n - cap;
            if (overflow > 0) { rHead = (rHead + overflow) & (cap - 1); rCount -= overflow; }
            int tail = (rHead + rCount) & (cap - 1);
            int first = Math.Min(n, cap - tail);
            Buffer.BlockCopy(src, off, ring, tail * 2, first * 2);
            if (n > first) Buffer.BlockCopy(src, off + first * 2, ring, 0, (n - first) * 2);
            rCount += n;
        }

        bool NextFrame()
        {
            if (rCount < 2) return false;
            prevL = nextL; prevR = nextR;
            nextL = ring[rHead]; nextR = ring[rHead + 1];
            rHead = (rHead + 2) & (ring.Length - 1);
            rCount -= 2;
            return true;
        }

        // len bayt = len/4 kare üretir
        void Fill(byte[] buf, int len)
        {
            int frames = len / 4;
            int produced = 0;
            int vol = Volume;
            bool meter = MeterEnabled;
            int pl = 0, pr = 0;
            lock (sync)
            {
                if (ringRate > 0)
                {
                    int target = TargetMs;
                    int levelMs = (rCount / 2) * 1000 / ringRate;
                    if (buffering && levelMs >= target) { buffering = false; ResetResampler(); }

                    if (!buffering)
                    {
                        if (levelMs > target + 400)
                        {
                            int drop = ((levelMs - target) * ringRate / 1000) * 2;
                            if (drop > rCount) drop = rCount;
                            rHead = (rHead + drop) & (ring.Length - 1); rCount -= drop;
                            levelMs = target; emaMs = target;
                        }
                        if (emaMs < 0) emaMs = levelMs;
                        emaMs += (levelMs - emaMs) * 0.02;
                        double adj = (emaMs - target) * 0.0001;
                        if (adj > 0.003) adj = 0.003; else if (adj < -0.003) adj = -0.003;
                        double step = 1.0 + adj;

                        int o = 0;
                        for (; produced < frames; produced++)
                        {
                            bool ok = true;
                            while (pos >= 1.0) { if (!NextFrame()) { ok = false; break; } pos -= 1.0; }
                            if (!ok) break;
                            int l = prevL + (int)((nextL - prevL) * pos);
                            int r = prevR + (int)((nextR - prevR) * pos);
                            if (vol != 100)
                            {
                                l = l * vol / 100; r = r * vol / 100;
                                if (l > 32767) l = 32767; else if (l < -32768) l = -32768;
                                if (r > 32767) r = 32767; else if (r < -32768) r = -32768;
                            }
                            if (meter)
                            {
                                int al = l < 0 ? -l : l, ar = r < 0 ? -r : r;
                                if (al > pl) pl = al;
                                if (ar > pr) pr = ar;
                            }
                            buf[o] = (byte)l; buf[o + 1] = (byte)(l >> 8);
                            buf[o + 2] = (byte)r; buf[o + 3] = (byte)(r >> 8);
                            o += 4;
                            pos += step;
                        }
                        if (produced < frames)
                        {
                            buffering = true;
                            Interlocked.Increment(ref Underruns);
                            underrunTick = Environment.TickCount;
                            glitchPending = true;
                        }
                    }
                    BufferedMs = (rCount / 2) * 1000 / ringRate;
                }
            }
            if (Muted)
            {
                Array.Clear(buf, 0, len);
                return;
            }
            if (meter)
            {
                if (pl > PeakL) PeakL = pl;
                if (pr > PeakR) PeakR = pr;
            }
            if (produced < frames)
            {
                int start = produced * 4;
                // Kesintide ani düşüş yerine kısa sönümleme (tık sesini önler)
                int fade = Math.Min(64, frames - produced);
                int lastL = produced > 0 ? (short)(buf[start - 4] | (buf[start - 3] << 8)) : 0;
                int lastR = produced > 0 ? (short)(buf[start - 2] | (buf[start - 1] << 8)) : 0;
                for (int i = 0; i < fade; i++)
                {
                    int l = lastL * (fade - i) / (fade + 1), r = lastR * (fade - i) / (fade + 1);
                    int o = start + i * 4;
                    buf[o] = (byte)l; buf[o + 1] = (byte)(l >> 8); buf[o + 2] = (byte)r; buf[o + 3] = (byte)(r >> 8);
                }
                Array.Clear(buf, start + fade * 4, len - start - fade * 4);
            }
        }

        void PlayLoop()
        {
            IntPtr mmcss = MmThread.Enter("Pro Audio");
            const int NBUF = 4;
            int hdrSize = Marshal.SizeOf(typeof(WinMM.WAVEHDR));
            int flagsOff = (int)Marshal.OffsetOf(typeof(WinMM.WAVEHDR), "dwFlags");
            IntPtr hwo = IntPtr.Zero;
            IntPtr[] hdrs = new IntPtr[NBUF];
            IntPtr[] datas = new IntPtr[NBUF];
            bool[] queued = new bool[NBUF];
            byte[] tmp = new byte[0];
            int bufBytes = 0;
            int curRate = 0, curDev = int.MinValue;
            IntPtr evt = wake.SafeWaitHandle.DangerousGetHandle();

            try
            {
                while (running)
                {
                    int rate;
                    lock (sync) rate = ringRate;
                    int dev = DeviceId;
                    if (rate != 0 && (rate != curRate || dev != curDev))
                    {
                        CloseOut(ref hwo, hdrs, datas, queued, hdrSize);
                        curRate = rate; curDev = dev;
                        WinMM.WAVEFORMATEX wf = new WinMM.WAVEFORMATEX();
                        wf.wFormatTag = 1; wf.nChannels = 2; wf.nSamplesPerSec = rate;
                        wf.wBitsPerSample = 16; wf.nBlockAlign = 4; wf.nAvgBytesPerSec = rate * 4; wf.cbSize = 0;
                        int mm = WinMM.waveOutOpen(out hwo, new IntPtr(dev), ref wf, evt, IntPtr.Zero, WinMM.CALLBACK_EVENT);
                        if (mm != 0)
                        {
                            hwo = IntPtr.Zero;
                            Error = "Çıkış cihazı açılamadı (kod " + mm + ")";
                        }
                        else
                        {
                            Error = null;
                            bufBytes = Math.Max(4, rate / 100) * 4; // 10 ms
                            tmp = new byte[bufBytes];
                            for (int i = 0; i < NBUF; i++)
                            {
                                datas[i] = Marshal.AllocHGlobal(bufBytes);
                                WinMM.WAVEHDR h = new WinMM.WAVEHDR();
                                h.lpData = datas[i];
                                h.dwBufferLength = bufBytes;
                                hdrs[i] = Marshal.AllocHGlobal(hdrSize);
                                Marshal.StructureToPtr(h, hdrs[i], false);
                                WinMM.waveOutPrepareHeader(hwo, hdrs[i], hdrSize);
                                queued[i] = false;
                            }
                        }
                    }

                    if (hwo == IntPtr.Zero)
                    {
                        wake.WaitOne(250); // henüz ses yok: boşta bekle
                        continue;
                    }

                    for (int i = 0; i < NBUF; i++)
                    {
                        if (!queued[i] || (Marshal.ReadInt32(hdrs[i], flagsOff) & WinMM.WHDR_DONE) != 0)
                        {
                            Fill(tmp, bufBytes);
                            Marshal.Copy(tmp, 0, datas[i], bufBytes);
                            WinMM.waveOutWrite(hwo, hdrs[i], hdrSize);
                            queued[i] = true;
                        }
                    }
                    wake.WaitOne(50); // Windows bir tamponu bitirince uyandırır
                }
            }
            finally
            {
                CloseOut(ref hwo, hdrs, datas, queued, hdrSize);
                MmThread.Leave(mmcss);
            }
        }

        static void CloseOut(ref IntPtr hwo, IntPtr[] hdrs, IntPtr[] datas, bool[] queued, int hdrSize)
        {
            if (hwo != IntPtr.Zero)
            {
                WinMM.waveOutReset(hwo);
                for (int i = 0; i < hdrs.Length; i++)
                    if (hdrs[i] != IntPtr.Zero) WinMM.waveOutUnprepareHeader(hwo, hdrs[i], hdrSize);
                WinMM.waveOutClose(hwo);
                hwo = IntPtr.Zero;
            }
            for (int i = 0; i < hdrs.Length; i++)
            {
                if (hdrs[i] != IntPtr.Zero) { Marshal.FreeHGlobal(hdrs[i]); hdrs[i] = IntPtr.Zero; }
                if (datas[i] != IntPtr.Zero) { Marshal.FreeHGlobal(datas[i]); datas[i] = IntPtr.Zero; }
                queued[i] = false;
            }
        }
    }

    // ================================================================== Uzaktan kontrol
    // Sesi gönderen bilgisayarda çalışır (port + 1). Sadece bu bilgisayarın gönderim hedefi olan
    // bilgisayardan gelen başlat/durdur isteklerini kabul eder.
    class ControlServer
    {
        Socket sock;
        Thread thread;
        volatile bool running;

        public Func<bool> IsSending;
        public Func<byte[]> GetNetReply;           // Ağ sekmesi için durum cevabı (NetScanner.MakeReply)
        public Action<bool, IPEndPoint> OnCommand; // arka plan iş parçacığında çağrılır

        public bool Running { get { return running; } }

        public void Start(int port)
        {
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try { sock.Bind(new IPEndPoint(IPAddress.Any, port)); }
            catch { sock.Close(); throw; }
            Proto.DisableConnReset(sock);
            sock.ReceiveTimeout = 500;
            running = true;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            try { sock.Close(); } catch { }
            if (thread != null) thread.Join(2000);
            thread = null;
        }

        void Loop()
        {
            byte[] d = new byte[512];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (running)
            {
                EndPoint from = any;
                int len;
                try { len = sock.ReceiveFrom(d, ref from); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                catch (Exception) { if (!running) break; continue; }

                IPEndPoint ep = (IPEndPoint)from;
                if (Proto.StartsWith(d, len, Proto.PingQ)) { Send(Proto.PingReply(d, len), ep); }
                else if (Proto.StartsWith(d, len, Proto.CtlQuery)) { SendStatus(ep); }
                else if (Proto.StartsWith(d, len, NetScanner.NetQ) && GetNetReply != null) { Send(GetNetReply(), ep); }
                else if (Proto.StartsWith(d, len, Proto.CtlStart)) { if (OnCommand != null) OnCommand(true, ep); }
                else if (Proto.StartsWith(d, len, Proto.CtlStop)) { if (OnCommand != null) OnCommand(false, ep); }
            }
        }

        void Send(byte[] b, IPEndPoint to)
        {
            try { sock.SendTo(b, to); } catch { }
        }

        public void SendStatus(IPEndPoint to)
        {
            byte[] name = Encoding.UTF8.GetBytes(Environment.MachineName);
            byte[] r = new byte[5 + name.Length];
            Buffer.BlockCopy(Proto.CtlStatus, 0, r, 0, 4);
            r[4] = (byte)(IsSending != null && IsSending() ? 1 : 0);
            Buffer.BlockCopy(name, 0, r, 5, name.Length);
            Send(r, to);
        }

        public void SendDenied(IPEndPoint to, string reason)
        {
            Send(Proto.Concat(Proto.CtlDenied, Encoding.UTF8.GetBytes(reason)), to);
        }
    }

    // Sesi alan bilgisayarda çalışır: diğer bilgisayarın gönderimini sorgular/başlatır/durdurur
    class RemoteClient
    {
        UdpClient udp;
        Thread thread;
        volatile bool running;
        readonly List<string> found = new List<string>();
        volatile bool discovering;

        public volatile IPAddress Current;
        public volatile int Status = -1;     // -1 bilinmiyor, 0 boşta, 1 gönderiyor
        public volatile string Name;
        public volatile int LastReplyTick;
        public volatile string LastError;

        public bool Running { get { return running; } }

        public void Start()
        {
            udp = new UdpClient(0);
            udp.EnableBroadcast = true;
            Proto.DisableConnReset(udp.Client);
            udp.Client.ReceiveTimeout = 500;
            running = true;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            try { udp.Close(); } catch { }
            if (thread != null) thread.Join(2000);
            thread = null;
            Status = -1;
        }

        void Loop()
        {
            while (running)
            {
                IPEndPoint from = null;
                byte[] d;
                try { d = udp.Receive(ref from); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                catch (Exception) { if (!running) break; continue; }

                if (Proto.StartsWith(d, d.Length, Proto.CtlStatus) && d.Length >= 5)
                {
                    string name = Encoding.UTF8.GetString(d, 5, d.Length - 5);
                    if (discovering)
                    {
                        string entry = name + " - " + from.Address;
                        lock (found) if (!found.Contains(entry)) found.Add(entry);
                    }
                    IPAddress cur = Current;
                    if (cur != null && cur.Equals(from.Address))
                    {
                        Status = d[4];
                        Name = name;
                        LastReplyTick = Environment.TickCount;
                        LastError = null;
                    }
                }
                else if (Proto.StartsWith(d, d.Length, Proto.CtlDenied))
                {
                    LastError = Encoding.UTF8.GetString(d, 4, d.Length - 4);
                    LastReplyTick = Environment.TickCount;
                }
            }
        }

        public void Send(byte[] msg, int port)
        {
            IPAddress cur = Current;
            if (cur == null || !running) return;
            try { udp.Send(msg, msg.Length, new IPEndPoint(cur, port)); } catch { }
        }

        public List<string> Discover(int port)
        {
            lock (found) found.Clear();
            discovering = true;
            foreach (IPAddress a in Proto.BroadcastAddresses())
            {
                try { udp.Send(Proto.CtlQuery, Proto.CtlQuery.Length, new IPEndPoint(a, port)); } catch { }
            }
            Thread.Sleep(1500);
            discovering = false;
            lock (found) return new List<string>(found);
        }
    }

    // ================================================================== Ses seviyesi göstergesi
    class LevelMeter : Control
    {
        float l, r;

        public LevelMeter()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        static float ToLevel(int peak)
        {
            if (peak <= 0) return 0f;
            double db = 20.0 * Math.Log10(peak / 32768.0);
            double v = (db + 60.0) / 60.0; // -60 dB .. 0 dB
            return (float)(v < 0 ? 0 : (v > 1 ? 1 : v));
        }

        public void SetPeaks(int pl, int pr)
        {
            float nl = Math.Max(ToLevel(pl), l * 0.8f);
            float nr = Math.Max(ToLevel(pr), r * 0.8f);
            if (nl < 0.01f) nl = 0;
            if (nr < 0.01f) nr = 0;
            if (Math.Abs(nl - l) < 0.005f && Math.Abs(nr - r) < 0.005f) return; // değişmediyse çizme
            l = nl; r = nr;
            Invalidate();
        }

        public void Clear()
        {
            if (l == 0 && r == 0) return;
            l = r = 0;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int w = ClientSize.Width, h = ClientSize.Height;
            g.Clear(Color.FromArgb(45, 45, 50));
            if (w < 4 || h < 4) return;
            int bh = (h - 3) / 2;
            using (LinearGradientBrush b = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.LimeGreen, Color.Red, 0f))
            {
                ColorBlend cb = new ColorBlend(3);
                cb.Colors = new Color[] { Color.FromArgb(40, 200, 90), Color.FromArgb(240, 200, 40), Color.FromArgb(230, 60, 50) };
                cb.Positions = new float[] { 0f, 0.75f, 1f };
                b.InterpolationColors = cb;
                int wl = (int)(l * (w - 2)), wr = (int)(r * (w - 2));
                if (wl > 0) g.FillRectangle(b, 1, 1, wl, bh);
                if (wr > 0) g.FillRectangle(b, 1, 2 + bh, wr, bh);
            }
        }
    }

    // ================================================================== Kısayol kutusu
    // Tıklayıp tuş kombinasyonuna basınca o kombinasyonu kaydeder.
    class HotkeyBox : TextBox
    {
        public const int MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4;
        public int Mods, Vk;
        public event EventHandler Captured;

        public HotkeyBox()
        {
            TabStop = false; // pencere açılınca odak buraya düşüp kısayolları askıya almasın
            ReadOnly = true;
            BackColor = SystemColors.Window;
            ShortcutsEnabled = false;
            TextAlign = HorizontalAlignment.Center;
            Cursor = Cursors.Hand;
        }

        public void SetKey(int mods, int vk) { Mods = mods; Vk = vk; Text = Describe(mods, vk); }

        protected override void OnEnter(EventArgs e) { base.OnEnter(e); Text = "Tuşlara bas..."; }
        protected override void OnLeave(EventArgs e) { base.OnLeave(e); Text = Describe(Mods, Vk); }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            Keys m = keyData & Keys.Modifiers;
            if (k == Keys.Tab && m == Keys.None) return base.ProcessCmdKey(ref msg, keyData); // Tab: sonraki kutuya geç
            int mods = ((m & Keys.Alt) != 0 ? MOD_ALT : 0) | ((m & Keys.Control) != 0 ? MOD_CONTROL : 0) | ((m & Keys.Shift) != 0 ? MOD_SHIFT : 0);

            if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin || k == Keys.None)
            {
                Text = mods == 0 ? "Tuşlara bas..." : Describe(mods, 0) + "...";
                return true;
            }
            bool alone = (k >= Keys.F1 && k <= Keys.F24) || k == Keys.Pause || k == Keys.Scroll ||
                         k == Keys.VolumeMute || k == Keys.VolumeUp || k == Keys.VolumeDown ||
                         k == Keys.MediaPlayPause || k == Keys.MediaNextTrack || k == Keys.MediaPreviousTrack || k == Keys.MediaStop;
            if (mods == 0 && !alone)
            {
                Text = "Ctrl, Alt veya Shift ile birlikte bas";
                return true;
            }
            Mods = mods;
            Vk = (int)k;
            Text = Describe(Mods, Vk);
            if (Captured != null) Captured(this, EventArgs.Empty);
            return true;
        }

        public static string Describe(int mods, int vk)
        {
            StringBuilder sb = new StringBuilder();
            if ((mods & MOD_CONTROL) != 0) sb.Append("Ctrl+");
            if ((mods & MOD_ALT) != 0) sb.Append("Alt+");
            if ((mods & MOD_SHIFT) != 0) sb.Append("Shift+");
            if (vk == 0) return sb.Length > 0 ? sb.ToString(0, sb.Length - 1) : "(yok)";
            sb.Append(KeyName((Keys)vk));
            return sb.ToString();
        }

        static string KeyName(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return ((int)(k - Keys.D0)).ToString();
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return "Num " + (int)(k - Keys.NumPad0);
            switch (k)
            {
                case Keys.Up: return "↑";
                case Keys.Down: return "↓";
                case Keys.Left: return "←";
                case Keys.Right: return "→";
                case Keys.PageUp: return "PgUp";
                case Keys.PageDown: return "PgDn";
                case Keys.Oemplus: return "+";
                case Keys.OemMinus: return "-";
                case Keys.Add: return "Num +";
                case Keys.Subtract: return "Num -";
                case Keys.Multiply: return "Num *";
                case Keys.Divide: return "Num /";
                case Keys.Oemcomma: return ",";
                case Keys.OemPeriod: return ".";
                case Keys.Space: return "Boşluk";
                case Keys.Return: return "Enter";
                case Keys.Back: return "Backspace";
                case Keys.Escape: return "Esc";
                case Keys.Scroll: return "Scroll Lock";
                case Keys.VolumeMute: return "Sessiz tuşu";
                case Keys.VolumeUp: return "Ses+ tuşu";
                case Keys.VolumeDown: return "Ses- tuşu";
                case Keys.MediaPlayPause: return "Oynat/Duraklat";
            }
            return k.ToString();
        }
    }

    // ================================================================== Ekran göstergesi
    // Tüm pencerelerin üstünde, tıklamaları engellemeyen, kısa süre görünüp kaybolan ses kutusu.
    class Osd : Form
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, int flags);

        readonly System.Windows.Forms.Timer fadeTimer = new System.Windows.Forms.Timer();
        readonly float s;
        int percent; bool muted; string label = "";
        int hideAt;
        public int Position; // 0 alt orta, 1 üst orta, 2 sağ üst, 3 sol üst

        public Osd()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.FromArgb(28, 28, 34);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            using (Graphics g = CreateGraphics()) s = g.DpiX / 96f;
            Size = new Size((int)(290 * s), (int)(64 * s));
            using (GraphicsPath p = RoundRect(new RectangleF(0, 0, Width, Height), 14 * s)) Region = new Region(p);
            fadeTimer.Interval = 40;
            fadeTimer.Tick += delegate
            {
                if (Environment.TickCount - hideAt < 0) return;
                double o = Opacity - 0.12;
                if (o <= 0.05) { fadeTimer.Stop(); Hide(); Opacity = 0.93; }
                else Opacity = o;
            };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // araç penceresi + en üstte + odak almaz + tıklamalar arkadaki pencereye geçer
                cp.ExStyle |= 0x80 | 0x8 | 0x08000000 | 0x20;
                return cp;
            }
        }

        static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            GraphicsPath p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // text: kutuda yazacak metin (ör. "Uzak ses %80", "Uzak ses kapalı")
        public void ShowValue(int pct, bool isMuted, string text)
        {
            percent = pct;
            muted = isMuted;
            label = text ?? "";
            IntPtr fg = GetForegroundWindow();
            Screen sc = fg != IntPtr.Zero ? Screen.FromHandle(fg) : Screen.PrimaryScreen; // oyunun açık olduğu ekran
            Rectangle b = sc.Bounds;
            int x, y;
            switch (Position)
            {
                case 1: x = b.Left + (b.Width - Width) / 2; y = b.Top + (int)(60 * s); break;
                case 2: x = b.Right - Width - (int)(40 * s); y = b.Top + (int)(40 * s); break;
                case 3: x = b.Left + (int)(40 * s); y = b.Top + (int)(40 * s); break;
                default: x = b.Left + (b.Width - Width) / 2; y = b.Bottom - Height - (int)(110 * s); break;
            }
            Opacity = 0.93;
            Location = new Point(x, y);
            if (!Visible) Show();
            // HWND_TOPMOST, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW
            SetWindowPos(Handle, new IntPtr(-1), x, y, 0, 0, 0x0001 | 0x0010 | 0x0040);
            Invalidate();
            hideAt = Environment.TickCount + 1400;
            fadeTimer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(BackColor);

            // Hoparlör simgesi
            float ox = 16 * s, oy = 16 * s, u = s;
            PointF[] spk = {
                new PointF(ox + 2 * u, oy + 11 * u), new PointF(ox + 9 * u, oy + 11 * u), new PointF(ox + 17 * u, oy + 4 * u),
                new PointF(ox + 17 * u, oy + 28 * u), new PointF(ox + 9 * u, oy + 21 * u), new PointF(ox + 2 * u, oy + 21 * u) };
            Color accent = muted ? Color.FromArgb(235, 80, 70) : Color.White;
            using (Brush wb = new SolidBrush(Color.White)) g.FillPolygon(wb, spk);
            using (Pen pen = new Pen(accent, 2.6f * s))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                if (muted)
                {
                    g.DrawLine(pen, ox + 21 * u, oy + 11 * u, ox + 30 * u, oy + 21 * u);
                    g.DrawLine(pen, ox + 30 * u, oy + 11 * u, ox + 21 * u, oy + 21 * u);
                }
                else
                {
                    float cx = ox + 17 * u, cy = oy + 16 * u;
                    if (percent > 0) g.DrawArc(pen, cx - 6 * u, cy - 6 * u, 12 * u, 12 * u, -50, 100);
                    if (percent > 50) g.DrawArc(pen, cx - 11 * u, cy - 11 * u, 22 * u, 22 * u, -50, 100);
                }
            }

            // Yazı
            string txt = label;
            using (Font f = new Font("Segoe UI Semibold", 14f, FontStyle.Bold))
            using (Brush tb = new SolidBrush(accent))
                g.DrawString(txt, f, tb, 60 * s, 6 * s);

            // Çubuk (0-200; ortadaki çizgi %100)
            RectangleF bar = new RectangleF(62 * s, 42 * s, Width - 84 * s, 6 * s);
            using (Brush bg = new SolidBrush(Color.FromArgb(70, 70, 80))) g.FillRectangle(bg, bar);
            float fill = Math.Max(0f, Math.Min(1f, percent / 200f));
            if (fill > 0)
                using (Brush fb = new SolidBrush(muted ? Color.FromArgb(110, 110, 120) : Color.FromArgb(70, 170, 255)))
                    g.FillRectangle(fb, bar.X, bar.Y, bar.Width * fill, bar.Height);
            using (Pen mid = new Pen(Color.FromArgb(160, 255, 255, 255), 1f))
                g.DrawLine(mid, bar.X + bar.Width / 2, bar.Y - 2 * s, bar.X + bar.Width / 2, bar.Bottom + 2 * s);
        }
    }

    // ================================================================== Ayarlar
    class Settings
    {
        readonly Dictionary<string, string> values = new Dictionary<string, string>();
        readonly string path;

        public Settings()
        {
            path = SesMerkezi.SafeFile.BridgePath;
            foreach (string line in SesMerkezi.SafeFile.ReadLines(path))
            {
                int i = line.IndexOf('=');
                if (i > 0) values[line.Substring(0, i)] = line.Substring(i + 1);
            }
        }

        public string Get(string k, string def) { string v; return values.TryGetValue(k, out v) ? v : def; }
        public int GetInt(string k, int def) { int v; return int.TryParse(Get(k, ""), out v) ? v : def; }
        public bool GetBool(string k, bool def) { string v = Get(k, null); return v == null ? def : v == "1"; }
        public void Set(string k, string v) { values[k] = v ?? ""; }
        public void Set(string k, int v) { values[k] = v.ToString(); }
        public void Set(string k, bool v) { values[k] = v ? "1" : "0"; }

        public void Save()
        {
            try
            {
                List<string> lines = new List<string>();
                foreach (KeyValuePair<string, string> kv in values) lines.Add(kv.Key + "=" + kv.Value.Replace("\r", "").Replace("\n", ""));
                SesMerkezi.SafeFile.WriteLines(path, lines, true);
            }
            catch { }
        }
    }

    class AppItem
    {
        public string Name, Text;
        public AppItem(string name, string text) { Name = name; Text = text; }
        public override string ToString() { return Text; }
    }

    // ================================================================== Arayüz
    class MainForm : Form
    {
        readonly AudioSender sender = new AudioSender();
        readonly AudioReceiver receiver = new AudioReceiver();
        readonly ControlServer control = new ControlServer();
        readonly RemoteClient remote = new RemoteClient();
        readonly Settings settings = new Settings();
        readonly MicMuter.MicEngine mic;
        readonly bool appCaptureSupported = OsInfo.ProcessLoopbackSupported;
        bool loading = true;
        bool reallyExit;
        bool capturing;          // bir kısayol kutusuna tuş yazılıyor (global kısayollar geçici kapalı)
        bool closeHintShown;
        bool hotkeyMigrated;     // eski Ses Köprüsü kısayolu mikrofonunkiyle çakıştığı için değiştirildi
        string wantedTab;        // son açık kalan sekmenin adı

        TabControl tabs;
        TabPage tabMic, tabSend, tabRecv, tabSet;
        MicMuter.MicSettingsPanel micPanel;
        MicLinkPanel micLink;    // "Mik Aktar" sekmesi (MikAktar.cs)
        // Gönder
        ComboBox cbTarget; Button btnFind; NumericUpDown numSendPort; Button btnTest; CheckBox chkAutoSend; Button btnSend; Label lblSendStatus;
        RadioButton rbAll, rbApp; ComboBox cbApp; Button btnApps; LevelMeter meterSend;
        // Al
        Label lblMyIp; ComboBox cbDevice; Button btnRefresh; TrackBar tbVolume; Label lblVol; TrackBar tbLatency; Label lblLat;
        NumericUpDown numRecvPort; CheckBox chkAutoRecv; Button btnRecv; Label lblRecvStatus; LevelMeter meterRecv;
        Panel pnlRemote; ComboBox cbRemote; Button btnRemoteFind, btnRemoteToggle; Label lblRemote;
        // Ayarlar
        CheckBox chkHotkey, chkRemote, chkAutoLat, chkFec, chkMeter, chkRes, chkWinStart, chkMic;
        Label lblHotkeyState, lblRemoteState, lblFirewall; Button btnFirewall;
        HotkeyBox hkMute, hkUp, hkDown; CheckBox chkOsd; ComboBox cbOsdPos;
        readonly Osd osd = new Osd();
        Label lblRes;

        NotifyIcon tray;   // Ses Merkezi'nin tek tepsi simgesi (mikrofon motoruna ait)
        ToolStripMenuItem miRecv, miSend, miRemote, miMute, miMicLink;
        long trayLastBytes;

        System.Windows.Forms.Timer timer, meterTimer;
        long lastBytes; int lastTick;
        int lastRemotePoll, lastResTick;
        TimeSpan lastCpu; Process selfProc;

        bool hotkeysRegistered;
        const int HK_MUTE = 1, HK_UP = 2, HK_DOWN = 3, HK_INPUT = 4, HK_EDGE = 5;

        // Kenardan geçiş
        CheckBox chkEdge;
        ComboBox cbEdgeDir;
        HotkeyBox hkEdge;
        System.Windows.Forms.Timer edgeTimer;
        int edgeCooldownTick;

        // Klavye/fare paylaşımı
        InputCapture capture;                          // bu bilgisayarın klavye/faresi diğerine geçerken
        readonly InputServer inputServer = new InputServer(); // diğer bilgisayarın klavye/faresini kabul eder
        TabPage tabInput;
        CheckBox chkInput, chkClip;
        HotkeyBox hkInput;
        Label lblInputState;
        Button btnInputNow;
        ToolStripMenuItem miInput;

        // Dosya aktarımı
        readonly FileTransfer files = new FileTransfer();
        FileDownload curDownload;
        int lastShownPct;
        CheckBox chkFiles;
        NumericUpDown numFileLimit, numFileAsk;
        ToolStripMenuItem miCancelFile;
        System.Windows.Forms.Timer fileTimer;

        // Ağ sekmesi
        volatile int netFlags;              // diğer bilgisayarlara bildirilen durum (NetFlags)
        volatile int netRecvPort, netSendPort;
        bool remoteControlled;              // şu an diğer bilgisayarın klavye/faresi bu bilgisayarda
        bool rdpEnabled;
        int rdpCheckTick;
        TabPage tabNet;
        ListView lvNet;
        Label lblNetState, lblNetDetail;
        Button btnScan, btnRdp, btnSetTarget, btnSetRemote;
        List<NetDevice> netDevices = new List<NetDevice>();
        bool scanning, netRefreshing, netScannedOnce;
        System.Windows.Forms.Timer netTimer;

        // Yardım sekmesi
        TabPage tabHelp;
        Label lblFwState, lblRdpState, lblStartState, lblHelpInfo;
        Button btnFwSetup, btnRdpSetup, btnStartSetup;
        bool fwChecking, fwWarned;

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "SesMerkezi";

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, int modifiers, int vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

        public MainForm(MicMuter.MicEngine mic)
        {
            this.mic = mic;
            tray = mic.Tray;
            Text = "Ses Merkezi";
            Font = new Font("Segoe UI", 9f);
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(480, 534);
            Icon = LoadAppIcon(0);

            tabs = new TabControl();
            tabs.SetBounds(8, 8, 464, 494);
            Controls.Add(tabs);

            BuildMicTab();
            BuildSendTab();
            BuildRecvTab();
            BuildMicLinkTab();
            BuildInputTab();
            BuildNetTab();
            BuildSettingsTab();
            BuildHelpTab();

            lblRes = new Label();
            lblRes.SetBounds(12, 508, 456, 20);
            lblRes.ForeColor = SystemColors.GrayText;
            Controls.Add(lblRes);

            BuildBridgeMenu();

            WireInputServer();
            control.IsSending = delegate { return sender.Running; };
            control.GetNetReply = delegate { return NetScanner.MakeReply(netFlags, netRecvPort, netSendPort); };
            control.OnCommand = delegate(bool start, IPEndPoint from)
            {
                try { BeginInvoke((MethodInvoker)delegate { HandleRemoteCommand(start, from); }); } catch { }
            };

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 300;
            timer.Tick += delegate { UpdateStatus(); };
            timer.Start();

            meterTimer = new System.Windows.Forms.Timer();
            meterTimer.Interval = 50;
            meterTimer.Tick += delegate { UpdateMeters(); };

            selfProc = Process.GetCurrentProcess();
            lastCpu = selfProc.TotalProcessorTime;
            lastResTick = Environment.TickCount;

            LoadSettings();
            loading = false;

            tabs.SelectedIndexChanged += delegate { UpdateMeterTimer(); if (!loading) SaveSettings(); };
            Resize += delegate { if (WindowState == FormWindowState.Minimized) HideToTray(); };
            // Pencereden çıkınca kısayol yazma modu kalmasın; geri dönünce kutu hâlâ seçiliyse devam etsin
            Deactivate += delegate { EndCapture(); };
            Activated += delegate
            {
                Control ac = ActiveControl;
                if (ac is HotkeyBox || ac is MicMuter.HotkeyBox || ac is MicMuter.SingleKeyBox) BeginCapture();
            };
        }

        // Ana program, pencere henüz gösterilmeden çağırır: kısayollar, uzaktan kontrol ve
        // otomatik dinleme pencere hiç açılmasa da (tepsiden başlatılınca) çalışsın.
        public void Initialize()
        {
            if (!IsHandleCreated) CreateHandle();
            // Bir günden eski, yapıştırılmamış gelen dosyaları temizle
            ThreadPool.QueueUserWorkItem(delegate { FileTransfer.DeleteOld(FileTransfer.IncomingRoot, TimeSpan.FromDays(1)); });
            ApplyMicMode();
            RefreshHelpChecks(); // güvenlik duvarı izni eksikse uyarır
            foreach (TabPage tp in tabs.TabPages)
                if (tp.Text == wantedTab) { tabs.SelectedTab = tp; break; }
            ApplyFeatures();
            if (chkAutoSend.Checked) { tabs.SelectedTab = tabSend; AutoStartSend(); }
            if (chkAutoRecv.Checked) { tabs.SelectedTab = tabRecv; StartReceive(); }
            if (hotkeyMigrated)
            {
                SaveSettings();
                tray.ShowBalloonTip(6000, "Ses Merkezi",
                    "Ses Köprüsü'nün kapat/aç kısayolu mikrofon kısayoluyla aynıydı; " + MuteKeyText +
                    " olarak değiştirildi. Ayarlar sekmesinden değiştirebilirsin.", ToolTipIcon.Info);
            }
            UpdateTrayOnly();
        }

        // Mikrofon özellikleri kapalıysa (sadece köprü modu) Mikrofon sekmesi gizlenir.
        void ApplyMicMode()
        {
            bool on = mic.MicEnabled;
            bool present = tabs.TabPages.Contains(tabMic);
            if (on && !present) tabs.TabPages.Insert(0, tabMic);
            else if (!on && present) tabs.TabPages.Remove(tabMic);
            UpdateMeterTimer();
        }

        // Tepsiden (pencere açılmadan) başlatılınca.
        public void StartHidden()
        {
            timer.Interval = 2000;
        }

        // Tepsi menüsündeki "Çıkış".
        public void ExitApp()
        {
            reallyExit = true;
            Close();
        }

        // ------------------------------------------------------------ Kısayol yazma modu
        // Bir kısayol kutusuna tuş yazılırken hem mikrofon hem köprü kısayolları geçici kapatılır;
        // aksi halde basılan kombinasyonu Windows yakalar ve kutuya ulaşmaz.
        void BeginCapture()
        {
            capturing = true;
            UnregisterHotkeys();
            mic.SuspendHotkeys();
        }

        void EndCapture()
        {
            if (!capturing) return;
            capturing = false;
            if (chkHotkey.Checked) RegisterHotkeys();
            mic.ResumeHotkeys();
        }

        // ------------------------------------------------------------ Yardımcılar
        static Label MakeLabel(Control parent, string text, int x, int y, int w, int h)
        {
            Label l = new Label();
            l.Text = text;
            l.SetBounds(x, y, w, h);
            parent.Controls.Add(l);
            return l;
        }

        static CheckBox MakeCheck(Control parent, string text, int x, int y, int w, int h)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.SetBounds(x, y, w, h);
            c.CheckAlign = ContentAlignment.TopLeft;
            c.TextAlign = ContentAlignment.TopLeft;
            parent.Controls.Add(c);
            return c;
        }

        static Button MakeButton(Control parent, string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, h);
            parent.Controls.Add(b);
            return b;
        }

        void LoadHotkey(HotkeyBox hb, string key, int defMods, int defVk)
        {
            int mods = defMods, vk = defVk;
            string[] parts = settings.Get(key, "").Split(',');
            int a, b;
            if (parts.Length == 2 && int.TryParse(parts[0], out a) && int.TryParse(parts[1], out b) && b > 0) { mods = a; vk = b; }
            hb.SetKey(mods, vk);
        }

        // Fare tekerleği sayıyı değiştirmesin (yanlışlıkla port değişmesin); yalnızca elle yazınca değişir.
        static void NoWheel(NumericUpDown n)
        {
            n.MouseWheel += delegate(object o, MouseEventArgs e)
            {
                HandledMouseEventArgs h = e as HandledMouseEventArgs;
                if (h != null) h.Handled = true;
            };
        }

        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }
        static int FixOldPort(int p) { return p == 50505 ? Proto.DefaultPort : p; }

        static string SocketErrorText(Exception ex, int port)
        {
            SocketException se = ex as SocketException;
            if (se != null && se.ErrorCode == 10013)
                return port + " numaralı port Windows tarafından engellenmiş ya da ayrılmış. " +
                    "Port numarasını değiştir ve diğer bilgisayarda da aynı numarayı yaz.";
            if (se != null && se.ErrorCode == 10048)
                return port + " numaralı portu başka bir program kullanıyor (program iki kez açık olabilir).";
            return ex.Message;
        }

        // Program simgesi exe'nin içine gömülü (Derle.bat ekler)
        public static Icon LoadAppIcon(int size)
        {
            try
            {
                using (Stream st = typeof(MainForm).Assembly.GetManifestResourceStream("SesKoprusu.ico"))
                {
                    if (st != null) return size > 0 ? new Icon(st, size, size) : new Icon(st);
                }
            }
            catch { }
            return SystemIcons.Application;
        }

        // ------------------------------------------------------------ Gönder sekmesi
        void BuildSendTab()
        {
            TabPage p = new TabPage("Gönder");
            tabs.TabPages.Add(p);
            tabSend = p;

            MakeLabel(p, "Sesin gideceği bilgisayar (IP adresi veya listeden seç):", 12, 12, 430, 20);
            cbTarget = new ComboBox();
            cbTarget.SetBounds(12, 34, 300, 24);
            p.Controls.Add(cbTarget);
            btnFind = MakeButton(p, "Ağda Bul", 322, 32, 118, 28);
            btnFind.Click += delegate { FindReceivers(); };

            MakeLabel(p, "Port:", 12, 73, 40, 20);
            numSendPort = new NumericUpDown();
            numSendPort.Minimum = 1024; numSendPort.Maximum = 65534; numSendPort.Value = Proto.DefaultPort;
            numSendPort.SetBounds(56, 70, 80, 24);
            numSendPort.ValueChanged += delegate { if (!loading) ApplyFeatures(); };
            NoWheel(numSendPort);
            p.Controls.Add(numSendPort);
            btnTest = MakeButton(p, "Bağlantıyı Test Et", 280, 67, 160, 28);
            btnTest.Click += delegate { TestConnection(); };

            rbAll = new RadioButton();
            rbAll.Text = "Tüm sistem sesini gönder";
            rbAll.SetBounds(12, 104, 420, 22);
            rbAll.Checked = true;
            p.Controls.Add(rbAll);

            rbApp = new RadioButton();
            rbApp.Text = appCaptureSupported ? "Sadece şu programın sesi:" : "Sadece bir programın sesi (Windows 10 2004+ gerekir)";
            rbApp.SetBounds(12, 130, appCaptureSupported ? 180 : 420, 22);
            rbApp.Enabled = appCaptureSupported;
            p.Controls.Add(rbApp);

            cbApp = new ComboBox();
            cbApp.DropDownStyle = ComboBoxStyle.DropDownList;
            cbApp.SetBounds(194, 129, 170, 24);
            cbApp.Visible = appCaptureSupported;
            p.Controls.Add(cbApp);
            btnApps = MakeButton(p, "Yenile", 370, 127, 70, 28);
            btnApps.Visible = appCaptureSupported;
            btnApps.Click += delegate { FillApps(SelectedAppName()); };
            rbApp.CheckedChanged += delegate
            {
                cbApp.Enabled = rbApp.Checked;
                if (rbApp.Checked && cbApp.Items.Count == 0) FillApps(null);
                if (!loading) SaveSettings();
            };
            cbApp.SelectedIndexChanged += delegate { if (!loading) SaveSettings(); };
            cbApp.Enabled = false;

            chkAutoSend = new CheckBox();
            chkAutoSend.Text = "Program açılınca göndermeye otomatik başla";
            chkAutoSend.SetBounds(12, 160, 430, 24);
            chkAutoSend.CheckedChanged += delegate
            {
                if (!chkAutoSend.Checked) CancelAutoSend();
                if (!loading) SaveSettings();
            };
            p.Controls.Add(chkAutoSend);

            btnSend = MakeButton(p, "Göndermeyi Başlat", 12, 188, 428, 42);
            btnSend.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            btnSend.Click += delegate { if (sender.Running) StopSend(); else StartSend(); };

            meterSend = new LevelMeter();
            meterSend.SetBounds(12, 240, 428, 14);
            p.Controls.Add(meterSend);

            lblSendStatus = MakeLabel(p, "Durum: Kapalı", 12, 262, 428, 64);

            Label info = MakeLabel(p, "Diğer bilgisayarda bu programı açıp \"Al\" sekmesinde \"Dinlemeyi Başlat\"a basmayı unutma.",
                12, 332, 428, 36);
            info.ForeColor = SystemColors.GrayText;
        }

        string SelectedAppName()
        {
            AppItem it = cbApp.SelectedItem as AppItem;
            return it != null ? it.Name : null;
        }

        void FillApps(string select)
        {
            bool wasLoading = loading;
            loading = true;
            cbApp.Items.Clear();
            List<AppItem> items = new List<AppItem>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int self = selfProc != null ? selfProc.Id : -1;
            foreach (Process pr in Process.GetProcesses())
            {
                try
                {
                    if (pr.Id != self && pr.MainWindowHandle != IntPtr.Zero && !seen.Contains(pr.ProcessName))
                    {
                        seen.Add(pr.ProcessName);
                        string title = pr.MainWindowTitle;
                        if (title.Length > 35) title = title.Substring(0, 35) + "…";
                        items.Add(new AppItem(pr.ProcessName, pr.ProcessName + (title.Length > 0 ? " - " + title : "")));
                    }
                }
                catch { }
                finally { pr.Dispose(); }
            }
            items.Sort(delegate(AppItem a, AppItem b) { return string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase); });
            if (!string.IsNullOrEmpty(select) && !seen.Contains(select))
                items.Insert(0, new AppItem(select, select + " (şu an kapalı)"));
            foreach (AppItem it in items) cbApp.Items.Add(it);
            for (int i = 0; i < cbApp.Items.Count; i++)
                if (string.Equals(((AppItem)cbApp.Items[i]).Name, select, StringComparison.OrdinalIgnoreCase)) { cbApp.SelectedIndex = i; break; }
            if (cbApp.SelectedIndex < 0 && cbApp.Items.Count > 0) cbApp.SelectedIndex = 0;
            loading = wasLoading;
        }

        // ------------------------------------------------------------ Al sekmesi
        void BuildRecvTab()
        {
            TabPage p = new TabPage("Al");
            tabs.TabPages.Add(p);
            tabRecv = p;

            lblMyIp = MakeLabel(p, "", 12, 10, 428, 36);

            MakeLabel(p, "Çıkış cihazı:", 12, 53, 95, 20);
            cbDevice = new ComboBox();
            cbDevice.DropDownStyle = ComboBoxStyle.DropDownList;
            cbDevice.SetBounds(110, 50, 250, 24);
            cbDevice.SelectedIndexChanged += delegate
            {
                if (cbDevice.SelectedIndex < 0) return;
                receiver.DeviceId = cbDevice.SelectedIndex - 1;
                if (!loading) SaveSettings();
            };
            p.Controls.Add(cbDevice);
            btnRefresh = MakeButton(p, "Yenile", 368, 48, 72, 28);
            btnRefresh.Click += delegate { FillDevices(cbDevice.SelectedIndex > 0 ? (string)cbDevice.SelectedItem : null); };

            MakeLabel(p, "Ses düzeyi:", 12, 90, 95, 20);
            tbVolume = new TrackBar();
            tbVolume.AutoSize = false;
            tbVolume.Minimum = 0; tbVolume.Maximum = 200; tbVolume.Value = 100;
            tbVolume.TickFrequency = 25; tbVolume.SmallChange = 5; tbVolume.LargeChange = 25;
            tbVolume.SetBounds(104, 84, 260, 32);
            tbVolume.ValueChanged += delegate
            {
                receiver.Volume = tbVolume.Value;
                lblVol.Text = "%" + tbVolume.Value;
                if (!loading) SaveSettings();
            };
            p.Controls.Add(tbVolume);
            lblVol = MakeLabel(p, "%100", 370, 90, 70, 20);

            MakeLabel(p, "Gecikme:", 12, 126, 95, 20);
            tbLatency = new TrackBar();
            tbLatency.AutoSize = false;
            tbLatency.Minimum = 2; tbLatency.Maximum = 30; tbLatency.Value = 5; // x10 ms
            tbLatency.TickFrequency = 2; tbLatency.SmallChange = 1; tbLatency.LargeChange = 5;
            tbLatency.SetBounds(104, 120, 260, 32);
            tbLatency.ValueChanged += delegate
            {
                if (!chkAutoLat.Checked) receiver.TargetMs = tbLatency.Value * 10;
                UpdateLatencyLabel();
                if (!loading) SaveSettings();
            };
            p.Controls.Add(tbLatency);
            lblLat = MakeLabel(p, "50 ms", 370, 126, 70, 20);

            MakeLabel(p, "Port:", 12, 163, 95, 20);
            numRecvPort = new NumericUpDown();
            numRecvPort.Minimum = 1024; numRecvPort.Maximum = 65534; numRecvPort.Value = Proto.DefaultPort;
            numRecvPort.SetBounds(110, 160, 80, 24);
            numRecvPort.ValueChanged += delegate { if (!loading) micLink.Apply(); };
            NoWheel(numRecvPort);
            p.Controls.Add(numRecvPort);

            chkAutoRecv = new CheckBox();
            chkAutoRecv.Text = "Program açılınca dinlemeye otomatik başla";
            chkAutoRecv.SetBounds(12, 190, 430, 24);
            chkAutoRecv.CheckedChanged += delegate { if (!loading) SaveSettings(); };
            p.Controls.Add(chkAutoRecv);

            btnRecv = MakeButton(p, "Dinlemeyi Başlat", 12, 218, 428, 42);
            btnRecv.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            btnRecv.Click += delegate { if (receiver.Running) StopReceive(); else StartReceive(); };

            meterRecv = new LevelMeter();
            meterRecv.SetBounds(12, 268, 428, 14);
            p.Controls.Add(meterRecv);

            lblRecvStatus = MakeLabel(p, "Durum: Kapalı", 12, 288, 428, 46);

            // Uzaktan kontrol paneli
            pnlRemote = new Panel();
            pnlRemote.SetBounds(0, 336, 456, 66);
            p.Controls.Add(pnlRemote);
            MakeLabel(pnlRemote, "Sesi gönderen PC:", 12, 7, 110, 20);
            cbRemote = new ComboBox();
            cbRemote.SetBounds(124, 4, 150, 24);
            cbRemote.TextChanged += delegate { remoteDirty = true; if (!loading) SaveSettings(); };
            pnlRemote.Controls.Add(cbRemote);
            btnRemoteFind = MakeButton(pnlRemote, "Bul", 280, 2, 50, 28);
            btnRemoteFind.Click += delegate { FindRemotes(); };
            btnRemoteToggle = MakeButton(pnlRemote, "Gönderimi Başlat", 336, 2, 104, 28);
            btnRemoteToggle.Click += delegate { ToggleRemote(); };
            lblRemote = MakeLabel(pnlRemote, "", 12, 36, 428, 28);
            lblRemote.ForeColor = SystemColors.GrayText;

            RefreshMyIp();
        }

        void RefreshMyIp()
        {
            List<string> ips = new List<string>();
            foreach (IPAddress a in Proto.LocalIPv4()) ips.Add(a.ToString());
            lblMyIp.Text = "Bu bilgisayar: " + Environment.MachineName + "   IP: " +
                (ips.Count > 0 ? string.Join(", ", ips.ToArray()) : "bulunamadı");
        }

        void FillDevices(string selectName)
        {
            bool wasLoading = loading;
            loading = true;
            cbDevice.Items.Clear();
            cbDevice.Items.Add("Windows varsayılan cihazı");
            foreach (string n in WinMM.OutputDeviceNames()) cbDevice.Items.Add(n);
            int idx = 0;
            if (!string.IsNullOrEmpty(selectName))
            {
                int f = cbDevice.Items.IndexOf(selectName);
                if (f > 0) idx = f;
            }
            cbDevice.SelectedIndex = idx;
            receiver.DeviceId = idx - 1;
            loading = wasLoading;
        }

        void UpdateLatencyLabel()
        {
            lblLat.Text = chkAutoLat.Checked ? "Oto: " + receiver.TargetMs + " ms" : (tbLatency.Value * 10) + " ms";
        }

        // ------------------------------------------------------------ Ayarlar sekmesi
        void BuildSettingsTab()
        {
            TabPage p = new TabPage("Ayarlar");
            tabs.TabPages.Add(p);
            tabSet = p;

            int y = 10;
            chkHotkey = MakeCheck(p, "Kısayol tuşları (oyun içindeyken de çalışır). Değiştirmek için kutuya tıklayıp yeni tuşlara bas.", 12, y, 430, 34);
            y += 36;
            MakeLabel(p, "Kapat/Aç:", 30, y + 3, 68, 20);
            hkMute = new HotkeyBox(); hkMute.SetBounds(100, y, 124, 24); p.Controls.Add(hkMute);
            MakeLabel(p, "Ses artır:", 238, y + 3, 66, 20);
            hkUp = new HotkeyBox(); hkUp.SetBounds(306, y, 124, 24); p.Controls.Add(hkUp);
            y += 30;
            MakeLabel(p, "Ses azalt:", 30, y + 3, 68, 20);
            hkDown = new HotkeyBox(); hkDown.SetBounds(100, y, 124, 24); p.Controls.Add(hkDown);
            lblHotkeyState = MakeLabel(p, "", 238, y - 2, 204, 30);
            lblHotkeyState.ForeColor = Color.Firebrick;
            y += 32;
            chkOsd = MakeCheck(p, "Ses değişince ekranda göster:", 30, y + 2, 200, 22);
            cbOsdPos = new ComboBox();
            cbOsdPos.DropDownStyle = ComboBoxStyle.DropDownList;
            cbOsdPos.Items.AddRange(new object[] { "Alt orta", "Üst orta", "Sağ üst", "Sol üst" });
            cbOsdPos.SetBounds(238, y, 120, 24);
            p.Controls.Add(cbOsdPos);
            Button btnOsdTest = MakeButton(p, "Dene", 364, y - 1, 66, 27);
            btnOsdTest.Click += delegate { osd.Position = cbOsdPos.SelectedIndex; osd.ShowValue(tbVolume.Value, IsMuted, OsdText(false)); };
            y += 38;

            foreach (HotkeyBox hb in new HotkeyBox[] { hkMute, hkUp, hkDown })
            {
                hb.Enter += delegate { BeginCapture(); };   // yazarken mevcut kısayollar araya girmesin
                hb.Leave += delegate { EndCapture(); };
                hb.Captured += delegate { if (!loading) SaveSettings(); };
            }
            cbOsdPos.SelectedIndexChanged += delegate { osd.Position = cbOsdPos.SelectedIndex; if (!loading) SaveSettings(); };
            chkRemote = MakeCheck(p, "Uzaktan kontrol: sesi alan bilgisayar, bu bilgisayarın gönderimini başlatıp durdurabilsin (ve tersi)", 12, y, 430, 34);
            lblRemoteState = MakeLabel(p, "", 30, y + 34, 410, 16);
            lblRemoteState.ForeColor = Color.Firebrick;
            y += 54;
            chkAutoLat = MakeCheck(p, "Otomatik gecikme ayarı (ağ takıldıkça tamponu büyütür, sorun yoksa küçültür)", 12, y, 430, 34);
            y += 40;
            chkFec = MakeCheck(p, "Paket kaybı koruması (Wi-Fi için önerilir; ağ trafiğini ~3 Mbit/s'ye çıkarır). İki tarafta da güncel sürüm olmalı.", 12, y, 430, 34);
            y += 40;
            chkMeter = MakeCheck(p, "Ses seviyesi göstergesi (sadece pencere açıkken çalışır)", 12, y, 430, 22);
            y += 28;
            chkRes = MakeCheck(p, "Programın işlemci ve bellek kullanımını alt satırda göster", 12, y, 430, 22);
            y += 28;
            chkWinStart = MakeCheck(p, "Windows açılınca başlat (sistem tepsisinde, küçültülmüş)", 12, y, 430, 22);
            y += 28;
            chkMic = MakeCheck(p, "Mikrofon özelliklerini kullan (kısayolla susturma, Bas-Konuş, sağırlaştırma). Sadece ses gönderen bilgisayarda kapatabilirsin.", 12, y, 430, 34);
            y += 40;

            btnFirewall = MakeButton(p, "Güvenlik Duvarı İzni Ekle", 12, y, 220, 32);
            btnFirewall.Click += delegate { AddFirewallRule(); };
            lblFirewall = MakeLabel(p, "Yönetici izni ister. İki bilgisayarda da bir kez yapman yeterli.", 240, y, 200, 34);
            lblFirewall.ForeColor = SystemColors.GrayText;

            EventHandler changed = delegate { if (!loading) ApplyFeatures(); };
            chkHotkey.CheckedChanged += changed;
            chkRemote.CheckedChanged += changed;
            chkAutoLat.CheckedChanged += changed;
            chkFec.CheckedChanged += changed;
            chkMeter.CheckedChanged += changed;
            chkRes.CheckedChanged += changed;
            chkOsd.CheckedChanged += delegate { cbOsdPos.Enabled = chkOsd.Checked; if (!loading) SaveSettings(); };
            chkWinStart.CheckedChanged += delegate { if (!loading) SetWinStart(chkWinStart.Checked); };
            chkMic.CheckedChanged += delegate
            {
                if (loading) return;
                // Köprü kısayollarını bırak ki mikrofon kendi kısayollarını öncelikle alsın,
                // sonra köprü kısayollarını (çakışma kontrolüyle) yeniden kaydet.
                UnregisterHotkeys();
                mic.SetMicEnabled(chkMic.Checked);
                if (chkHotkey.Checked) RegisterHotkeys();
                ApplyMicMode();
                SaveSettings();
            };
        }

        // Ayarlardaki her özelliği açar/kapatır. Kapalı özellik hiç çalışmaz.
        void ApplyFeatures()
        {
            // Kısayollar
            if (chkHotkey.Checked) RegisterHotkeys(); else UnregisterHotkeys();

            // Uzaktan kontrol
            if (chkRemote.Checked)
            {
                int ctlPort = (int)numSendPort.Value + 1;
                if (control.Running) control.Stop();
                try { control.Start(ctlPort); lblRemoteState.Text = ""; }
                catch (Exception ex) { lblRemoteState.Text = "Kontrol portu açılamadı: " + SocketErrorText(ex, ctlPort); }
                if (!remote.Running) { try { remote.Start(); } catch { } }
                remoteDirty = true;
            }
            else
            {
                if (control.Running) control.Stop();
                if (remote.Running) remote.Stop();
                lblRemoteState.Text = "";
            }
            pnlRemote.Visible = chkRemote.Checked;

            // Klavye/fare paylaşımı (diğer bilgisayardan gelen bağlantıları kabul et)
            if (chkInput.Checked)
            {
                int inPort = (int)numSendPort.Value + 2;
                // Port numarası değiştiyse yeni porta geç
                if (inputServer.Running && inputServer.Port != inPort) inputServer.Stop();
                if (!inputServer.Running)
                {
                    try { inputServer.Start(inPort); }
                    catch (Exception ex) { InputStatus("Klavye/fare portu açılamadı: " + SocketErrorText(ex, inPort), true); }
                }
            }
            else
            {
                if (inputServer.Running) inputServer.Stop();
                if (capture != null && capture.Active) capture.RequestStop(null);
            }

            UpdateEdgeTimer();

            // Dosya aktarımı (diğer bilgisayar kopyalanan dosyaları buradan çeker)
            if (chkInput.Checked && chkFiles.Checked)
            {
                int fPort = (int)numSendPort.Value + 3;
                if (files.Running && files.Port != fPort) files.Stop();
                if (!files.Running)
                {
                    try { files.Start(fPort); }
                    catch (Exception ex) { InputStatus("Dosya aktarım portu açılamadı: " + SocketErrorText(ex, fPort), true); }
                }
            }
            else if (files.Running) files.Stop();

            // Mikrofon aktarma (kapalıysa hiçbir şey başlatmaz)
            micLink.Apply();

            // Otomatik gecikme
            receiver.AutoLatency = chkAutoLat.Checked;
            tbLatency.Enabled = !chkAutoLat.Checked;
            if (!chkAutoLat.Checked) receiver.TargetMs = tbLatency.Value * 10;
            UpdateLatencyLabel();

            // Paket kaybı koruması
            sender.Redundancy = chkFec.Checked;

            // Seviye göstergesi
            sender.MeterEnabled = receiver.MeterEnabled = chkMeter.Checked;
            meterSend.Visible = meterRecv.Visible = chkMeter.Checked;
            UpdateMeterTimer();

            // Kaynak kullanımı
            lblRes.Visible = chkRes.Checked;

            if (!loading) SaveSettings();
        }

        void LoadSettings()
        {
            string target = settings.Get("hedef", "");
            foreach (string s in settings.Get("hedefler", "").Split('|'))
                if (s.Length > 0 && !cbTarget.Items.Contains(s)) cbTarget.Items.Add(s);
            cbTarget.Text = target;
            numSendPort.Value = Clamp(FixOldPort(settings.GetInt("gonderPort", Proto.DefaultPort)), 1024, 65534);
            numRecvPort.Value = Clamp(FixOldPort(settings.GetInt("alPort", Proto.DefaultPort)), 1024, 65534);
            chkAutoRecv.Checked = settings.GetBool("otoAl", false);
            chkAutoSend.Checked = settings.GetBool("otoGonder", false);
            tbVolume.Value = Clamp(settings.GetInt("ses", 100), 0, 200);
            tbLatency.Value = Clamp(settings.GetInt("gecikme", 5), 2, 30);
            receiver.Volume = tbVolume.Value; lblVol.Text = "%" + tbVolume.Value;
            receiver.TargetMs = tbLatency.Value * 10;
            FillDevices(settings.Get("cihaz", ""));

            string app = settings.Get("program", "");
            if (appCaptureSupported && settings.GetBool("programModu", false) && app.Length > 0)
            {
                FillApps(app);
                rbApp.Checked = true;
                cbApp.Enabled = true;
            }

            foreach (string s in settings.Get("uzaklar", "").Split('|'))
                if (s.Length > 0 && !cbRemote.Items.Contains(s)) cbRemote.Items.Add(s);
            cbRemote.Text = settings.Get("uzak", "");

            chkHotkey.Checked = settings.GetBool("f_kisayol", true);
            LoadHotkey(hkInput, "hk_klavye", 0, 0x91); // Scroll Lock
            LoadHotkey(hkEdge, "hk_kenar", 0, 0x13);   // Pause
            cbEdgeDir.SelectedIndex = Clamp(settings.GetInt("kenar_yon", 0), 0, 3);
            chkEdge.Checked = settings.GetBool("kenar_acik", false);
            chkInput.Checked = settings.GetBool("f_klavye", false);
            chkClip.Checked = settings.GetBool("f_pano", true);
            chkFiles.Checked = settings.GetBool("f_dosya", true);
            numFileLimit.Value = Clamp(settings.GetInt("dosya_hiz", 70), 10, 100);
            numFileAsk.Value = Clamp(settings.GetInt("dosya_onay", 2048), 0, 10000000);
            files.LimitPercent = (int)numFileLimit.Value;
            LoadHotkey(hkMute, "hk_kapat", HotkeyBox.MOD_CONTROL | HotkeyBox.MOD_ALT, 0x4B); // Ctrl+Alt+K
            // Eski Ses Köprüsü ile MicMuter aynı tuşu (Ctrl+Alt+M) kullanıyordu; tek programda çakışmasın
            if (mic.ComboName((uint)hkMute.Mods, hkMute.Vk) != null)
            {
                hkMute.SetKey(HotkeyBox.MOD_CONTROL | HotkeyBox.MOD_ALT, 0x4B);
                hotkeyMigrated = true;
            }
            LoadHotkey(hkUp, "hk_artir", HotkeyBox.MOD_CONTROL | HotkeyBox.MOD_ALT, 0x26);
            LoadHotkey(hkDown, "hk_azalt", HotkeyBox.MOD_CONTROL | HotkeyBox.MOD_ALT, 0x28);
            chkOsd.Checked = settings.GetBool("f_ekran", true);
            cbOsdPos.SelectedIndex = Clamp(settings.GetInt("ekran_konum", 0), 0, 3);
            cbOsdPos.Enabled = chkOsd.Checked;
            osd.Position = cbOsdPos.SelectedIndex;
            chkRemote.Checked = settings.GetBool("f_uzak", true);
            chkAutoLat.Checked = settings.GetBool("f_otogecikme", true);
            chkFec.Checked = settings.GetBool("f_koruma", true);
            chkMeter.Checked = settings.GetBool("f_gosterge", true);
            chkRes.Checked = settings.GetBool("f_kaynak", true);
            chkWinStart.Checked = IsWinStart();
            chkMic.Checked = mic.MicEnabled;
            wantedTab = settings.Get("sekme3", "");
        }

        void SaveSettings()
        {
            settings.Set("hedef", cbTarget.Text.Trim());
            List<string> items = new List<string>();
            foreach (object o in cbTarget.Items) items.Add(o.ToString());
            settings.Set("hedefler", string.Join("|", items.ToArray()));
            settings.Set("gonderPort", (int)numSendPort.Value);
            settings.Set("alPort", (int)numRecvPort.Value);
            settings.Set("otoAl", chkAutoRecv.Checked);
            settings.Set("otoGonder", chkAutoSend.Checked);
            settings.Set("ses", tbVolume.Value);
            settings.Set("gecikme", tbLatency.Value);
            settings.Set("cihaz", cbDevice.SelectedIndex > 0 ? (string)cbDevice.SelectedItem : "");
            settings.Set("programModu", rbApp.Checked);
            string app = SelectedAppName();
            if (app != null) settings.Set("program", app);
            settings.Set("uzak", cbRemote.Text.Trim());
            List<string> rem = new List<string>();
            foreach (object o in cbRemote.Items) rem.Add(o.ToString());
            settings.Set("uzaklar", string.Join("|", rem.ToArray()));
            settings.Set("f_kisayol", chkHotkey.Checked);
            settings.Set("hk_kapat", hkMute.Mods + "," + hkMute.Vk);
            settings.Set("hk_klavye", hkInput.Mods + "," + hkInput.Vk);
            settings.Set("hk_kenar", hkEdge.Mods + "," + hkEdge.Vk);
            settings.Set("kenar_yon", cbEdgeDir.SelectedIndex);
            settings.Set("kenar_acik", chkEdge.Checked);
            settings.Set("f_klavye", chkInput.Checked);
            settings.Set("f_pano", chkClip.Checked);
            settings.Set("f_dosya", chkFiles.Checked);
            settings.Set("dosya_hiz", (int)numFileLimit.Value);
            settings.Set("dosya_onay", (int)numFileAsk.Value);
            settings.Set("hk_artir", hkUp.Mods + "," + hkUp.Vk);
            settings.Set("hk_azalt", hkDown.Mods + "," + hkDown.Vk);
            settings.Set("f_ekran", chkOsd.Checked);
            settings.Set("ekran_konum", cbOsdPos.SelectedIndex);
            settings.Set("f_uzak", chkRemote.Checked);
            settings.Set("f_otogecikme", chkAutoLat.Checked);
            settings.Set("f_koruma", chkFec.Checked);
            settings.Set("f_gosterge", chkMeter.Checked);
            settings.Set("f_kaynak", chkRes.Checked);
            settings.Set("f_mikrofon", chkMic.Checked);
            if (tabs.SelectedTab != null) settings.Set("sekme3", tabs.SelectedTab.Text);
            settings.Save();
        }

        // ------------------------------------------------------------ Gönderme
        void StartSend()
        {
            if (cbTarget.Text.Trim().Length == 0)
            {
                lblSendStatus.Text = "Önce alıcı bilgisayarın IP adresini yaz ya da \"Ağda Bul\"a bas.";
                return;
            }
            IPAddress ip;
            try { ip = Proto.Resolve(cbTarget.Text); }
            catch (Exception ex) { lblSendStatus.Text = "Hata: " + ex.Message; return; }

            string app = null;
            if (rbApp.Checked)
            {
                app = SelectedAppName();
                if (app == null) { lblSendStatus.Text = "Listeden bir program seç ya da \"Tüm sistem sesi\"ni işaretle."; return; }
            }

            string entry = cbTarget.Text.Trim();
            if (!cbTarget.Items.Contains(entry)) cbTarget.Items.Insert(0, entry);

            sender.Start(new IPEndPoint(ip, (int)numSendPort.Value), app);
            lastBytes = 0; lastTick = Environment.TickCount;
            btnSend.Text = "Göndermeyi Durdur";
            cbTarget.Enabled = btnFind.Enabled = numSendPort.Enabled = false;
            rbAll.Enabled = false; rbApp.Enabled = false; cbApp.Enabled = false; btnApps.Enabled = false;
            UpdateMeterTimer();
            SaveSettings();
        }

        // Program açılınca otomatik gönderme. Windows yeni açılırken ağ hazır değilse bilgisayar adı
        // çözülemeyebilir; bu durumda 5 saniyede bir, en fazla 12 kez yeniden denenir.
        System.Windows.Forms.Timer autoSendTimer;

        void AutoStartSend()
        {
            StartSend();
            if (sender.Running || cbTarget.Text.Trim().Length == 0) return;
            int left = 12;
            autoSendTimer = new System.Windows.Forms.Timer();
            autoSendTimer.Interval = 5000;
            autoSendTimer.Tick += delegate
            {
                if (!sender.Running) StartSend();
                if (sender.Running || --left <= 0) CancelAutoSend();
            };
            autoSendTimer.Start();
        }

        void CancelAutoSend()
        {
            if (autoSendTimer == null) return;
            autoSendTimer.Dispose();
            autoSendTimer = null;
        }

        void StopSend()
        {
            CancelAutoSend();
            sender.Stop();
            sender.Paused = false;
            btnSend.Text = "Göndermeyi Başlat";
            cbTarget.Enabled = btnFind.Enabled = numSendPort.Enabled = true;
            rbAll.Enabled = true; rbApp.Enabled = appCaptureSupported; cbApp.Enabled = rbApp.Checked; btnApps.Enabled = true;
            lblSendStatus.Text = "Durum: Kapalı";
            meterSend.Clear();
            UpdateMeterTimer();
        }

        void FindReceivers()
        {
            btnFind.Enabled = false;
            btnFind.Text = "Aranıyor...";
            int port = (int)numSendPort.Value;
            Thread t = new Thread(delegate()
            {
                List<string> found;
                try { found = AudioSender.Discover(port); }
                catch { found = new List<string>(); }
                BeginInvoke((MethodInvoker)delegate
                {
                    btnFind.Enabled = !sender.Running;
                    btnFind.Text = "Ağda Bul";
                    foreach (string s in found) if (!cbTarget.Items.Contains(s)) cbTarget.Items.Insert(0, s);
                    if (found.Count > 0)
                    {
                        cbTarget.Text = found[0];
                        lblSendStatus.Text = found.Count + " alıcı bulundu. \"Göndermeyi Başlat\"a bas.";
                    }
                    else
                    {
                        lblSendStatus.Text = "Alıcı bulunamadı. Diğer bilgisayarda \"Dinlemeyi Başlat\"a bastığından emin ol " +
                            "ya da IP adresini elle yaz. Sonra \"Bağlantıyı Test Et\"e bas.";
                    }
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        void TestConnection()
        {
            IPAddress ip;
            try { ip = Proto.Resolve(cbTarget.Text); }
            catch (Exception ex) { lblSendStatus.Text = "Test: " + ex.Message; return; }
            int port = (int)numSendPort.Value;
            btnTest.Enabled = false;
            btnTest.Text = "Test ediliyor...";
            Thread t = new Thread(delegate()
            {
                string msg;
                try
                {
                    int ms;
                    string name = Proto.Ping(ip, port, out ms);
                    if (name != null)
                        msg = "✓ Bağlantı tamam: " + name + " (" + ip + ") cevap verdi, gecikme " + ms + " ms.";
                    else
                    {
                        string ctl = Proto.Ping(ip, port + 1, out ms);
                        if (ctl != null)
                            msg = "⚠ " + ctl + " bilgisayarında program açık ama dinleme kapalı. Orada \"Dinlemeyi Başlat\"a bas.";
                        else
                            msg = "✗ " + ip + " cevap vermedi. Diğer bilgisayarda program açık ve dinleme başlatılmış mı? " +
                                "Açıksa orada Ayarlar → \"Güvenlik Duvarı İzni Ekle\"ye bas.";
                    }
                }
                catch (Exception ex) { msg = "Test hatası: " + ex.Message; }
                BeginInvoke((MethodInvoker)delegate
                {
                    btnTest.Enabled = true;
                    btnTest.Text = "Bağlantıyı Test Et";
                    lblSendStatus.Text = msg;
                    if (sender.Running) lastStatusHoldTick = Environment.TickCount;
                });
            });
            t.IsBackground = true;
            t.Start();
            lastStatusHoldTick = Environment.TickCount + 2000;
        }
        int lastStatusHoldTick;

        // Uzaktan gelen başlat/durdur isteği (bu bilgisayar sesi gönderen taraf)
        void HandleRemoteCommand(bool start, IPEndPoint from)
        {
            IPAddress cfg = null;
            try { cfg = Proto.Resolve(cbTarget.Text); } catch { }
            if (cfg == null || !cfg.Equals(from.Address))
            {
                control.SendDenied(from, cfg == null
                    ? Environment.MachineName + ": gönderim hedefi ayarlanmamış. O bilgisayarda Gönder sekmesine bu bilgisayarın adresini yaz."
                    : Environment.MachineName + ": sadece " + cfg + " adresinden gelen isteklere izin var.");
                return;
            }
            if (start && !sender.Running)
            {
                StartSend();
                if (!Visible) tray.ShowBalloonTip(2000, "Ses Köprüsü", "Gönderim diğer bilgisayardan başlatıldı.", ToolTipIcon.Info);
            }
            else if (!start && sender.Running) StopSend();
            control.SendStatus(from);
        }

        // ------------------------------------------------------------ Alma
        void StartReceive()
        {
            try { receiver.Start((int)numRecvPort.Value); }
            catch (Exception ex)
            {
                lblRecvStatus.Text = "Başlatılamadı: " + SocketErrorText(ex, (int)numRecvPort.Value);
                return;
            }
            btnRecv.Text = "Dinlemeyi Durdur";
            numRecvPort.Enabled = false;
            RefreshMyIp();
            UpdateMeterTimer();
            SaveSettings();
        }

        void StopReceive()
        {
            receiver.Stop();
            receiver.Muted = false;
            btnRecv.Text = "Dinlemeyi Başlat";
            numRecvPort.Enabled = true;
            lblRecvStatus.Text = "Durum: Kapalı";
            meterRecv.Clear();
            UpdateMeterTimer();
        }

        // ------------------------------------------------------------ Uzaktan kontrol (alan taraf)
        bool remoteDirty = true;

        int RemoteCtlPort { get { return (int)numRecvPort.Value + 1; } }

        bool SyncRemoteTarget()
        {
            if (remoteDirty)
            {
                remoteDirty = false;
                IPAddress ip = null;
                try { if (cbRemote.Text.Trim().Length > 0) ip = Proto.Resolve(cbRemote.Text); } catch { }
                if (remote.Current == null || ip == null || !remote.Current.Equals(ip))
                {
                    remote.Current = ip;
                    remote.Status = -1;
                    remote.LastError = null;
                }
            }
            return remote.Current != null;
        }

        void FindRemotes()
        {
            if (!remote.Running) return;
            btnRemoteFind.Enabled = false;
            int port = RemoteCtlPort;
            Thread t = new Thread(delegate()
            {
                List<string> found;
                try { found = remote.Discover(port); } catch { found = new List<string>(); }
                BeginInvoke((MethodInvoker)delegate
                {
                    btnRemoteFind.Enabled = true;
                    List<IPAddress> mine = Proto.LocalIPv4();
                    List<string> others = new List<string>();
                    foreach (string s in found)
                    {
                        bool self = false;
                        foreach (IPAddress a in mine) if (s.EndsWith(" - " + a)) self = true;
                        if (!self) others.Add(s);
                    }
                    foreach (string s in others) if (!cbRemote.Items.Contains(s)) cbRemote.Items.Insert(0, s);
                    if (others.Count > 0) cbRemote.Text = others[0];
                    else lblRemote.Text = "Bulunamadı. Diğer bilgisayarda program açık ve Ayarlar'da \"Uzaktan kontrol\" işaretli olmalı.";
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        void ToggleRemote()
        {
            if (!SyncRemoteTarget()) { lblRemote.Text = "Önce sesi gönderen bilgisayarın adresini yaz ya da \"Bul\"a bas."; return; }
            string entry = cbRemote.Text.Trim();
            if (!cbRemote.Items.Contains(entry)) cbRemote.Items.Insert(0, entry);
            bool start = remote.Status != 1;
            remote.Send(start ? Proto.CtlStart : Proto.CtlStop, RemoteCtlPort);
            lastRemotePoll = Environment.TickCount;
            SaveSettings();
        }

        string RemoteStatusText()
        {
            if (!remote.Running || remote.Current == null) return null;
            bool fresh = Environment.TickCount - remote.LastReplyTick < 5000 && remote.LastReplyTick != 0;
            if (remote.LastError != null && fresh) return "⚠ " + remote.LastError;
            if (!fresh || remote.Status < 0) return "Diğer PC cevap vermiyor (program kapalı ya da güvenlik duvarı engelliyor).";
            return "Diğer PC (" + remote.Name + "): " + (remote.Status == 1 ? "ses gönderiyor" : "gönderim kapalı");
        }

        // ------------------------------------------------------------ Kısayollar
        void RegisterHotkeys()
        {
            if (hotkeysRegistered || !IsHandleCreated) return;
            const int MOD_NOREPEAT = 0x4000;
            List<string> problems = new List<string>();
            HotkeyBox[] boxes = { hkMute, hkUp, hkDown, hkInput, hkEdge };
            int[] ids = { HK_MUTE, HK_UP, HK_DOWN, HK_INPUT, HK_EDGE };
            string[] names = { "Kapat/Aç", "Ses artır", "Ses azalt", "Klavye/fare geçişi", "Kenardan geçiş" };
            for (int i = 0; i < boxes.Length; i++)
            {
                HotkeyBox hb = boxes[i];
                if (hb.Vk == 0) continue;
                if ((ids[i] == HK_INPUT || ids[i] == HK_EDGE) && !chkInput.Checked) continue;
                bool dup = false;
                for (int j = 0; j < i; j++) if (boxes[j].Mods == hb.Mods && boxes[j].Vk == hb.Vk) dup = true;
                if (dup) { problems.Add(names[i] + ": başka kısayolla aynı"); continue; }
                string micName = mic.ComboName((uint)hb.Mods, hb.Vk);
                if (micName != null) { problems.Add(names[i] + ": \"" + micName + "\" ile aynı"); continue; }
                int mods = hb.Mods | (ids[i] == HK_MUTE || ids[i] == HK_INPUT || ids[i] == HK_EDGE ? MOD_NOREPEAT : 0); // ses tuşları basılı tutunca tekrarlasın
                if (!RegisterHotKey(Handle, ids[i], mods, hb.Vk)) problems.Add(names[i] + ": başka program kullanıyor");
            }
            hotkeysRegistered = true;
            lblHotkeyState.Text = string.Join("\n", problems.ToArray());
        }

        void UnregisterHotkeys()
        {
            if (!hotkeysRegistered) return;
            if (IsHandleCreated)
            {
                UnregisterHotKey(Handle, HK_MUTE);
                UnregisterHotKey(Handle, HK_UP);
                UnregisterHotKey(Handle, HK_DOWN);
                UnregisterHotKey(Handle, HK_INPUT);
                UnregisterHotKey(Handle, HK_EDGE);
            }
            hotkeysRegistered = false;
            lblHotkeyState.Text = "";
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312) // WM_HOTKEY
            {
                int id = m.WParam.ToInt32();
                if (id == HK_INPUT) { ToggleInput(); return; }
                if (id == HK_EDGE) { if (chkInput.Checked) chkEdge.Checked = !chkEdge.Checked; return; }
                if (id == HK_MUTE) ToggleMute();
                else
                {
                    if (id == HK_UP) tbVolume.Value = Math.Min(tbVolume.Maximum, tbVolume.Value + 10);
                    else if (id == HK_DOWN) tbVolume.Value = Math.Max(tbVolume.Minimum, tbVolume.Value - 10);
                    ShowOsd(false);
                }
                UpdateTrayOnly();
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UnregisterHotkeys();
            base.OnHandleDestroyed(e);
        }

        bool IsMuted { get { return receiver.Running ? receiver.Muted : (sender.Running && sender.Paused); } }

        void ToggleMute()
        {
            if (receiver.Running) receiver.Muted = !receiver.Muted;
            else if (sender.Running) sender.Paused = !sender.Paused;
            else return;
            if (chkOsd.Checked) ShowOsd(true);
            else if (!Visible)
                tray.ShowBalloonTip(1000, "Ses Köprüsü", OsdText(true), ToolTipIcon.None);
        }

        string MuteKeyText { get { return HotkeyBox.Describe(hkMute.Mods, hkMute.Vk); } }

        // toggle: kapat/aç kısayolundan mı (true) yoksa ses artır/azalt'tan mı (false) geliyor
        void ShowOsd(bool toggle)
        {
            if (!chkOsd.Checked) return;
            osd.Position = cbOsdPos.SelectedIndex;
            osd.ShowValue(tbVolume.Value, IsMuted, OsdText(toggle));
        }

        // Ekran kutusunda yazacak metin: hep "Uzak ses" diye başlar ki diğer bilgisayarın
        // sesinin değiştiği anlaşılsın. (Bu bilgisayar sadece gönderiyorsa gönderim durumu yazar.)
        string OsdText(bool toggle)
        {
            if (!receiver.Running && sender.Running)
            {
                if (toggle || sender.Paused) return sender.Paused ? "Gönderim kapalı" : "Gönderim açık";
                return "Uzak ses %" + tbVolume.Value;
            }
            if (IsMuted) return "Uzak ses kapalı";
            if (toggle) return "Uzak ses açık";
            return "Uzak ses %" + tbVolume.Value;
        }

        // ------------------------------------------------------------ Durum
        void UpdateMeterTimer()
        {
            bool on = chkMeter.Checked && Visible && (sender.Running || receiver.Running);
            if (meterTimer.Enabled != on) meterTimer.Enabled = on;
            micPanel.SetActive(Visible && WindowState != FormWindowState.Minimized && tabs.SelectedTab == tabMic);
        }

        void UpdateMeters()
        {
            if (sender.Running) meterSend.SetPeaks(Interlocked.Exchange(ref sender.PeakL, 0), Interlocked.Exchange(ref sender.PeakR, 0));
            if (receiver.Running) meterRecv.SetPeaks(Interlocked.Exchange(ref receiver.PeakL, 0), Interlocked.Exchange(ref receiver.PeakR, 0));
        }

        void UpdateStatus()
        {
            int now = Environment.TickCount;

            // Uzaktaki bilgisayarın durumunu 2 sn'de bir sor (sadece özellik açıksa)
            if (chkRemote.Checked && remote.Running && now - lastRemotePoll > 2000)
            {
                lastRemotePoll = now;
                if (SyncRemoteTarget()) remote.Send(Proto.CtlQuery, RemoteCtlPort);
            }

            if (!Visible) { UpdateTrayOnly(); return; }

            if (sender.Running && now - lastStatusHoldTick > 4000)
            {
                long b = Interlocked.Read(ref sender.BytesSent);
                double secs = Math.Max(0.001, (now - lastTick) / 1000.0);
                double kbps = (b - lastBytes) * 8 / 1000.0 / secs;
                lastBytes = b; lastTick = now;
                string err = sender.Error;
                if (err != null)
                    lblSendStatus.Text = "Sorun: " + err;
                else if (sender.Paused)
                    lblSendStatus.Text = "Gönderim duraklatıldı (" + MuteKeyText + " ile devam et).";
                else
                    lblSendStatus.Text = "Gönderiliyor → " + cbTarget.Text.Trim() + "\nKaynak: " + sender.FormatText +
                        "\nHız: " + (kbps < 1 ? "ses yok (sessiz)" : ((int)kbps) + " kbit/s") +
                        (sender.Redundancy ? "  (paket korumalı)" : "");
            }
            if (receiver.Running)
            {
                string err = receiver.Error;
                bool active = receiver.LastSender != null && now - receiver.LastPacketTick < 2000;
                if (err != null)
                    lblRecvStatus.Text = "Sorun: " + err;
                else if (!active)
                    lblRecvStatus.Text = "Dinleniyor... Gönderen bilgisayardan ses bekleniyor." + (receiver.Muted ? "  [SES KAPALI]" : "");
                else
                    lblRecvStatus.Text = "Ses geliyor: " + receiver.LastSender + "  (" + receiver.IncomingRate + " Hz)" +
                        (receiver.Muted ? "  [SES KAPALI - " + MuteKeyText + "]" : "") + "\n" +
                        "Tampon: " + receiver.BufferedMs + " ms   Kayıp: " + Interlocked.Read(ref receiver.Lost) +
                        "   Kurtarılan: " + Interlocked.Read(ref receiver.Recovered) +
                        "   Kesinti: " + Interlocked.Read(ref receiver.Underruns);
            }
            if (chkAutoLat.Checked) UpdateLatencyLabel();

            if (chkRemote.Checked)
            {
                string rs = RemoteStatusText();
                if (rs != null) lblRemote.Text = rs;
                btnRemoteToggle.Text = remote.Status == 1 ? "Gönderimi Durdur" : "Gönderimi Başlat";
            }

            if (chkRes.Checked && now - lastResTick >= 1000)
            {
                try
                {
                    selfProc.Refresh();
                    TimeSpan cpu = selfProc.TotalProcessorTime;
                    double pct = (cpu - lastCpu).TotalMilliseconds / ((now - lastResTick) * (double)Environment.ProcessorCount) * 100.0;
                    lastCpu = cpu; lastResTick = now;
                    lblRes.Text = "Bu programın kullanımı →  İşlemci: %" + pct.ToString("0.00") +
                        "    Bellek: " + (selfProc.WorkingSet64 / (1024.0 * 1024.0)).ToString("0.0") + " MB";
                }
                catch { }
            }

            UpdateMeterTimer();
            UpdateTrayOnly();
        }

        // ------------------------------------------------------------ Tepsi
        // Ses Köprüsü komutları, Ses Merkezi'nin tek tepsi menüsüne eklenir.
        void BuildBridgeMenu()
        {
            miRecv = new ToolStripMenuItem("Dinlemeyi Başlat", null, delegate { if (receiver.Running) StopReceive(); else StartReceive(); });
            miSend = new ToolStripMenuItem("Göndermeyi Başlat", null, delegate { TrayToggleSend(); });
            miRemote = new ToolStripMenuItem("Diğer PC: Gönderimi Başlat", null, delegate { ToggleRemote(); });
            miMute = new ToolStripMenuItem("Köprü Sesini Kapat", null, delegate { ToggleMute(); UpdateTrayOnly(); });
            miInput = new ToolStripMenuItem("Klavye/Fare: Diğer PC'ye Geç", null, delegate { ToggleInput(); });
            miCancelFile = new ToolStripMenuItem("Dosya Aktarımını İptal Et", null, delegate { CancelDownload(); });
            miMicLink = new ToolStripMenuItem("Mikrofon Aktarmayı Aç", null, delegate { micLink.Toggle(); });
            mic.InsertMenuItems(new ToolStripItem[] { miRecv, miSend, miRemote, miMute, miMicLink, miInput, miCancelFile });
            mic.MenuOpening += delegate
            {
                miRecv.Text = receiver.Running ? "Dinlemeyi Durdur" : "Dinlemeyi Başlat";
                miSend.Text = sender.Running ? "Göndermeyi Durdur" : "Göndermeyi Başlat";
                miRemote.Available = chkRemote.Checked && remote.Running && cbRemote.Text.Trim().Length > 0;
                miRemote.Text = remote.Status == 1 ? "Diğer PC: Gönderimi Durdur" : "Diğer PC: Gönderimi Başlat";
                miMute.Available = receiver.Running || sender.Running;
                miMute.Text = IsMuted ? "Köprü Sesini Aç" : "Köprü Sesini Kapat";
                miMicLink.Available = micLink.On || micLink.Configured;
                miMicLink.Text = micLink.On ? "Mikrofon Aktarmayı Kapat" : "Mikrofon Aktarmayı Aç";
                miInput.Available = chkInput.Checked;
                miCancelFile.Available = curDownload != null;
                miInput.Text = capture != null && capture.Active ? "Klavye/Fare: Bu PC'ye Dön" : "Klavye/Fare: Diğer PC'ye Geç";
            };
        }

        // ------------------------------------------------------------ Mik Aktar sekmesi
        void BuildMicLinkTab()
        {
            TabPage p = new TabPage("Mik Aktar");
            tabs.TabPages.Add(p);
            micLink = new MicLinkPanel(settings, delegate { return (int)numSendPort.Value; }, delegate { return (int)numRecvPort.Value; });
            micLink.Dock = DockStyle.Fill;
            p.Controls.Add(micLink);
        }

        // ------------------------------------------------------------ Klavye/Fare sekmesi
        void BuildInputTab()
        {
            TabPage p = new TabPage("Klavye/Fare");
            p.AutoScroll = true;
            tabs.TabPages.Add(p);
            tabInput = p;
            int y = 12;
            MakeLabel(p, "Bu bilgisayarın klavye ve faresini bir tuşla diğer bilgisayara geçir, aynı tuşla geri al. " +
                         "İki bilgisayarda da bu özellik açık olmalı.", 12, y, 430, 34);
            y += 40;
            chkInput = MakeCheck(p, "Klavye/fare paylaşımını etkinleştir", 12, y, 430, 22);
            y += 30;
            MakeLabel(p, "Geçiş kısayolu:", 12, y + 4, 110, 20);
            hkInput = new HotkeyBox();
            hkInput.SetBounds(126, y, 180, 24);
            p.Controls.Add(hkInput);
            btnInputNow = MakeButton(p, "Şimdi Geç", 316, y - 1, 120, 26);
            y += 32;
            Label hint = MakeLabel(p, "Basınca klavye/fare diğer bilgisayara geçer, aynı kısayola tekrar basınca geri döner. " +
                                      "Scroll Lock ya da F13-F24 gibi oyunda kullanmadığın bir tuş önerilir. " +
                                      "Acil dönüş: Ctrl+Alt+Shift+Esc.", 30, y, 410, 48);
            hint.ForeColor = SystemColors.GrayText;
            y += 54;

            // Kenardan geçiş
            Label lblEdgeHead = MakeLabel(p, "Kenardan geçiş", 12, y, 430, 20);
            lblEdgeHead.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            y += 22;
            MakeLabel(p, "Diğer bilgisayarın ekranı bu ekranın:", 30, y + 4, 200, 20);
            cbEdgeDir = new ComboBox();
            cbEdgeDir.DropDownStyle = ComboBoxStyle.DropDownList;
            cbEdgeDir.Items.AddRange(new object[] { "Sağında", "Solunda", "Üstünde", "Altında" });
            cbEdgeDir.SelectedIndex = 0;
            cbEdgeDir.SetBounds(232, y, 110, 24);
            p.Controls.Add(cbEdgeDir);
            y += 30;
            MakeLabel(p, "Aç/kapat kısayolu:", 30, y + 4, 120, 20);
            hkEdge = new HotkeyBox();
            hkEdge.SetBounds(156, y, 150, 24);
            p.Controls.Add(hkEdge);
            chkEdge = MakeCheck(p, "Açık", 316, y + 2, 120, 22);
            y += 30;
            Label edgeHint = MakeLabel(p, "Açıkken fare seçtiğin kenara gelince diğer bilgisayara geçer, orada karşı kenardan çıkar; " +
                                          "o kenardan geri gelince buraya döner. Oyunda yanlışlıkla geçmesin diye kısayolla kapatabilirsin.", 30, y, 410, 46);
            edgeHint.ForeColor = SystemColors.GrayText;
            y += 52;

            chkClip = MakeCheck(p, "Panoyu paylaş (kopyaladığın yazı geçişte diğer bilgisayara, dönüşte bu bilgisayara aktarılır)", 12, y, 430, 34);
            y += 40;
            chkFiles = MakeCheck(p, "Kopyalanan dosyaları da aktar (Gezgin'de Ctrl+C → geç → diğer bilgisayarda Ctrl+V)", 12, y, 430, 34);
            y += 38;
            MakeLabel(p, "Aktarım hızı sınırı: ağ hızının %", 30, y + 3, 200, 20);
            numFileLimit = new NumericUpDown();
            numFileLimit.Minimum = 10; numFileLimit.Maximum = 100; numFileLimit.Increment = 5; numFileLimit.Value = 70;
            numFileLimit.SetBounds(232, y, 60, 24);
            p.Controls.Add(numFileLimit);
            Label lblLimitHint = MakeLabel(p, "(100 = sınırsız)", 300, y + 3, 140, 20);
            lblLimitHint.ForeColor = SystemColors.GrayText;
            y += 30;
            MakeLabel(p, "Şu boyuttan büyükse onay sor (MB):", 30, y + 3, 200, 20);
            numFileAsk = new NumericUpDown();
            numFileAsk.Minimum = 0; numFileAsk.Maximum = 10000000; numFileAsk.Increment = 100; numFileAsk.Value = 2048;
            numFileAsk.SetBounds(232, y, 80, 24);
            p.Controls.Add(numFileAsk);
            Label lblAskHint = MakeLabel(p, "(0 = her zaman sor)", 320, y + 3, 120, 20);
            lblAskHint.ForeColor = SystemColors.GrayText;
            y += 34;
            lblInputState = MakeLabel(p, "", 12, y, 430, 52);
            y += 58;
            Label info = MakeLabel(p,
                "Kurulum:\n" +
                "• Klavye/faresi paylaşılan bilgisayar (oyun PC): Ayarlar'da \"Uzaktan kontrol\" işaretli olsun ve " +
                "Al sekmesinde diğer bilgisayarın adresi yazılı olsun.\n" +
                "• Diğer bilgisayar (medya PC): Gönder sekmesinde hedef olarak oyun PC seçili olsun ve Ayarlar → " +
                "\"Güvenlik Duvarı İzni Ekle\"ye bir kez basılsın.\n" +
                "• Bağlantı koparsa klavye/fare otomatik olarak bu bilgisayara döner.\n" +
                "• Dosya aktarımı için iki bilgisayarda da \"Güvenlik Duvarı İzni Ekle\"ye basılmış olmalı.\n" +
                "• Not: Valorant, FACEIT gibi çekirdek düzeyinde hile koruması olan oyunlar bu özelliği engelleyebilir.",
                12, y, 430, 150);
            info.ForeColor = SystemColors.GrayText;

            chkInput.CheckedChanged += delegate { if (!loading) { ApplyFeatures(); SaveSettings(); } };
            chkClip.CheckedChanged += delegate { if (!loading) SaveSettings(); };
            chkFiles.CheckedChanged += delegate { if (!loading) { ApplyFeatures(); SaveSettings(); } };
            numFileLimit.ValueChanged += delegate { files.LimitPercent = (int)numFileLimit.Value; if (!loading) SaveSettings(); };
            numFileAsk.ValueChanged += delegate { if (!loading) SaveSettings(); };

            fileTimer = new System.Windows.Forms.Timer();
            fileTimer.Interval = 500;
            fileTimer.Tick += delegate { UpdateDownload(); };
            hkInput.Enter += delegate { BeginCapture(); };
            hkInput.Leave += delegate { EndCapture(); };
            hkInput.Captured += delegate { if (!loading) SaveSettings(); };
            btnInputNow.Click += delegate { ToggleInput(); };

            hkEdge.Enter += delegate { BeginCapture(); };
            hkEdge.Leave += delegate { EndCapture(); };
            hkEdge.Captured += delegate { if (!loading) SaveSettings(); };
            cbEdgeDir.SelectedIndexChanged += delegate { if (!loading) SaveSettings(); };
            chkEdge.CheckedChanged += delegate
            {
                UpdateEdgeTimer();
                if (loading) return;
                SaveSettings();
                mic.ShowOsdMessage(chkEdge.Checked ? "KENARDAN GEÇİŞ AÇIK (" + cbEdgeDir.Text.ToLower() + ")" : "KENARDAN GEÇİŞ KAPALI",
                                   chkEdge.Checked ? Color.FromArgb(90, 170, 255) : Color.FromArgb(200, 200, 200));
            };
            edgeTimer = new System.Windows.Forms.Timer();
            edgeTimer.Interval = 15;
            edgeTimer.Tick += delegate { CheckEdge(); };
        }

        void UpdateEdgeTimer()
        {
            bool on = chkEdge.Checked && chkInput.Checked;
            if (edgeTimer.Enabled != on) edgeTimer.Enabled = on;
        }

        // Kenardan geçiş: imleç seçilen kenara dayandı mı?
        // Yalnızca imleç kenara YENİ geldiğinde geçer; kenarda duruyorsa (ör. diğer bilgisayardan
        // dönüldüğünde orada kaldıysa) geçmez.
        bool edgeWasHit = true;
        void CheckEdge()
        {
            InputNative.POINT pt;
            if (!InputNative.GetCursorPos(out pt)) return;
            Rectangle v = SystemInformation.VirtualScreen;
            int edge = cbEdgeDir.SelectedIndex;
            bool hit = edge == 0 ? pt.X >= v.Right - 1 : edge == 1 ? pt.X <= v.Left : edge == 2 ? pt.Y <= v.Top : pt.Y >= v.Bottom - 1;
            bool wasHit = edgeWasHit;
            edgeWasHit = hit;
            if (!hit || wasHit) return;

            if (remoteControlled) return; // bu bilgisayar şu an diğerinden kontrol ediliyor
            if (capture != null && capture.Busy) return;
            if (Environment.TickCount - edgeCooldownTick < 500) return;           // yeni döndüyse hemen geri geçmesin
            if ((InputNative.GetAsyncKeyState(1) & 0x8000) != 0) return;         // pencere sürüklerken geçmesin
            // Bir oyun imleci kendi penceresine kilitlemişse geçme
            InputNative.RECT clip;
            Rectangle prim = Screen.PrimaryScreen.Bounds;
            if (InputNative.GetClipCursor(out clip) &&
                (clip.Right - clip.Left < prim.Width || clip.Bottom - clip.Top < prim.Height)) return;

            int pos = edge <= 1 ? InputMsg.Frac(pt.Y - v.Top, v.Height) : InputMsg.Frac(pt.X - v.Left, v.Width);
            edgeCooldownTick = Environment.TickCount;
            StartInput(pos);
        }

        // Kenardan dönüşte imleci bu ekranın o kenarının biraz içine koyar
        static void PlaceCursorAtEdge(int edge, int pos)
        {
            Rectangle v = SystemInformation.VirtualScreen;
            int along = (int)((long)pos * ((edge <= 1 ? v.Height : v.Width) - 1) / 65534);
            int x, y;
            if (edge <= 1) { y = v.Top + along; x = edge == 0 ? v.Right - 4 : v.Left + 3; }
            else { x = v.Left + along; y = edge == 2 ? v.Top + 3 : v.Bottom - 4; }
            InputNative.SetCursorPos(x, y);
        }

        void InputStatus(string text, bool error)
        {
            lblInputState.Text = text ?? "";
            lblInputState.ForeColor = error ? Color.Firebrick : SystemColors.ControlText;
        }

        static string SafeGetClipboard()
        {
            try { if (Clipboard.ContainsText()) return Clipboard.GetText(); } catch { }
            return null;
        }

        static void SafeSetClipboard(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try { Clipboard.SetText(text); } catch { }
        }

        // Kısayol / düğme / tepsi menüsü: klavye ve fareyi diğer bilgisayara geçir (ya da geri al)
        void ToggleInput()
        {
            StartInput(InputMsg.NoPos);
        }

        // entryPos: kenardan geçişte imlecin kenar boyunca konumu (NoPos: kısayolla geçiş)
        void StartInput(int entryPos)
        {
            if (remoteControlled && !(capture != null && capture.Busy))
            {
                InputStatus("Bu bilgisayar şu an diğer bilgisayarın klavye/faresiyle kontrol ediliyor; buradan geçiş yapılamaz.", true);
                return;
            }
            if (capture != null && capture.Busy)
            {
                if (capture.Active) capture.RequestStop(null);
                return; // bağlanıyor, bekle
            }
            if (!chkInput.Checked)
            {
                InputStatus("Klavye/fare paylaşımı kapalı (Klavye/Fare sekmesinden aç).", true);
                return;
            }
            if (hkInput.Vk == 0)
            {
                InputStatus("Önce bir geçiş kısayolu seç (geri dönmek için gerekli).", true);
                return;
            }
            IPAddress ip = null;
            try { if (cbRemote.Text.Trim().Length > 0) ip = Proto.Resolve(cbRemote.Text); } catch { }
            if (ip == null)
            {
                InputStatus("Diğer bilgisayarın adresi yok: Ayarlar'da \"Uzaktan kontrol\"ü işaretle ve Al sekmesinde " +
                            "diğer bilgisayarın adresini yaz (ya da \"Bul\"a bas).", true);
                if (!Visible) tray.ShowBalloonTip(4000, "Ses Merkezi", "Klavye/fare: diğer bilgisayarın adresi ayarlanmamış.", ToolTipIcon.Warning);
                return;
            }
            string clip = chkClip.Checked ? SafeGetClipboard() : null;
            string[] filePaths = chkInput.Checked && chkFiles.Checked ? files.TakeNewClipboardFiles() : null;
            InputCapture cap = new InputCapture();
            cap.Files = files;
            if (chkEdge.Checked) { cap.EdgeCode = cbEdgeDir.SelectedIndex; cap.EntryPos = entryPos; }
            capture = cap;
            IPAddress peer = ip;
            cap.Started = delegate
            {
                try { BeginInvoke((MethodInvoker)delegate { OnInputStarted(cap); }); } catch { }
            };
            cap.Stopped = delegate(string reason, string remoteClip, FileOffer offer)
            {
                try { BeginInvoke((MethodInvoker)delegate { OnInputStopped(cap, reason, remoteClip, offer, peer); }); } catch { }
            };
            InputStatus("Diğer bilgisayara bağlanılıyor...", false);
            cap.Start(ip, (int)numRecvPort.Value + 2, hkInput.Vk, hkInput.Mods, clip, filePaths);
        }

        void OnInputStarted(InputCapture cap)
        {
            if (cap != capture) return;
            string back = HotkeyBox.Describe(hkInput.Mods, hkInput.Vk);
            InputStatus("Klavye/fare şu an diğer bilgisayarda. Geri dönmek için: " + back, false);
            mic.ShowOsdMessage("KLAVYE/FARE → DİĞER PC (dönüş: " + back + ")", Color.FromArgb(90, 170, 255));
        }

        void OnInputStopped(InputCapture cap, string reason, string remoteClip, FileOffer offer, IPAddress peer)
        {
            if (cap != capture) return;
            capture = null;
            edgeCooldownTick = Environment.TickCount;
            if (reason == null && cap.ReturnPos >= 0 && cap.EdgeCode >= 0) PlaceCursorAtEdge(cap.EdgeCode, cap.ReturnPos);
            if (remoteClip != null && chkClip.Checked) SafeSetClipboard(remoteClip);
            if (offer != null) BeginInvoke((MethodInvoker)delegate { HandleOffer(offer, peer); });
            if (reason == null)
            {
                InputStatus("Klavye/fare bu bilgisayarda.", false);
                mic.ShowOsdMessage("KLAVYE/FARE → BU PC", Color.FromArgb(90, 220, 120));
            }
            else
            {
                InputStatus(reason, true);
                mic.ShowOsdMessage("KLAVYE/FARE BU PC'DE (bağlantı sorunu)", Color.FromArgb(255, 90, 90));
                if (!Visible) tray.ShowBalloonTip(5000, "Ses Merkezi - Klavye/Fare", reason, ToolTipIcon.Warning);
            }
        }

        // Diğer bilgisayardan gelen klavye/fare bağlantısı (bu bilgisayar kontrol ediliyor)
        void WireInputServer()
        {
            inputServer.AllowedPeer = delegate
            {
                IPAddress ip = null;
                try
                {
                    Invoke((MethodInvoker)delegate
                    {
                        try { if (cbTarget.Text.Trim().Length > 0) ip = Proto.Resolve(cbTarget.Text); } catch { }
                    });
                }
                catch { }
                return ip;
            };
            inputServer.ControlChanged = delegate(bool on)
            {
                try { BeginInvoke((MethodInvoker)delegate { OnRemoteControl(on); }); } catch { }
            };
            inputServer.ClipboardReceived = delegate(string text)
            {
                try { BeginInvoke((MethodInvoker)delegate { if (chkClip.Checked) SafeSetClipboard(text); }); } catch { }
            };
            inputServer.GetClipboard = delegate
            {
                string r = null;
                try { Invoke((MethodInvoker)delegate { if (chkClip.Checked) r = SafeGetClipboard(); }); } catch { }
                return r;
            };
            inputServer.OfferReceived = delegate(FileOffer o, IPAddress from)
            {
                try { BeginInvoke((MethodInvoker)delegate { HandleOffer(o, from); }); } catch { }
            };
            inputServer.GetFileOffer = delegate
            {
                string[] paths = null;
                try { Invoke((MethodInvoker)delegate { if (chkFiles.Checked) paths = files.TakeNewClipboardFiles(); }); } catch { }
                if (paths == null) return null;
                FileOffer offer = files.CreateOffer(paths);
                return offer != null ? offer.ToBytes() : null;
            };
            files.IsAllowed = delegate(IPAddress a)
            {
                bool ok = false;
                try
                {
                    Invoke((MethodInvoker)delegate
                    {
                        foreach (ComboBox cb in new ComboBox[] { cbTarget, cbRemote })
                        {
                            try { if (cb.Text.Trim().Length > 0 && Proto.Resolve(cb.Text).Equals(a)) ok = true; } catch { }
                        }
                    });
                }
                catch { }
                return ok;
            };
            inputServer.Rejected = delegate(string why)
            {
                try { BeginInvoke((MethodInvoker)delegate { InputStatus(why, true); }); } catch { }
            };
        }

        void OnRemoteControl(bool on)
        {
            remoteControlled = on;
            edgeCooldownTick = Environment.TickCount;
            if (on)
            {
                InputStatus("Diğer bilgisayarın klavye/faresi şu an bu bilgisayarı kontrol ediyor.", false);
                mic.ShowOsdMessage("KLAVYE/FARE BU BİLGİSAYARDA", Color.FromArgb(90, 170, 255));
            }
            else
            {
                InputStatus("", false);
                mic.ShowOsdMessage("KLAVYE/FARE OYUN PC'YE DÖNDÜ", Color.FromArgb(90, 220, 120));
            }
        }

        // ------------------------------------------------------------ Yardım sekmesi
        void BuildHelpTab()
        {
            TabPage p = new TabPage("Yardım");
            p.AutoScroll = true;
            tabs.TabPages.Add(p);
            tabHelp = p;
            Font bold = new Font("Segoe UI", 9.5f, FontStyle.Bold);

            Label h1 = MakeLabel(p, "Bu bilgisayar hazır mı?", 10, 10, 430, 20);
            h1.Font = bold;

            lblFwState = MakeLabel(p, "Güvenlik duvarı: kontrol ediliyor...", 10, 36, 290, 34);
            btnFwSetup = MakeButton(p, "Tek Tuşla Kur", 306, 36, 140, 28);
            lblRdpState = MakeLabel(p, "", 10, 74, 290, 34);
            btnRdpSetup = MakeButton(p, "Ayarı Aç", 306, 74, 140, 28);
            lblStartState = MakeLabel(p, "", 10, 112, 290, 34);
            btnStartSetup = MakeButton(p, "Aç", 306, 112, 140, 28);
            lblHelpInfo = MakeLabel(p, "", 10, 150, 436, 34);
            lblHelpInfo.ForeColor = SystemColors.GrayText;
            Button btnRecheck = MakeButton(p, "Tekrar Kontrol Et", 10, 188, 140, 28);
            Button btnAbout = MakeButton(p, "Hakkında", 306, 188, 140, 28);
            btnAbout.Click += delegate { SesMerkezi.AboutForm.Open(this); };

            Button btnBackup = MakeButton(p, "Ayarları Yedekle", 10, 222, 140, 28);
            btnBackup.Click += delegate { BackupSettings(); };
            Button btnRestore = MakeButton(p, "Yedeği Geri Yükle", 156, 222, 140, 28);
            btnRestore.Click += delegate { RestoreSettings(); };

            Label h2 = MakeLabel(p, "Windows'u yeniden kurunca / yeni bilgisayarda", 10, 262, 430, 20);
            h2.Font = bold;
            MakeLabel(p,
                "1. SesMerkezi klasörünü kopyala ve Derle.bat'a çift tıkla (ya da önceden derlenmiş SesMerkezi.exe'yi kopyala).\n" +
                "2. SesMerkezi.exe'yi aç, bu sekmede \"Tek Tuşla Kur\"a bas (yönetici izni ister). Windows ilk açılışta " +
                "\"Ağ erişimine izin verilsin mi?\" diye sorarsa \"İzin ver\" de, İptal deme.\n" +
                "3. Port numarası bütün bilgisayarlarda aynı olmalı (varsayılan 24680).\n" +
                "4. Ayarlar'da \"Uzaktan kontrol\" işaretli olsun. Klavye/Fare sekmesinde paylaşımı aç.\n" +
                "5. Ağ sekmesinde diğer bilgisayarı seçip \"Ses gönderim hedefi yap\" / \"Al / Klavye için seç\"e bas.\n" +
                "İpucu: Yeniden kurmadan önce \"Ayarları Yedekle\"ye bas, dosyayı USB belleğe koy; sonra \"Yedeği Geri Yükle\" ile aç.",
                10, 286, 436, 190);
            Button btnGuide = MakeButton(p, "Kullanım Kılavuzu", 10, 480, 140, 28);
            Button btnFolder = MakeButton(p, "Ayar Klasörünü Aç", 156, 480, 140, 28);
            Button btnLog = MakeButton(p, "Hata Kaydı", 302, 480, 140, 28);
            btnLog.Click += delegate
            {
                string log = SesMerkezi.Program.LogPath;
                if (File.Exists(log)) { try { Process.Start("notepad.exe", "\"" + log + "\""); } catch { } }
                else MessageBox.Show(this, "Henüz kaydedilmiş bir hata yok.", "Hata Kaydı");
            };

            btnFwSetup.Click += delegate { AddFirewallRule(); };
            btnRdpSetup.Click += delegate
            {
                try { Process.Start("ms-settings:remotedesktop"); }
                catch { MessageBox.Show(this, "Ayarlar > Sistem > Uzak Masaüstü bölümünden açabilirsin.", "Uzak Masaüstü"); }
            };
            btnStartSetup.Click += delegate { chkWinStart.Checked = true; RefreshHelpChecks(); };
            btnRecheck.Click += delegate { RefreshHelpChecks(); };
            btnGuide.Click += delegate
            {
                string guide = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "OKUBENI.txt");
                if (File.Exists(guide)) { try { Process.Start("notepad.exe", "\"" + guide + "\""); } catch { } }
                else MessageBox.Show(this, "OKUBENI.txt bulunamadı. Programın kaynak dosyalarıyla aynı klasörde olmalı.", "Kullanım Kılavuzu");
            };
            btnFolder.Click += delegate
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SesKoprusu");
                try { Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
                MessageBox.Show(this,
                    "Ayarlar iki klasörde:\n" + dir + "\n" +
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicMuter") +
                    "\n\nYedek almak için klasörleri elle kopyalamana gerek yok: \"Ayarları Yedekle\" düğmesi hepsini tek dosyaya koyar.",
                    "Ayar klasörü");
            };
            tabs.SelectedIndexChanged += delegate { if (tabs.SelectedTab == tabHelp) RefreshHelpChecks(); };
        }

        void BackupSettings()
        {
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Title = "Ayar yedeğinin kaydedileceği yer";
                d.Filter = "Ses Merkezi ayar yedeği|*" + SesMerkezi.SettingsBackup.Extension;
                d.FileName = "SesMerkezi-ayarlar-" + DateTime.Now.ToString("yyyy-MM-dd") + SesMerkezi.SettingsBackup.Extension;
                d.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    SaveSettings();
                    SesMerkezi.SettingsBackup.ExportTo(d.FileName);
                    MessageBox.Show(this, "Ayarlar yedeklendi:\n" + d.FileName +
                        "\n\nNot: Kendi seçtiğin .wav ses dosyaları ve \"Windows açılınca başlat\" ayarı yedeğe girmez.", "Ayarları Yedekle");
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Yedek alınamadı: " + ex.Message, "Ayarları Yedekle", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        void RestoreSettings()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "Geri yüklenecek ayar yedeği";
                d.Filter = "Ses Merkezi ayar yedeği|*" + SesMerkezi.SettingsBackup.Extension;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (MessageBox.Show(this, "Şu anki ayarların yerine yedekteki ayarlar gelecek ve program yeniden açılacak.\n\nDevam edilsin mi?",
                    "Yedeği Geri Yükle", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                try
                {
                    SaveSettings();
                    SesMerkezi.SettingsBackup.ImportFrom(d.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Geri yüklenemedi: " + ex.Message, "Yedeği Geri Yükle", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            SesMerkezi.SafeFile.Frozen = true; // kapanırken eski ayarlar yedeğin üstüne yazılmasın
            SesMerkezi.Program.RestartRequested = true;
            BeginInvoke((MethodInvoker)delegate { ExitApp(); });
        }

        // Kurulum durumlarını günceller. Güvenlik duvarı kontrolü arka planda yapılır.
        void RefreshHelpChecks()
        {
            bool rdp = IsRdpEnabled();
            lblRdpState.Text = rdp ? "✓ Uzak Masaüstü açık (bu bilgisayara bağlanılabilir)."
                                   : "Uzak Masaüstü kapalı (diğer bilgisayarlardan buna bağlanılamaz).";
            lblRdpState.ForeColor = rdp ? Color.DarkGreen : SystemColors.ControlText;
            btnRdpSetup.Enabled = true;

            bool start = IsWinStart();
            lblStartState.Text = start ? "✓ Windows açılınca otomatik başlıyor." : "Windows açılınca otomatik başlamıyor.";
            lblStartState.ForeColor = start ? Color.DarkGreen : SystemColors.ControlText;
            btnStartSetup.Enabled = !start;

            var ips = new List<string>();
            foreach (IPAddress a in Proto.LocalIPv4()) ips.Add(a.ToString());
            lblHelpInfo.Text = "Bu bilgisayarın adresi: " + (ips.Count > 0 ? string.Join(", ", ips.ToArray()) : "?") +
                               "   Port: " + numSendPort.Value + " (diğer bilgisayarlarla aynı olmalı)";

            if (fwChecking) return;
            fwChecking = true;
            lblFwState.Text = "Güvenlik duvarı: kontrol ediliyor...";
            lblFwState.ForeColor = SystemColors.ControlText;
            string exe = Application.ExecutablePath;
            ThreadPool.QueueUserWorkItem(delegate
            {
                int st = FirewallInfo.Check(exe);
                try { BeginInvoke((MethodInvoker)delegate { ShowFirewallState(st); }); } catch { }
            });
        }

        void ShowFirewallState(int st)
        {
            fwChecking = false;
            switch (st)
            {
                case FirewallInfo.Ok:
                    lblFwState.Text = "✓ Güvenlik duvarı izni var.";
                    lblFwState.ForeColor = Color.DarkGreen;
                    break;
                case FirewallInfo.Blocked:
                    lblFwState.Text = "✗ Güvenlik duvarı bu programı ENGELLİYOR. \"Tek Tuşla Kur\"a bas.";
                    lblFwState.ForeColor = Color.Firebrick;
                    break;
                case FirewallInfo.Missing:
                    lblFwState.Text = "✗ Güvenlik duvarı izni yok. \"Tek Tuşla Kur\"a bas.";
                    lblFwState.ForeColor = Color.Firebrick;
                    break;
                default:
                    lblFwState.Text = "Güvenlik duvarı durumu okunamadı. Emin değilsen \"Tek Tuşla Kur\"a bas.";
                    lblFwState.ForeColor = SystemColors.ControlText;
                    break;
            }
            // Açılışta bir kez uyar (izin yoksa ya da engelleniyorsa)
            if ((st == FirewallInfo.Missing || st == FirewallInfo.Blocked) && !fwWarned)
            {
                fwWarned = true;
                tray.ShowBalloonTip(8000, "Ses Merkezi - Kurulum",
                    (st == FirewallInfo.Blocked ? "Güvenlik duvarı bu programı engelliyor." : "Güvenlik duvarı izni eksik.") +
                    " Diğer bilgisayarlarla bağlantı için Yardım sekmesinde \"Tek Tuşla Kur\"a bas.", ToolTipIcon.Warning);
            }
        }

        // ------------------------------------------------------------ Ağ sekmesi
        void BuildNetTab()
        {
            TabPage p = new TabPage("Ağ");
            tabs.TabPages.Add(p);
            tabNet = p;

            btnScan = MakeButton(p, "Ağı Tara", 8, 8, 110, 28);
            lblNetState = MakeLabel(p, "Ağdaki cihazları görmek için \"Ağı Tara\"ya bas.", 126, 14, 320, 20);
            lblNetState.ForeColor = SystemColors.GrayText;

            lvNet = new ListView();
            lvNet.View = View.Details;
            lvNet.FullRowSelect = true;
            lvNet.MultiSelect = false;
            lvNet.HideSelection = false;
            lvNet.SetBounds(8, 42, 440, 250);
            lvNet.Columns.Add("Cihaz", 150);
            lvNet.Columns.Add("IP adresi", 100);
            lvNet.Columns.Add("Ses Merkezi durumu", 180);
            lvNet.Groups.Add(new ListViewGroup("sm", "Ses Merkezi çalışan bilgisayarlar"));
            lvNet.Groups.Add(new ListViewGroup("other", "Ağdaki diğer cihazlar"));
            p.Controls.Add(lvNet);

            lblNetDetail = MakeLabel(p, "", 8, 298, 440, 74);

            btnRdp = MakeButton(p, "Uzak Masaüstü", 8, 378, 140, 30);
            btnSetTarget = MakeButton(p, "Ses gönderim hedefi yap", 152, 378, 146, 30);
            btnSetRemote = MakeButton(p, "Al / Klavye için seç", 302, 378, 146, 30);
            Label hint = MakeLabel(p, "Çift tıklayınca Uzak Masaüstü açılır. \"Ses gönderim hedefi\": bu bilgisayarın sesi seçilen cihaza gider. " +
                                      "\"Al / Klavye için seç\": seçilen cihazın gönderimini buradan yönetir, klavye/fare oraya geçer.", 8, 412, 440, 46);
            hint.ForeColor = SystemColors.GrayText;
            SetNetButtons(null);

            btnScan.Click += delegate { StartNetScan(); };
            lvNet.SelectedIndexChanged += delegate { NetDevice d = SelectedNet(); lblNetDetail.Text = NetDetailText(d); SetNetButtons(d); };
            lvNet.DoubleClick += delegate { NetDevice d = SelectedNet(); if (d != null && !d.IsSelf) OpenRdp(d); };
            btnRdp.Click += delegate { NetDevice d = SelectedNet(); if (d != null) OpenRdp(d); };
            btnSetTarget.Click += delegate { NetDevice d = SelectedNet(); if (d != null) UseAsTarget(d); };
            btnSetRemote.Click += delegate { NetDevice d = SelectedNet(); if (d != null) UseAsRemote(d); };

            // Sekme açıkken Ses Merkezi durumları birkaç saniyede bir yenilenir
            netTimer = new System.Windows.Forms.Timer();
            netTimer.Interval = 5000;
            netTimer.Tick += delegate { if (Visible && tabs.SelectedTab == tabNet) RefreshNetStatus(); };
            netTimer.Start();
            tabs.SelectedIndexChanged += delegate
            {
                if (tabs.SelectedTab == tabNet && !netScannedOnce && !scanning) StartNetScan();
            };
        }

        string NetDetailText(NetDevice d)
        {
            if (d == null) return "";
            string warn = PortWarning(d);
            return warn != null ? "⚠ " + warn : d.Details;
        }

        NetDevice SelectedNet()
        {
            if (lvNet.SelectedItems.Count == 0) return null;
            return lvNet.SelectedItems[0].Tag as NetDevice;
        }

        void SetNetButtons(NetDevice d)
        {
            bool ok = d != null && !d.IsSelf;
            btnRdp.Enabled = ok;
            btnSetTarget.Enabled = ok;
            btnSetRemote.Enabled = ok;
        }

        // Diğer bilgisayarın port ayarı farklı olsa da bulunabilsin diye birkaç kontrol portuna sorulur
        int[] NetCtlPorts
        {
            get
            {
                var l = new List<int>();
                foreach (int pt in new int[] { (int)numSendPort.Value + 1, (int)numRecvPort.Value + 1, Proto.DefaultPort + 1 })
                    if (!l.Contains(pt)) l.Add(pt);
                return l.ToArray();
            }
        }

        // Port uyuşmazlığı varsa açıklaması, yoksa null
        string PortWarning(NetDevice d)
        {
            if (d == null || d.IsSelf || !d.HasSM || d.RecvPort == 0) return null;
            int mySend = (int)numSendPort.Value, myRecv = (int)numRecvPort.Value;
            if (mySend != d.RecvPort)
                return "Port uyuşmuyor: bu bilgisayar sesi " + mySend + " portuna gönderiyor, " + d.DisplayName + " ise " + d.RecvPort +
                       " portunda dinliyor. İki taraftaki port numaraları aynı olmalı (ses, klavye/fare ve dosya aktarımı bu numaraya göre çalışır).";
            if (myRecv != d.SendPort)
                return "Port uyuşmuyor: bu bilgisayar " + myRecv + " portunda dinliyor, " + d.DisplayName + " ise " + d.SendPort +
                       " portuna gönderiyor. İki taraftaki port numaraları aynı olmalı.";
            return null;
        }

        void StartNetScan()
        {
            if (scanning) return;
            scanning = true;
            netScannedOnce = true;
            btnScan.Enabled = false;
            lblNetState.Text = "Ağ taranıyor...";
            int[] port = NetCtlPorts;
            Thread t = new Thread(delegate()
            {
                List<NetDevice> list;
                try
                {
                    list = NetScanner.Scan(port, delegate(string msg)
                    {
                        try { BeginInvoke((MethodInvoker)delegate { lblNetState.Text = msg; }); } catch { }
                    });
                }
                catch { list = new List<NetDevice>(); }
                try { BeginInvoke((MethodInvoker)delegate { OnNetScanned(list); }); } catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        void OnNetScanned(List<NetDevice> list)
        {
            scanning = false;
            btnScan.Enabled = true;
            netDevices = list;
            int sm = 0;
            foreach (NetDevice d in list) if (d.HasSM) sm++;
            lblNetState.Text = list.Count + " cihaz bulundu, " + sm + " tanesinde Ses Merkezi çalışıyor.";
            FillNetList();
        }

        void FillNetList()
        {
            string selIp = null;
            NetDevice sel = SelectedNet();
            if (sel != null) selIp = sel.Ip.ToString();
            lvNet.BeginUpdate();
            lvNet.Items.Clear();
            foreach (NetDevice d in netDevices)
            {
                string warn = PortWarning(d);
                var it = new ListViewItem(new string[] { d.DisplayName, d.Ip.ToString(), (warn != null ? "⚠ PORT UYUŞMUYOR · " : "") + d.ShortStatus });
                it.Tag = d;
                it.Group = lvNet.Groups[d.HasSM ? 0 : 1];
                if (d.HasSM) it.ForeColor = warn != null ? Color.OrangeRed : Color.DarkGreen;
                if (d.IsSelf) it.ForeColor = SystemColors.GrayText;
                lvNet.Items.Add(it);
                if (selIp != null && selIp == d.Ip.ToString()) it.Selected = true;
            }
            lvNet.EndUpdate();
            NetDevice now = SelectedNet();
            lblNetDetail.Text = NetDetailText(now);
            SetNetButtons(now);
        }

        // Sadece Ses Merkezi durumlarını sorar (tam tarama yapmadan)
        void RefreshNetStatus()
        {
            if (scanning || netRefreshing || netDevices.Count == 0) return;
            netRefreshing = true;
            int[] port = NetCtlPorts;
            var known = new List<IPAddress>();
            foreach (NetDevice d in netDevices) if (d.HasSM) known.Add(d.Ip);
            Thread t = new Thread(delegate()
            {
                Dictionary<string, NetDevice> sm = NetScanner.QuerySesMerkezi(port, known, 1200);
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        netRefreshing = false;
                        bool changed = false;
                        foreach (NetDevice d in netDevices)
                        {
                            NetDevice n;
                            if (sm.TryGetValue(d.Ip.ToString(), out n))
                            {
                                if (!d.HasSM || d.Flags != n.Flags || d.Name != n.Name || d.RecvPort != n.RecvPort || d.SendPort != n.SendPort) changed = true;
                                d.HasSM = true; d.Flags = n.Flags; d.Name = n.Name; d.RecvPort = n.RecvPort; d.SendPort = n.SendPort;
                                sm.Remove(d.Ip.ToString());
                            }
                            else if (d.HasSM && !d.IsSelf) { d.HasSM = false; d.Flags = 0; changed = true; }
                        }
                        foreach (NetDevice n in sm.Values) { netDevices.Add(n); changed = true; } // yeni açılanlar
                        if (changed) FillNetList();
                    });
                }
                catch { netRefreshing = false; }
            });
            t.IsBackground = true;
            t.Start();
        }

        void OpenRdp(NetDevice d)
        {
            if (d.IsSelf) return;
            if (d.HasSM && !d.Has(NetFlags.Rdp))
            {
                DialogResult r = MessageBox.Show(this,
                    d.DisplayName + " bilgisayarında Uzak Masaüstü kapalı görünüyor.\n" +
                    "(O bilgisayarda: Ayarlar → Sistem → Uzak Masaüstü → Açık)\n\nYine de bağlanmayı denensin mi?",
                    "Uzak Masaüstü", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }
            try { Process.Start("mstsc.exe", "/v:" + d.Ip); }
            catch (Exception ex) { MessageBox.Show(this, "Uzak Masaüstü açılamadı: " + ex.Message, "Uzak Masaüstü"); }
        }

        string NetEntry(NetDevice d)
        {
            return (string.IsNullOrEmpty(d.Name) ? "" : d.Name + " - ") + d.Ip;
        }

        void UseAsTarget(NetDevice d)
        {
            cbTarget.Text = NetEntry(d);
            SaveSettings();
            lblNetState.Text = "Gönder sekmesinde hedef: " + NetEntry(d) + (sender.Running ? " (yeniden başlatınca geçerli olur)" : "");
            if (d.HasSM && !d.Has(NetFlags.Listening))
                lblNetState.Text += " — o bilgisayarda dinleme kapalı.";
        }

        void UseAsRemote(NetDevice d)
        {
            cbRemote.Text = NetEntry(d);
            remoteDirty = true;
            SaveSettings();
            lblNetState.Text = "Al sekmesinde diğer bilgisayar: " + NetEntry(d) +
                (chkRemote.Checked ? "" : " — Ayarlar'da \"Uzaktan kontrol\"ü de işaretle.");
        }

        // Diğer bilgisayarlara bildirilen durum (UI iş parçacığında güncellenir)
        void UpdateNetFlags()
        {
            int f = 0;
            if (receiver.Running)
            {
                f |= NetFlags.Listening;
                if (receiver.LastSender != null && Environment.TickCount - receiver.LastPacketTick < 2000) f |= NetFlags.AudioIn;
            }
            if (sender.Running) { f |= NetFlags.Sending; if (sender.Paused) f |= NetFlags.SendPaused; }
            if (chkInput.Checked) f |= NetFlags.Input;
            if (chkInput.Checked && chkFiles.Checked) f |= NetFlags.Files;
            if (mic.MicEnabled) f |= NetFlags.Mic;
            if (remoteControlled) f |= NetFlags.Controlled;
            if (rdpCheckTick == 0 || Environment.TickCount - rdpCheckTick > 30000)
            {
                rdpCheckTick = Environment.TickCount;
                rdpEnabled = IsRdpEnabled();
            }
            if (rdpEnabled) f |= NetFlags.Rdp;
            netFlags = f;
            netRecvPort = (int)numRecvPort.Value;
            netSendPort = (int)numSendPort.Value;
        }

        static bool IsRdpEnabled()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server"))
                {
                    if (k == null) return false;
                    object v = k.GetValue("fDenyTSConnections");
                    return v is int && (int)v == 0;
                }
            }
            catch { return false; }
        }

        // ------------------------------------------------------------ Dosya aktarımı
        // Diğer bilgisayar dosya teklif etti (kullanıcı şu an bu bilgisayarda)
        void HandleOffer(FileOffer offer, IPAddress peer)
        {
            if (!chkFiles.Checked || !chkInput.Checked) return;
            string size = FileTransfer.FormatSize(offer.Total);
            string what = offer.Count + " dosya, " + size;
            long askBytes = (long)numFileAsk.Value * 1024 * 1024;
            if (offer.Total >= askBytes)
            {
                DialogResult r = MessageBox.Show(
                    "Diğer bilgisayardan dosya kopyalanacak:\n\n" + offer.Name + "\n(" + what + ")\n\nAktarılsın mı?",
                    "Ses Merkezi - Dosya aktarımı", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button1, MessageBoxOptions.DefaultDesktopOnly);
                if (r != DialogResult.Yes) return;
            }
            if (curDownload != null) curDownload.Cancel = true; // yeni teklif eskisinin yerini alır

            FileDownload d = new FileDownload();
            d.Total = offer.Total;
            curDownload = d;
            lastShownPct = -100;
            int port = (int)numSendPort.Value + 3;
            int pct = (int)numFileLimit.Value;
            long id = offer.Id;
            Thread t = new Thread(delegate()
            {
                FileTransfer.RunDownload(d, peer, port, id, pct);
                try { BeginInvoke((MethodInvoker)delegate { OnDownloadDone(d); }); } catch { }
            });
            t.IsBackground = true;
            t.Start();
            mic.ShowOsdMessage("Dosya aktarılıyor: " + what, Color.FromArgb(90, 170, 255));
            InputStatus("Dosya aktarılıyor: " + offer.Name + " (" + what + ")", false);
            fileTimer.Start();
        }

        // İlerleme: her %10'da bir ekranda gösterir (film izlerken sürekli rahatsız etmesin)
        void UpdateDownload()
        {
            FileDownload d = curDownload;
            if (d == null || d.Done) { fileTimer.Stop(); return; }
            long got = Interlocked.Read(ref d.Received);
            int pct = d.Total > 0 ? (int)(got * 100 / d.Total) : 0;
            string text = "Dosya aktarılıyor %" + pct + " (" + FileTransfer.FormatSize(got) + " / " + FileTransfer.FormatSize(d.Total) + ")";
            InputStatus(text, false);
            if (pct >= lastShownPct + 10)
            {
                lastShownPct = pct - pct % 10;
                mic.ShowOsdMessage(text, Color.FromArgb(90, 170, 255));
            }
        }

        void OnDownloadDone(FileDownload d)
        {
            if (d != curDownload) return; // yerine yenisi başladı
            curDownload = null;
            fileTimer.Stop();
            if (d.Error != null)
            {
                InputStatus("Dosya aktarımı yapılmadı: " + d.Error, true);
                mic.ShowOsdMessage("Dosya aktarımı yapılmadı", Color.FromArgb(255, 90, 90));
                if (!d.Cancel) tray.ShowBalloonTip(5000, "Ses Merkezi - Dosya aktarımı", d.Error, ToolTipIcon.Warning);
                return;
            }
            if (d.TopItems.Count == 0) { InputStatus("Aktarılacak dosya yoktu.", false); return; }
            if (FileTransfer.PutOnClipboard(d.TopItems))
            {
                InputStatus("Dosyalar hazır: istediğin klasörde Ctrl+V ile yapıştır.", false);
                mic.ShowOsdMessage("DOSYALAR HAZIR - Ctrl+V ile yapıştır", Color.FromArgb(90, 220, 120));
            }
            else
            {
                InputStatus("Dosyalar alındı ama panoya konamadı. Bulunduğu yer: " + FileTransfer.IncomingRoot, true);
            }
        }

        void CancelDownload()
        {
            FileDownload d = curDownload;
            if (d != null) d.Cancel = true;
        }

        // ------------------------------------------------------------ Mikrofon sekmesi
        void BuildMicTab()
        {
            tabMic = new TabPage("Mikrofon");
            tabs.TabPages.Add(tabMic);
            micPanel = new MicMuter.MicSettingsPanel(mic.Config);
            micPanel.Dock = DockStyle.Fill;
            tabMic.Controls.Add(micPanel);

            micPanel.CaptureStarted += delegate { BeginCapture(); };
            micPanel.CaptureEnded += delegate { EndCapture(); };
            micPanel.SaveRequested += delegate { SaveMic(); };
            micPanel.ConflictCheck = delegate(uint mods, Keys key)
            {
                if (!chkHotkey.Checked) return null;
                HotkeyBox[] boxes = { hkMute, hkUp, hkDown, hkInput, hkEdge };
                string[] names = { "Köprü sesini kapat/aç", "Köprü ses artır", "Köprü ses azalt", "Klavye/fare geçişi", "Kenardan geçiş" };
                for (int i = 0; i < boxes.Length; i++)
                    if (boxes[i].Vk != 0 && (uint)boxes[i].Mods == mods && boxes[i].Vk == (int)key) return names[i];
                return null;
            };
            mic.ConfigChanged += delegate { micPanel.SetPttCorner(mic.Config.PttIconCorner); };
        }

        void SaveMic()
        {
            EndCapture();
            mic.FinishOverlayEditing();
            MicMuter.Settings s = micPanel.BuildResult(mic.Config);
            if (s == null) return;
            mic.ApplySettings(s);
            micPanel.LoadFrom(mic.Config);
            micPanel.MarkSaved();
            // Mikrofon kısayolu değiştiyse köprü kısayollarının çakışma durumu da yenilensin
            if (chkHotkey.Checked) { UnregisterHotkeys(); RegisterHotkeys(); }
        }

        void TrayToggleSend()
        {
            if (sender.Running) { StopSend(); return; }
            if (cbTarget.Text.Trim().Length == 0)
            {
                ShowFromTray();
                tabs.SelectedTab = tabSend;
                lblSendStatus.Text = "Önce alıcı bilgisayarın IP adresini yaz ya da \"Ağda Bul\"a bas.";
                return;
            }
            StartSend();
        }

        // Tepsi simgesinin köşesindeki köprü noktası ve ipucu yazısı
        void UpdateTrayOnly()
        {
            int st = 0;
            string t = null;
            if (sender.Running)
            {
                long b = Interlocked.Read(ref sender.BytesSent);
                bool flowing = b != trayLastBytes;
                trayLastBytes = b;
                t = flowing ? "Köprü: ses gönderiliyor" : "Köprü: gönderim açık";
                st = flowing ? 2 : 1;
            }
            if (receiver.Running)
            {
                bool active = receiver.LastSender != null && Environment.TickCount - receiver.LastPacketTick < 2000;
                t = active ? "Köprü: ses geliyor" : "Köprü: dinleniyor";
                if (active) st = 2; else if (st == 0) st = 1;
            }
            if (IsMuted) { st = 3; t = "Köprü: SES KAPALI"; }
            mic.SetBridgeStatus(st, t);
            UpdateNetFlags();
        }

        void HideToTray()
        {
            EndCapture();
            Hide();
            timer.Interval = 2000; // gizliyken nadiren güncelle
            UpdateMeterTimer();
            try
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                SetProcessWorkingSetSize(selfProc.Handle, new IntPtr(-1), new IntPtr(-1));
            }
            catch { }
        }

        public void ShowFromTray()
        {
            timer.Interval = 300;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            UpdateMeterTimer();
        }

        // ------------------------------------------------------------ Güvenlik duvarı ve açılış
        void AddFirewallRule()
        {
            List<int> ports = new List<int>();
            foreach (int pt in new int[] { (int)numRecvPort.Value, (int)numRecvPort.Value + 1, (int)numSendPort.Value, (int)numSendPort.Value + 1,
                (int)numRecvPort.Value + MicProto.PortOffset, (int)numSendPort.Value + MicProto.PortOffset })
                if (!ports.Contains(pt)) ports.Add(pt);
            List<string> ps = new List<string>();
            foreach (int pt in ports) ps.Add(pt.ToString());
            List<string> tcp = new List<string>();
            foreach (int pt in new int[] { (int)numRecvPort.Value + 2, (int)numSendPort.Value + 2, (int)numRecvPort.Value + 3, (int)numSendPort.Value + 3 })
                if (!tcp.Contains(pt.ToString())) tcp.Add(pt.ToString());
            // Windows'un bu program için kendiliğinden oluşturduğu kuralları (izin penceresinde "İptal"
            // denince oluşan ENGELLEME kuralları dahil) sil, yerine programa tam izin ver.
            string exe = Application.ExecutablePath;
            string args = "/c netsh advfirewall firewall delete rule name=all dir=in program=\"" + exe + "\" >nul & " +
                "netsh advfirewall firewall add rule name=\"Ses Merkezi\" dir=in action=allow program=\"" + exe + "\" enable=yes profile=any & " +
                "netsh advfirewall firewall delete rule name=\"Ses Koprusu\" >nul & " +
                "netsh advfirewall firewall delete rule name=\"Ses Merkezi Klavye\" >nul & " +
                "netsh advfirewall firewall add rule name=\"Ses Merkezi Klavye\" dir=in action=allow protocol=TCP localport=" +
                string.Join(",", tcp.ToArray()) + " profile=any & " +
                "netsh advfirewall firewall add rule name=\"Ses Koprusu\" dir=in action=allow protocol=UDP localport=" +
                string.Join(",", ps.ToArray()) + " profile=any";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", args);
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process pr = Process.Start(psi))
                {
                    pr.WaitForExit(15000);
                    lblFirewall.Text = pr.HasExited && pr.ExitCode == 0
                        ? "✓ İzin eklendi (program + UDP " + string.Join(", ", ps.ToArray()) + "; TCP " + string.Join(", ", tcp.ToArray()) + ")."
                        : "İzin eklenemedi (kod " + (pr.HasExited ? pr.ExitCode.ToString() : "?") + ").";
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                lblFirewall.Text = "Yönetici izni verilmedi.";
            }
            catch (Exception ex)
            {
                lblFirewall.Text = "Hata: " + ex.Message;
            }
            lblFirewall.ForeColor = SystemColors.ControlText;
            RefreshHelpChecks();
        }

        bool IsWinStart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(RunName) != null;
            }
            catch { return false; }
        }

        void SetWinStart(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" /tray");
                    else k.DeleteValue(RunName, false);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Ayar kaydedilemedi: " + ex.Message, "Ses Köprüsü");
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Çarpıya basınca tepsiye küçül (mikrofon kısayolları hep çalışsın diye program kapanmaz).
            // Tamamen kapatmak için tepsi simgesine sağ tık → Çıkış.
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                if (!closeHintShown)
                {
                    closeHintShown = true;
                    tray.ShowBalloonTip(2000, "Ses Merkezi", "Arka planda çalışmaya devam ediyor. Kapatmak için simgeye sağ tıkla → Çıkış.", ToolTipIcon.Info);
                }
                return;
            }
            SaveSettings();
            timer.Stop();
            meterTimer.Stop();
            UnregisterHotkeys();
            if (sender.Running) sender.Stop();
            if (receiver.Running) receiver.Stop();
            micLink.Shutdown();
            if (control.Running) control.Stop();
            if (remote.Running) remote.Stop();
            if (capture != null && capture.Busy) capture.RequestStop(null);
            if (inputServer.Running) inputServer.Stop();
            CancelDownload();
            if (files.Running) files.Stop();
            try { micPanel.Shutdown(); } catch { }
            try { osd.Close(); } catch { }
            base.OnFormClosing(e);
        }
    }
}
