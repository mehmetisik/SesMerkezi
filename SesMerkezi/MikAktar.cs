// Ses Merkezi - mikrofon aktarma: bir bilgisayarın (oyun PC) mikrofonunu düşük gecikmeyle
// diğer bilgisayara (medya PC) gönderir. Alan taraf sesi seçilen çıkışa verir; bu çıkış
// VB-CABLE'ın "CABLE Input" cihazıysa Discord/OBS orada "CABLE Output"u mikrofon olarak görür.
//
// Ses Köprüsü'nden (Kopru.cs) bağımsızdır: kendi portu (ses portu + 4, UDP), kendi iş parçacıkları
// ve kendi kısa tamponu vardır. Özellik kapalıyken port açılmaz, iş parçacığı ve ses cihazı çalışmaz.
// C# 5 uyumludur.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace SesKoprusu
{
    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }

    // Ses cihazı seçim kutusundaki satır
    class AudioDev
    {
        public string Id, Name;
        public AudioDev(string id, string name) { Id = id; Name = name; }
        public override string ToString() { return Name; }
    }

    // Paket: "SKM1" + sıra no (4) + oturum (2) + boş (2) + 5 ms ses + bir önceki 5 ms'nin kopyası
    // Ses: 48 kHz, tek kanal, 16-bit. Cevap (saniyede bir): "SKMA" + tampon ms (4)
    static class MicProto
    {
        public const int PortOffset = 4;
        public const int Rate = 48000;
        public const int Frame = 240;               // 5 ms
        public const int FrameBytes = Frame * 2;
        public const int Header = 12;
        public const int PacketSize = Header + FrameBytes * 2;
        public static readonly byte[] Magic = Encoding.ASCII.GetBytes("SKM1");
        public static readonly byte[] Ack = Encoding.ASCII.GetBytes("SKMA");
    }

    static class MicDevices
    {
        public const int Render = 0, Capture = 1;

        static MicMuter.IMMDeviceEnumerator Enumerator()
        {
            // Bu nesne programın geri kalanıyla ortaktır; ReleaseComObject ile bırakılmaz (bkz. Kopru.cs)
            return (MicMuter.IMMDeviceEnumerator)(new MicMuter.MMDeviceEnumeratorCom());
        }

        public static List<AudioDev> List(int flow)
        {
            List<AudioDev> list = new List<AudioDev>();
            try
            {
                MicMuter.IMMDeviceCollection col;
                if (Enumerator().EnumAudioEndpoints((MicMuter.EDataFlow)flow, 1, out col) != 0 || col == null) return list;
                int n;
                col.GetCount(out n);
                for (int i = 0; i < n; i++)
                {
                    MicMuter.IMMDevice d;
                    if (col.Item(i, out d) != 0 || d == null) continue;
                    string id;
                    if (d.GetId(out id) == 0) list.Add(new AudioDev(id, MicMuter.Audio.GetName(d)));
                    Marshal.ReleaseComObject(d);
                }
                Marshal.ReleaseComObject(col);
            }
            catch { }
            return list;
        }

        public static string DefaultId(int flow)
        {
            try
            {
                MicMuter.IMMDevice d;
                if (Enumerator().GetDefaultAudioEndpoint((MicMuter.EDataFlow)flow, MicMuter.ERole.eConsole, out d) != 0 || d == null) return null;
                string id;
                int hr = d.GetId(out id);
                Marshal.ReleaseComObject(d);
                return hr == 0 ? id : null;
            }
            catch { return null; }
        }

        public static void Check(int hr, string what)
        {
            if (hr >= 0) return;
            if (hr == unchecked((int)0x80070005))
                throw new Exception("Windows mikrofon iznini vermiyor. Ayarlar → Gizlilik ve güvenlik → Mikrofon → \"Masaüstü uygulamalarının erişmesine izin ver\"i aç.");
            throw new Exception(what + " (hata 0x" + hr.ToString("X8") + ")");
        }

        // Cihazı 48 kHz / 16-bit olarak açar (gerekirse Windows dönüştürür). id boşsa Windows varsayılanı.
        public static IAudioClient Open(int flow, string id, int channels, WaitHandle evt)
        {
            MicMuter.IMMDevice dev;
            string what = flow == Capture ? "Mikrofon" : "Çıkış cihazı";
            MicMuter.IMMDeviceEnumerator en = Enumerator();
            int hr = string.IsNullOrEmpty(id)
                ? en.GetDefaultAudioEndpoint((MicMuter.EDataFlow)flow, MicMuter.ERole.eConsole, out dev)
                : en.GetDevice(id, out dev);
            int state;
            if (hr < 0 || dev == null || dev.GetState(out state) < 0 || state != 1)
                throw new Exception(what + " bulunamadı ya da takılı değil");

            IntPtr fmt = Marshal.AllocHGlobal(18);
            IAudioClient client = null;
            try
            {
                Marshal.WriteInt16(fmt, 0, 1);
                Marshal.WriteInt16(fmt, 2, (short)channels);
                Marshal.WriteInt32(fmt, 4, MicProto.Rate);
                Marshal.WriteInt32(fmt, 8, MicProto.Rate * channels * 2);
                Marshal.WriteInt16(fmt, 12, (short)(channels * 2));
                Marshal.WriteInt16(fmt, 14, 16);
                Marshal.WriteInt16(fmt, 16, 0);

                Guid iid = typeof(IAudioClient).GUID;
                object o;
                Check(dev.Activate(ref iid, 23, IntPtr.Zero, out o), what + " açılamadı");
                client = (IAudioClient)o;
                // EVENTCALLBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY
                int flags = 0x00040000 | unchecked((int)0x80000000) | 0x08000000;
                Check(client.Initialize(0, flags, 200000, 0, fmt, IntPtr.Zero), what + " başlatılamadı");
                Check(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()), what + " başlatılamadı");
                return client;
            }
            catch
            {
                if (client != null) Marshal.ReleaseComObject(client);
                throw;
            }
            finally
            {
                Marshal.FreeHGlobal(fmt);
                Marshal.ReleaseComObject(dev);
            }
        }

        public static object Service(IAudioClient client, Guid iid)
        {
            object o;
            Check(client.GetService(ref iid, out o), "Ses servisi alınamadı");
            return o;
        }
    }

    // ================================================================== Gönderen (oyun PC)
    class MicSender
    {
        readonly string address, deviceId;
        readonly int port;
        volatile bool running;
        Thread thread;
        readonly byte[] pkt = new byte[MicProto.PacketSize];
        readonly byte[] ackBuf = new byte[64];
        int fill;                 // pkt içindeki yarım çerçevede biriken bayt
        uint seq;
        IPEndPoint target;
        Socket sock;

        public int Peak;
        public volatile string Error;
        public long Sent;
        public volatile int LastAckTick, RemoteBufferMs, LastSoundTick;
        public volatile bool GotAck;

        public MicSender(string address, int port, string deviceId)
        {
            this.address = address; this.port = port; this.deviceId = deviceId;
        }

        public void Start()
        {
            running = true;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Priority = ThreadPriority.Highest;
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            if (thread != null) thread.Join(1500);
            thread = null;
        }

        void Run()
        {
            IntPtr mmcss = MmThread.Enter("Pro Audio");
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            Proto.DisableConnReset(sock);
            ushort session = (ushort)new Random().Next(1, 65535);
            Buffer.BlockCopy(MicProto.Magic, 0, pkt, 0, 4);
            pkt[8] = (byte)session; pkt[9] = (byte)(session >> 8);
            try
            {
                while (running)
                {
                    try
                    {
                        if (target == null) target = new IPEndPoint(Proto.Resolve(address), port);
                        CaptureLoop();
                    }
                    catch (Exception ex)
                    {
                        Error = ex.Message;
                        for (int i = 0; i < 20 && running; i++) Thread.Sleep(100);
                    }
                }
            }
            finally
            {
                sock.Close();
                MmThread.Leave(mmcss);
            }
        }

        void CaptureLoop()
        {
            IAudioClient client = null;
            IAudioCaptureClient cap = null;
            AutoResetEvent evt = new AutoResetEvent(false);
            byte[] raw = new byte[MicProto.Rate / 50 * 2];
            try
            {
                bool useDefault = string.IsNullOrEmpty(deviceId);
                string openedId = useDefault ? MicDevices.DefaultId(MicDevices.Capture) : null;
                client = MicDevices.Open(MicDevices.Capture, deviceId, 1, evt);
                cap = (IAudioCaptureClient)MicDevices.Service(client, typeof(IAudioCaptureClient).GUID);
                MicDevices.Check(client.Start(), "Mikrofon başlatılamadı");
                Error = null;
                fill = 0;
                int lastCheck = Environment.TickCount;
                while (running)
                {
                    evt.WaitOne(100);
                    uint avail;
                    MicDevices.Check(cap.GetNextPacketSize(out avail), "Mikrofon bağlantısı kesildi");
                    while (avail > 0 && running)
                    {
                        IntPtr data; uint frames, flags; ulong p1, p2;
                        MicDevices.Check(cap.GetBuffer(out data, out frames, out flags, out p1, out p2), "Mikrofon bağlantısı kesildi");
                        int bytes = (int)frames * 2;
                        if (raw.Length < bytes) raw = new byte[bytes];
                        if ((flags & 2) != 0) Array.Clear(raw, 0, bytes); // Windows "sessiz" diyor
                        else if (bytes > 0) Marshal.Copy(data, raw, 0, bytes);
                        cap.ReleaseBuffer(frames);
                        Push(raw, bytes);
                        MicDevices.Check(cap.GetNextPacketSize(out avail), "Mikrofon bağlantısı kesildi");
                    }
                    ReadAcks();
                    if (useDefault && Environment.TickCount - lastCheck > 2000)
                    {
                        lastCheck = Environment.TickCount;
                        string now = MicDevices.DefaultId(MicDevices.Capture);
                        if (now != null && now != openedId) break; // varsayılan mikrofon değişti: yenisini aç
                    }
                }
                client.Stop();
            }
            finally
            {
                if (cap != null) Marshal.ReleaseComObject(cap);
                if (client != null) Marshal.ReleaseComObject(client);
                evt.Close();
            }
        }

        // Gelen sesi 5 ms'lik parçalara böler; her parça dolunca hemen gönderir.
        internal void Push(byte[] src, int bytes)
        {
            int pos = 0, peak = 0;
            for (int i = 0; i + 1 < bytes; i += 2)
            {
                int v = (short)(src[i] | (src[i + 1] << 8));
                if (v < 0) v = -v;
                if (v > peak) peak = v;
            }
            if (peak > Peak) Peak = peak;
            if (peak > 0) LastSoundTick = Environment.TickCount;
            while (pos < bytes)
            {
                int n = Math.Min(bytes - pos, MicProto.FrameBytes - fill);
                Buffer.BlockCopy(src, pos, pkt, MicProto.Header + fill, n);
                pos += n; fill += n;
                if (fill < MicProto.FrameBytes) break;
                Proto.WriteU32(pkt, 4, seq++);
                try { sock.SendTo(pkt, target); Interlocked.Increment(ref Sent); }
                catch (SocketException) { }
                // Bu parça, sonraki pakette yedek olarak gider
                Buffer.BlockCopy(pkt, MicProto.Header, pkt, MicProto.Header + MicProto.FrameBytes, MicProto.FrameBytes);
                fill = 0;
            }
        }

        void ReadAcks()
        {
            try
            {
                while (sock.Available > 0)
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int len = sock.ReceiveFrom(ackBuf, ref from);
                    if (len < 8 || !Proto.StartsWith(ackBuf, len, MicProto.Ack)) continue;
                    if (!((IPEndPoint)from).Address.Equals(target.Address)) continue;
                    RemoteBufferMs = (int)Proto.ReadU32(ackBuf, 4);
                    LastAckTick = Environment.TickCount;
                    GotAck = true;
                }
            }
            catch (SocketException) { }
        }
    }

    // ================================================================== Alan (medya PC)
    class MicReceiver
    {
        readonly string address, deviceId;
        readonly int port, startMs, maxMs;
        volatile bool running;
        Socket sock;
        Thread netThread, playThread;
        readonly AutoResetEvent wake = new AutoResetEvent(false);

        public volatile int Volume = 100;
        public volatile int TargetMs;
        public volatile int BufferedMs, QueuedMs;
        public int Peak;
        public long Packets, Lost, Recovered, Underruns, Dropped;
        public volatile string Error, Sender, Rejected;
        public volatile int LastPacketTick;
        public volatile bool GotPacket;

        readonly object sync = new object();
        readonly short[] ring = new short[1 << 14]; // ~340 ms
        int head, count;
        bool buffering = true;
        double pos = 1.0, ema = -1;
        int prev, next;
        volatile bool glitch;
        volatile int glitchTick;
        volatile int openTick;       // çıkış cihazının açıldığı an
        int floorMs, lastRaise, lastLower;
        bool lowered;                // son değişiklik küçültme miydi

        // startMs: ilk tampon; maxMs: tamponun büyüyebileceği en yüksek değer (gecikme bunun üstüne çıkmaz)
        public MicReceiver(string address, int port, string deviceId, int startMs, int maxMs)
        {
            this.address = address; this.port = port; this.deviceId = deviceId;
            this.startMs = startMs; this.maxMs = maxMs;
            TargetMs = floorMs = startMs;
        }

        public bool Active { get { return GotPacket && Environment.TickCount - LastPacketTick < 1000; } }

        public void Start()
        {
            sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try { sock.Bind(new IPEndPoint(IPAddress.Any, port)); }
            catch { sock.Close(); throw; }
            Proto.DisableConnReset(sock);
            sock.ReceiveTimeout = 500;
            running = true;
            lastRaise = lastLower = Environment.TickCount;
            netThread = new Thread(NetLoop);
            netThread.IsBackground = true; netThread.Priority = ThreadPriority.Highest; netThread.Start();
            playThread = new Thread(PlayThread);
            playThread.IsBackground = true; playThread.Priority = ThreadPriority.Highest;
            playThread.SetApartmentState(ApartmentState.MTA);
            playThread.Start();
        }

        public void Stop()
        {
            running = false;
            try { sock.Close(); } catch { }
            wake.Set();
            if (netThread != null) netThread.Join(1500);
            if (playThread != null) playThread.Join(1500);
            netThread = playThread = null;
        }

        void NetLoop()
        {
            byte[] d = new byte[2048];
            byte[] ack = new byte[8];
            Buffer.BlockCopy(MicProto.Ack, 0, ack, 0, 4);
            IPAddress allowed = null;
            int lastResolve = 0, lastAck = 0, lastSession = -1;
            uint lastSeq = 0;
            while (running)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int len;
                if (allowed == null && (lastResolve == 0 || Environment.TickCount - lastResolve > 5000))
                {
                    lastResolve = Environment.TickCount;
                    try { allowed = Proto.Resolve(address); } catch { }
                }
                try { len = sock.ReceiveFrom(d, ref from); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                catch (Exception) { if (!running) break; continue; }

                if (len != MicProto.PacketSize || !Proto.StartsWith(d, len, MicProto.Magic)) continue;
                IPAddress ip = ((IPEndPoint)from).Address;
                if (allowed == null || !allowed.Equals(ip)) { Rejected = ip.ToString(); continue; }
                Rejected = null;

                uint seq = Proto.ReadU32(d, 4);
                int session = d[8] | (d[9] << 8);
                bool recover = false;
                if (session == lastSession)
                {
                    int diff = (int)(seq - lastSeq);
                    if (diff <= 0) continue; // geç kalan ya da tekrar gelen paket
                    if (diff > 1)
                    {
                        recover = true;
                        Interlocked.Increment(ref Recovered);
                        if (diff > 2) Interlocked.Add(ref Lost, diff - 2);
                    }
                }
                lastSession = session;
                lastSeq = seq;

                int now = Environment.TickCount;
                if (Sender == null || !GotPacket) Sender = ip.ToString();
                LastPacketTick = now;
                GotPacket = true;
                Interlocked.Increment(ref Packets);
                Adapt(now);

                lock (sync)
                {
                    if (recover) Write(d, MicProto.Header + MicProto.FrameBytes);
                    Write(d, MicProto.Header);
                }
                wake.Set(); // çıkış kapalıysa açılsın

                if (now - lastAck > 1000)
                {
                    lastAck = now;
                    Proto.WriteU32(ack, 4, (uint)Math.Max(0, BufferedMs));
                    try { sock.SendTo(ack, from); } catch { }
                }
            }
        }

        // Kesinti olunca tamponu 5 ms büyüt; bir dakika sorunsuz geçerse 5 ms küçült.
        // Küçültmek yeniden kesintiye yol açtıysa bir daha o değerin altına inme.
        void Adapt(int now)
        {
            if (glitch)
            {
                glitch = false;
                if (now - glitchTick < 300) // ses akarken oldu (gönderim durduğu için değil)
                {
                    TargetMs = Math.Min(maxMs, TargetMs + 5);
                    if (lowered && now - lastLower < 60000) floorMs = TargetMs;
                    lowered = false;
                    lastRaise = now;
                }
            }
            else if (TargetMs > floorMs && now - lastRaise > 60000 && now - lastLower > 60000)
            {
                TargetMs = Math.Max(floorMs, TargetMs - 5);
                lowered = true;
                lastLower = now;
            }
        }

        void Write(byte[] src, int off)
        {
            int mask = ring.Length - 1;
            for (int i = 0; i < MicProto.Frame; i++, off += 2)
            {
                if (count == ring.Length) { head = (head + 1) & mask; count--; }
                ring[(head + count) & mask] = (short)(src[off] | (src[off + 1] << 8));
                count++;
            }
        }

        // frames kadar stereo kare üretir
        internal void Fill(byte[] buf, int frames)
        {
            int made = 0, peak = 0, last = 0, vol = Volume, o = 0;
            lock (sync)
            {
                int mask = ring.Length - 1;
                double level = count * 1000.0 / MicProto.Rate;
                int target = TargetMs;
                if (buffering && level >= target) { buffering = false; pos = 1.0; ema = -1; prev = next = 0; }
                if (!buffering)
                {
                    if (level > target + 25) // birikme: gecikme büyümesin diye fazlayı at
                    {
                        int drop = count - target * MicProto.Rate / 1000;
                        head = (head + drop) & mask; count -= drop;
                        Interlocked.Increment(ref Dropped);
                        level = target; ema = -1;
                    }
                    if (ema < 0) ema = level;
                    ema += (level - ema) * 0.02;
                    // İki bilgisayarın saat farkını hızı en çok binde 5 değiştirerek kapat
                    double adj = Math.Max(-0.005, Math.Min(0.005, (ema - target) * 0.0005));
                    double step = 1.0 + adj;
                    for (; made < frames; made++)
                    {
                        bool ok = true;
                        while (pos >= 1.0)
                        {
                            if (count == 0) { ok = false; break; }
                            prev = next; next = ring[head];
                            head = (head + 1) & mask; count--;
                            pos -= 1.0;
                        }
                        if (!ok) break;
                        int v = prev + (int)((next - prev) * pos);
                        if (vol != 100)
                        {
                            v = v * vol / 100;
                            if (v > 32767) v = 32767; else if (v < -32768) v = -32768;
                        }
                        int a = v < 0 ? -v : v;
                        if (a > peak) peak = a;
                        last = v;
                        buf[o] = buf[o + 2] = (byte)v; buf[o + 1] = buf[o + 3] = (byte)(v >> 8);
                        o += 4;
                        pos += step;
                    }
                    if (made < frames)
                    {
                        buffering = true;
                        Interlocked.Increment(ref Underruns);
                        glitchTick = Environment.TickCount;
                        // Cihaz yeni açılırken olan kesinti tamponu büyütmesin
                        if (glitchTick - openTick > 500) glitch = true;
                    }
                }
                BufferedMs = count * 1000 / MicProto.Rate;
            }
            if (peak > Peak) Peak = peak;
            if (made < frames)
            {
                // Ani kesilme yerine kısa sönümleme (tık sesini önler)
                int fade = Math.Min(64, frames - made);
                for (int i = 0; i < fade; i++, o += 4)
                {
                    int v = last * (fade - i) / (fade + 1);
                    buf[o] = buf[o + 2] = (byte)v; buf[o + 1] = buf[o + 3] = (byte)(v >> 8);
                }
                Array.Clear(buf, o, frames * 4 - o);
            }
        }

        void PlayThread()
        {
            IntPtr mmcss = MmThread.Enter("Pro Audio");
            try
            {
                while (running)
                {
                    // Ses gelmiyorsa çıkış cihazı kapalı durur, işlemci kullanılmaz
                    if (!Active) { wake.WaitOne(1000); if (!Active) continue; }
                    try { PlayLoop(); }
                    catch (Exception ex)
                    {
                        Error = ex.Message;
                        for (int i = 0; i < 20 && running; i++) Thread.Sleep(100);
                    }
                }
            }
            finally { MmThread.Leave(mmcss); }
        }

        void PlayLoop()
        {
            IAudioClient client = null;
            IAudioRenderClient ren = null;
            AutoResetEvent evt = new AutoResetEvent(false);
            try
            {
                client = MicDevices.Open(MicDevices.Render, deviceId, 2, evt);
                uint total;
                MicDevices.Check(client.GetBufferSize(out total), "Çıkış cihazı başlatılamadı");
                long period, minPeriod;
                client.GetDevicePeriod(out period, out minPeriod);
                int periodFrames = Math.Max(MicProto.Frame, (int)(period * MicProto.Rate / 10000000));
                int keep = Math.Min((int)total, periodFrames * 2); // Windows'ta bekleyen ses: iki periyot (~20 ms)
                ren = (IAudioRenderClient)MicDevices.Service(client, typeof(IAudioRenderClient).GUID);
                byte[] buf = new byte[(int)total * 4];
                lock (sync) { head = count = 0; buffering = true; } // cihaz açılırken biriken eski sesi çalma
                Feed(client, ren, buf, keep);
                MicDevices.Check(client.Start(), "Çıkış cihazı başlatılamadı");
                openTick = Environment.TickCount;
                Error = null;
                while (running && Active)
                {
                    evt.WaitOne(100);
                    Feed(client, ren, buf, keep);
                }
                client.Stop();
            }
            finally
            {
                if (ren != null) Marshal.ReleaseComObject(ren);
                if (client != null) Marshal.ReleaseComObject(client);
                evt.Close();
            }
        }

        void Feed(IAudioClient client, IAudioRenderClient ren, byte[] buf, int keep)
        {
            uint pad;
            MicDevices.Check(client.GetCurrentPadding(out pad), "Çıkış cihazı bağlantısı kesildi");
            int n = keep - (int)pad;
            if (n <= 0) return;
            IntPtr data;
            MicDevices.Check(ren.GetBuffer((uint)n, out data), "Çıkış cihazı bağlantısı kesildi");
            Fill(buf, n);
            Marshal.Copy(buf, 0, data, n * 4);
            ren.ReleaseBuffer((uint)n, 0);
            QueuedMs = keep * 1000 / MicProto.Rate;
        }
    }

    // ================================================================== "Mik Aktar" sekmesi
    class MicLinkPanel : Panel
    {
        readonly Settings settings;
        readonly Func<int> sendPort, recvPort; // Gönder / Al sekmelerindeki port numaraları
        readonly CheckBox chkOn;
        readonly RadioButton rbSend, rbRecv;
        readonly ComboBox cbPeer, cbDev, cbNet;
        readonly Button btnFind;
        readonly Label lblDev, lblNet, lblVolHead, lblVol, lblStatus, lblWarn, lblHint;
        readonly TrackBar tbVol;
        readonly LevelMeter meter;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        bool loading = true;
        int lastText, lastWarn;
        string runKey, startError;
        MicSender sender;
        MicReceiver receiver;

        public MicLinkPanel(Settings settings, Func<int> sendPort, Func<int> recvPort)
        {
            this.settings = settings; this.sendPort = sendPort; this.recvPort = recvPort;

            AddLabel("Bir bilgisayarın mikrofonunu diğerindeki Discord, OBS gibi programlarda kullan. " +
                     "Kapalıyken hiç çalışmaz.", 12, 10, 430, 34);
            chkOn = new CheckBox { Text = "Mikrofon aktarmayı etkinleştir", Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
            chkOn.SetBounds(12, 48, 430, 24);
            rbSend = new RadioButton { Text = "Bu bilgisayarın mikrofonunu GÖNDER (oyun PC)", Checked = true };
            rbSend.SetBounds(30, 76, 410, 22);
            rbRecv = new RadioButton { Text = "Diğer bilgisayarın mikrofonunu AL (medya PC)" };
            rbRecv.SetBounds(30, 100, 410, 22);

            AddLabel("Diğer bilgisayar:", 12, 135, 100, 20);
            cbPeer = new ComboBox();
            cbPeer.SetBounds(116, 132, 244, 24);
            btnFind = new Button { Text = "Bul" };
            btnFind.SetBounds(368, 130, 72, 28);

            lblDev = AddLabel("Mikrofon:", 12, 169, 100, 20);
            cbDev = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            cbDev.SetBounds(116, 166, 244, 24);
            Button btnRefresh = new Button { Text = "Yenile" };
            btnRefresh.SetBounds(368, 164, 72, 28);

            lblNet = AddLabel("Ağ bağlantısı:", 12, 203, 100, 20);
            cbNet = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            cbNet.Items.AddRange(new object[] { "Kablolu (en düşük gecikme)", "Wi-Fi (takılmaya dayanıklı)" });
            cbNet.SetBounds(116, 200, 244, 24);

            lblVolHead = AddLabel("Ses düzeyi:", 12, 239, 100, 20);
            tbVol = new TrackBar { AutoSize = false, Minimum = 0, Maximum = 300, TickFrequency = 50, SmallChange = 5, LargeChange = 25, Value = 100 };
            tbVol.SetBounds(110, 233, 256, 32);
            lblVol = AddLabel("%100", 370, 239, 70, 20);

            meter = new LevelMeter();
            meter.SetBounds(12, 272, 428, 14);
            lblStatus = AddLabel("", 12, 292, 428, 52);
            lblWarn = AddLabel("", 12, 346, 428, 50);
            lblWarn.ForeColor = Color.Firebrick;
            lblHint = AddLabel("", 12, 398, 428, 66);
            lblHint.ForeColor = SystemColors.GrayText;
            Controls.AddRange(new Control[] { chkOn, rbSend, rbRecv, cbPeer, btnFind, cbDev, btnRefresh, cbNet, tbVol, meter });

            rbRecv.Checked = settings.GetInt("mik_rol", 0) == 1;
            foreach (string s in settings.Get("uzaklar", "").Split('|')) AddPeer(s);
            foreach (string s in settings.Get("hedefler", "").Split('|')) AddPeer(s);
            string peer = settings.Get("mik_pc", "");
            if (peer.Length == 0) peer = settings.Get("uzak", "");
            if (peer.Length == 0) peer = settings.Get("hedef", "");
            cbPeer.Text = peer;
            cbNet.SelectedIndex = settings.GetInt("mik_ag", 0) == 1 ? 1 : 0;
            tbVol.Value = Math.Max(0, Math.Min(300, settings.GetInt("mik_ses", 100)));
            lblVol.Text = "%" + tbVol.Value;
            chkOn.Checked = settings.GetBool("mik_acik", false);
            ShowRole();
            loading = false;

            chkOn.CheckedChanged += delegate { Changed(); };
            rbRecv.CheckedChanged += delegate { if (loading) return; ShowRole(); FillDevices(); Changed(); };
            cbPeer.SelectedIndexChanged += delegate { Changed(); };
            cbPeer.Leave += delegate { Changed(); };
            cbPeer.KeyDown += delegate(object o, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Changed(); } };
            cbDev.SelectedIndexChanged += delegate { Changed(); };
            cbNet.SelectedIndexChanged += delegate { Changed(); };
            tbVol.ValueChanged += delegate
            {
                lblVol.Text = "%" + tbVol.Value;
                MicReceiver r = receiver;
                if (r != null) r.Volume = tbVol.Value;
                settings.Set("mik_ses", tbVol.Value);
            };
            tbVol.Leave += delegate { settings.Save(); };
            btnRefresh.Click += delegate { FillDevices(); Changed(); };
            btnFind.Click += delegate { FindPeers(); };
            timer.Interval = 100;
            timer.Tick += delegate { UpdateView(); };
        }

        public bool On { get { return chkOn.Checked; } }
        public bool Configured { get { return settings.Get(DevKey, "").Length > 0 || (!Receiving && cbPeer.Text.Trim().Length > 0); } }
        bool Receiving { get { return rbRecv.Checked; } }
        string DevKey { get { return Receiving ? "mik_cikis" : "mik_giris"; } }

        public void Toggle() { chkOn.Checked = !chkOn.Checked; }

        Label AddLabel(string text, int x, int y, int w, int h)
        {
            Label l = new Label { Text = text };
            l.SetBounds(x, y, w, h);
            Controls.Add(l);
            return l;
        }

        void AddPeer(string s) { if (s.Length > 0 && !cbPeer.Items.Contains(s)) cbPeer.Items.Add(s); }

        void ShowRole()
        {
            bool r = Receiving;
            lblDev.Text = r ? "Verilecek çıkış:" : "Mikrofon:";
            lblNet.Visible = cbNet.Visible = lblVolHead.Visible = tbVol.Visible = lblVol.Visible = r;
            lblHint.Text = r
                ? "Çıkış olarak \"CABLE Input\" seçili olsun. Discord/OBS'de mikrofon olarak \"CABLE Output\"u seç. " +
                  "Windows'un varsayılan çıkışı hoparlörün olarak kalsın."
                : "Mikrofonu kısayolla ya da Bas-Konuş ile kapatınca diğer bilgisayara da ses gitmez. " +
                  "Diğer bilgisayarda bu sekmede \"AL\" seçili ve etkin olmalı.";
        }

        void FillDevices()
        {
            bool was = loading;
            loading = true;
            string saved = settings.Get(DevKey, "");
            cbDev.Items.Clear();
            if (!Receiving) cbDev.Items.Add(new AudioDev("", "Windows varsayılan mikrofonu"));
            int sel = Receiving ? -1 : 0, cable = -1;
            foreach (AudioDev d in MicDevices.List(Receiving ? MicDevices.Render : MicDevices.Capture))
            {
                int i = cbDev.Items.Add(d);
                if (d.Id == saved) sel = i;
                if (d.Name.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase)) cable = i;
            }
            bool found = sel > 0 || (sel == 0 && ((AudioDev)cbDev.Items[0]).Id == saved);
            if (saved.Length > 0 && !found)
                sel = cbDev.Items.Add(new AudioDev(saved, settings.Get(DevKey + "_ad", "Seçili cihaz") + " (takılı değil)"));
            else if (Receiving && sel < 0) sel = cable;
            cbDev.SelectedIndex = sel;
            loading = was;
        }

        void Changed()
        {
            if (loading) return;
            settings.Set("mik_acik", chkOn.Checked);
            settings.Set("mik_rol", Receiving ? 1 : 0);
            settings.Set("mik_pc", cbPeer.Text.Trim());
            settings.Set("mik_ag", cbNet.SelectedIndex);
            AudioDev d = cbDev.SelectedItem as AudioDev;
            if (d != null)
            {
                settings.Set(DevKey, d.Id);
                if (!d.Name.EndsWith(" (takılı değil)")) settings.Set(DevKey + "_ad", d.Name);
            }
            settings.Save();
            lastWarn = 0;
            Apply();
        }

        // Ayarlarla çalışan parçayı eşitler. Bir şey değişmediyse dokunmaz.
        public void Apply()
        {
            string peer = cbPeer.Text.Trim(), dev = settings.Get(DevKey, "");
            int port = (Receiving ? sendPort() : recvPort()) + MicProto.PortOffset;
            string key = chkOn.Checked ? Receiving + "|" + peer + "|" + port + "|" + dev + "|" + (Receiving ? cbNet.SelectedIndex : 0) : null;
            if (key == runKey) return;
            StopAll();
            runKey = key;
            if (key == null) return;
            if (peer.Length == 0) { startError = "Önce diğer bilgisayarı seç (\"Bul\") ya da IP adresini yaz."; return; }
            if (Receiving && dev.Length == 0)
            {
                startError = "Sesin verileceği çıkışı seç. Listede \"CABLE Input\" yoksa VB-CABLE kurulu değildir.";
                return;
            }
            if (!Receiving)
            {
                sender = new MicSender(peer, port, dev);
                sender.Start();
                return;
            }
            bool wifi = cbNet.SelectedIndex == 1;
            MicReceiver r = new MicReceiver(peer, port, dev, wifi ? 30 : 15, wifi ? 80 : 40);
            r.Volume = tbVol.Value;
            try { r.Start(); receiver = r; }
            catch (Exception ex)
            {
                startError = "Port " + port + " açılamadı: " + ex.Message;
                runKey = "hata"; // sonraki denemede yeniden başlat
            }
        }

        void StopAll()
        {
            startError = null;
            if (sender != null) { sender.Stop(); sender = null; }
            if (receiver != null) { receiver.Stop(); receiver = null; }
            meter.Clear();
        }

        public void Shutdown() { timer.Stop(); StopAll(); runKey = null; }

        void FindPeers()
        {
            btnFind.Enabled = false;
            int port = sendPort() + 1;
            Thread t = new Thread(delegate()
            {
                List<string> others = new List<string>();
                try
                {
                    RemoteClient rc = new RemoteClient();
                    rc.Start();
                    List<IPAddress> mine = Proto.LocalIPv4();
                    foreach (string s in rc.Discover(port))
                    {
                        bool self = false;
                        foreach (IPAddress a in mine) if (s.EndsWith(" - " + a)) self = true;
                        if (!self) others.Add(s);
                    }
                    rc.Stop();
                }
                catch { }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        btnFind.Enabled = true;
                        foreach (string s in others) AddPeer(s);
                        if (others.Count > 0) { cbPeer.Text = others[0]; Changed(); }
                        else
                        {
                            lblStatus.Text = "Bulunamadı. Diğer bilgisayarda Ses Merkezi açık ve Ayarlar'da \"Uzaktan kontrol\" işaretli olmalı. IP adresini elle de yazabilirsin.";
                            lastText = Environment.TickCount + 5000;
                        }
                    });
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        // Göstergeler yalnızca bu sekme ekrandayken güncellenir
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (settings == null) return;
            if (Visible) { FillDevices(); lastWarn = lastText = 0; UpdateView(); }
            timer.Enabled = Visible;
        }

        void UpdateView()
        {
            int now = Environment.TickCount;
            if (sender != null) { int p = Interlocked.Exchange(ref sender.Peak, 0); meter.SetPeaks(p, p); }
            else if (receiver != null) { int p = Interlocked.Exchange(ref receiver.Peak, 0); meter.SetPeaks(p, p); }
            if (lastText == 0 || now - lastText >= 500) { lastText = now; lblStatus.Text = StatusText(now); }
            if (lastWarn == 0 || now - lastWarn >= 3000) { lastWarn = now; lblWarn.Text = WarnText(); }
        }

        string StatusText(int now)
        {
            if (startError != null) return startError;
            if (sender != null)
            {
                if (sender.Error != null) return "Sorun: " + sender.Error;
                string quiet = now - sender.LastSoundTick > 1500 ? "\nMikrofon şu an kapalı/sessiz." : "";
                if (sender.GotAck && now - sender.LastAckTick < 3000)
                    return "✓ Diğer bilgisayar mikrofonunu alıyor (" + cbPeer.Text.Trim() + ")." + quiet;
                return "Gönderiliyor, ama diğer bilgisayardan cevap yok. Orada bu özellik \"AL\" olarak etkin mi? " +
                       "Etkinse orada Ayarlar → \"Güvenlik Duvarı İzni Ekle\"ye bas." + quiet;
            }
            if (receiver != null)
            {
                if (receiver.Error != null) return "Sorun: " + receiver.Error;
                if (receiver.Active)
                    return "✓ Mikrofon geliyor: " + receiver.Sender + "\nTahmini gecikme: ~" +
                           (10 + receiver.BufferedMs + receiver.QueuedMs) + " ms (sanal kablo ve Discord hariç)\nKayıp: " +
                           Interlocked.Read(ref receiver.Lost) + "   Kurtarılan: " + Interlocked.Read(ref receiver.Recovered) +
                           "   Kesinti: " + Interlocked.Read(ref receiver.Underruns);
                if (receiver.Rejected != null)
                    return receiver.Rejected + " mikrofon gönderiyor ama \"Diğer bilgisayar\" kutusunda o seçili değil; ses alınmıyor.";
                return "Bekleniyor... Diğer bilgisayarda bu özellik \"GÖNDER\" olarak etkin olmalı.";
            }
            return "Kapalı";
        }

        string WarnText()
        {
            if (!Receiving) return "";
            AudioDev d = cbDev.SelectedItem as AudioDev;
            if (d == null) return "\"CABLE Input\" bulunamadı. Bu bilgisayara VB-CABLE kurulmalı.";
            if (d.Id == MicDevices.DefaultId(MicDevices.Render))
                return "⚠ Bu, Windows'un varsayılan çıkışı. Sistem sesi diğer bilgisayara gönderiliyorsa kendi sesini geri duyarsın. " +
                       "Windows'ta varsayılan çıkışı hoparlörün yap.";
            return "";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
