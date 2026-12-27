// Ses Merkezi - Klavye/fare paylaşımı
// Oyun bilgisayarındaki klavye ve fareyi bir kısayolla diğer bilgisayara geçirir,
// aynı kısayolla geri alır. Ağ: TCP, ses portu + 2 (varsayılan 24682).
//   InputCapture : kontrol EDEN bilgisayarda (oyun PC) - tuş/fare olaylarını yakalar, gönderir
//   InputServer  : kontrol EDİLEN bilgisayarda (medya PC) - gelenleri Windows'a uygular
// C# 5 uyumludur.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SesKoprusu
{
    static class InputNative
    {
        public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
        public const int WM_KEYUP = 0x101, WM_SYSKEYUP = 0x105;
        public const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202,
                         WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205, WM_MBUTTONDOWN = 0x207, WM_MBUTTONUP = 0x208,
                         WM_MOUSEWHEEL = 0x20A, WM_XBUTTONDOWN = 0x20B, WM_XBUTTONUP = 0x20C, WM_MOUSEHWHEEL = 0x20E;
        public const uint LLKHF_EXTENDED = 0x01, LLKHF_INJECTED = 0x10, LLMHF_INJECTED = 0x01;
        public const uint WM_QUIT = 0x12;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Explicit)]
        public struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint type; public INPUTUNION u; }

        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, HookProc fn, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] public static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern bool ClipCursor(IntPtr rect);
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] public static extern bool GetClipCursor(out RECT r);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
        [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    }

    // Ağ mesajları (ilk bayt türü belirtir)
    static class InputMsg
    {
        public const byte Key = 1;      // vk(1) scan(2) flags(1: 1=bırakıldı, 2=genişletilmiş tuş)
        public const byte Move = 2;     // dx(2) dy(2)
        public const byte Button = 3;   // düğme(1: 0 sol,1 sağ,2 orta,3 X1,4 X2) basılı(1)
        public const byte Wheel = 4;    // miktar(2) yatay(1)
        public const byte Release = 5;  // basılı kalan her şeyi bırak
        public const byte Clip = 6;     // uzunluk(4) + UTF-8 metin
        public const byte Ping = 7;     // bağlantı canlı mı
        public const byte Enter = 8;    // kontrol diğer bilgisayara geçti
        public const byte Leave = 9;    // kontrol geri döndü (karşı taraf panosunu gönderir)
        public const byte Offer = 10;   // dosya teklifi (bkz. FileOffer)
        public const byte Edge = 11;    // kenardan geçiş: kenar(1: medya PC'nin yönü 0 sağ,1 sol,2 üst,3 alt) konum(2: 0-65535, 65535=imleci taşıma)
        public const byte ReturnReq = 12; // kontrol edilen taraf: imleç dönüş kenarına geldi, geri dön (konum(2))

        public const int NoPos = 65535;

        // Kenar boyunca konum (0..65534)
        public static int Frac(int pos, int size)
        {
            if (size <= 1) return 0;
            long f = (long)pos * 65534 / (size - 1);
            return (int)Math.Max(0, Math.Min(65534, f));
        }

        public const int MaxClip = 1024 * 1024;

        public static byte[] ClipBytes(string text)
        {
            byte[] t = Encoding.UTF8.GetBytes(text ?? "");
            if (t.Length > MaxClip) t = new byte[0];
            byte[] r = new byte[5 + t.Length];
            r[0] = Clip;
            BitConverter.GetBytes(t.Length).CopyTo(r, 1);
            Buffer.BlockCopy(t, 0, r, 5, t.Length);
            return r;
        }

        public static void ReadExact(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n = s.Read(buf, off, count - off);
                if (n <= 0) throw new IOException("Bağlantı kapandı");
                off += n;
            }
        }

        // Clip mesajının gövdesini okur (tür baytı okunduktan sonra)
        public static string ReadClip(Stream s)
        {
            byte[] lb = new byte[4];
            ReadExact(s, lb, 4);
            int len = BitConverter.ToInt32(lb, 0);
            if (len < 0 || len > MaxClip) throw new IOException("Geçersiz pano verisi");
            byte[] t = new byte[len];
            ReadExact(s, t, len);
            return Encoding.UTF8.GetString(t);
        }
    }

    // =====================================================================
    //  Kontrol eden taraf (oyun bilgisayarı)
    // =====================================================================
    class InputCapture
    {
        TcpClient client;
        NetworkStream stream;
        Thread hookThread, sendThread;
        volatile uint hookThreadId;
        IntPtr kbHook = IntPtr.Zero, msHook = IntPtr.Zero;
        readonly InputNative.HookProc kbProc, msProc;   // çöp toplayıcı silmesin diye alan olarak tutulur
        readonly Queue<byte[]> queue = new Queue<byte[]>();
        readonly AutoResetEvent signal = new AutoResetEvent(false);
        readonly ManualResetEvent hookReady = new ManualResetEvent(false);
        readonly object stopLock = new object();
        volatile bool active, returning, sendRunning, stopping;
        readonly bool[] passUp = new bool[256];     // geçişten önce basılıydı: bırakılışı bu bilgisayara gitsin
        readonly bool[] downRemote = new bool[256]; // diğer bilgisayarda basılı tuşlar
        readonly bool[] passBtn = new bool[5];
        int retVk, retMods;

        // Arka plan iş parçacığından çağrılır.
        public Action Started;
        // (hata sebebi ya da null, diğer PC'nin panosu ya da null, diğer PC'nin dosya teklifi ya da null)
        public Action<string, string, FileOffer> Stopped;
        public FileTransfer Files;               // kopyalanan dosyaları teklif etmek için
        string[] offerPaths;

        // Kenardan geçiş: medya PC'nin yönü (-1: kapalı) ve giriş konumu
        public int EdgeCode = -1;
        public int EntryPos = InputMsg.NoPos;
        volatile int returnPos = -1;
        public int ReturnPos { get { return returnPos; } } // kenardan dönüldüyse konum, değilse -1

        Thread readThread;
        readonly ManualResetEvent replyEvent = new ManualResetEvent(false);
        string replyClip;
        FileOffer replyOffer;

        public bool Busy { get { return !stopping && (active || client != null); } }
        public bool Active { get { return active && !returning; } }

        public InputCapture()
        {
            kbProc = KbProc;
            msProc = MsProc;
        }

        // retVk/retMods: geri dönüş kısayolu (HotkeyBox.MOD_* değerleriyle)
        // filePaths: panoya kopyalanmış dosyalar (diğer bilgisayara teklif edilir) ya da null
        public void Start(IPAddress ip, int port, int vk, int mods, string clipText, string[] filePaths)
        {
            retVk = vk;
            retMods = mods;
            offerPaths = filePaths;
            Thread t = new Thread(delegate() { Connect(ip, port, clipText); });
            t.IsBackground = true;
            t.Start();
        }

        void Connect(IPAddress ip, int port, string clipText)
        {
            try
            {
                var c = new TcpClient();
                client = c;
                IAsyncResult ar = c.BeginConnect(ip, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(1500))
                {
                    try { c.Close(); } catch { }
                    throw new Exception("Diğer bilgisayar cevap vermiyor (" + ip + ":" + port + "). Orada Ses Merkezi açık ve " +
                                        "Klavye/Fare paylaşımı işaretli mi? Güvenlik duvarı izni eklendi mi?");
                }
                c.EndConnect(ar);
                if (stopping) return; // bu arada vazgeçildi
                c.NoDelay = true;
                stream = c.GetStream();
                stream.WriteTimeout = 2000;

                // Geçiş anında basılı olan tuş ve düğmeler: bırakılışları bu bilgisayarda kalsın
                for (int vk = 8; vk < 256; vk++)
                    passUp[vk] = (InputNative.GetAsyncKeyState(vk) & 0x8000) != 0;
                int[] bvk = { 1, 2, 4, 5, 6 };
                for (int i = 0; i < 5; i++) passBtn[i] = (InputNative.GetAsyncKeyState(bvk[i]) & 0x8000) != 0;

                byte[] hello = new byte[] { InputMsg.Enter };
                stream.Write(hello, 0, 1);
                if (clipText != null && clipText.Length > 0)
                {
                    byte[] cb = InputMsg.ClipBytes(clipText);
                    stream.Write(cb, 0, cb.Length);
                }
                if (EdgeCode >= 0)
                {
                    stream.Write(new byte[] { InputMsg.Edge, (byte)EdgeCode, (byte)EntryPos, (byte)(EntryPos >> 8) }, 0, 4);
                }

                // Karşı taraftan gelenleri (kenardan dönüş isteği, pano cevabı) okuyan iş parçacığı
                readThread = new Thread(ReadLoop);
                readThread.IsBackground = true;
                readThread.Start();

                active = true;
                sendRunning = true;
                sendThread = new Thread(SendLoop);
                sendThread.IsBackground = true;
                sendThread.Start();

                hookThread = new Thread(HookLoop);
                hookThread.IsBackground = true;
                hookThread.Start();
                hookReady.WaitOne(3000);
                if (kbHook == IntPtr.Zero || msHook == IntPtr.Zero)
                {
                    RequestStop("Klavye/fare yakalanamadı (Windows izin vermedi).");
                    return;
                }
                if (Started != null) Started();

                // Kopyalanmış dosyalar varsa teklif et (boyut hesabı uzun sürebilir; klavye/fare beklemez)
                if (offerPaths != null && Files != null)
                {
                    FileOffer offer = Files.CreateOffer(offerPaths);
                    if (offer != null && active && !returning) Enqueue(offer.ToBytes());
                }
            }
            catch (SocketException ex)
            {
                active = false;
                string why = ex.SocketErrorCode == SocketError.ConnectionRefused
                    ? "Diğer bilgisayar bağlantıyı reddetti. Orada Ses Merkezi açık ve Klavye/Fare sekmesinde paylaşım işaretli mi?"
                    : "Diğer bilgisayara bağlanılamadı: " + ex.Message;
                Finish(why, null, null);
            }
            catch (Exception ex)
            {
                active = false;
                Finish(ex.Message, null, null);
            }
        }

        void ReadLoop()
        {
            try
            {
                NetworkStream s = stream;
                byte[] b = new byte[2];
                while (s != null)
                {
                    int t = s.ReadByte();
                    if (t < 0) break;
                    if (t == InputMsg.Offer) { replyOffer = FileOffer.Read(s); continue; }
                    if (t == InputMsg.Clip) { replyClip = InputMsg.ReadClip(s); replyEvent.Set(); continue; }
                    if (t == InputMsg.Leave) { replyEvent.Set(); continue; }
                    if (t == InputMsg.Ping) continue;
                    if (t == InputMsg.ReturnReq)
                    {
                        InputMsg.ReadExact(s, b, 2);
                        returnPos = b[0] | (b[1] << 8);
                        RequestStop(null);
                        continue;
                    }
                    break; // tanınmayan veri
                }
            }
            catch { }
            replyEvent.Set();
            if (!stopping) RequestStop("Diğer bilgisayarla bağlantı koptu; klavye/fare bu bilgisayara döndü.");
        }

        // Yakalama iş parçacığı: kancalar bu iş parçacığının mesaj döngüsünde çalışır.
        void HookLoop()
        {
            hookThreadId = InputNative.GetCurrentThreadId();
            try
            {
                // Oyun imleci kenara kilitlemiş olabilir: serbest bırak ve ekranın ortasına al
                // (yoksa kenara dayalıyken o yöndeki hareket algılanamaz).
                InputNative.ClipCursor(IntPtr.Zero);
                int sw = InputNative.GetSystemMetrics(0), sh = InputNative.GetSystemMetrics(1);
                InputNative.SetCursorPos(sw / 2, sh / 2);

                IntPtr mod = InputNative.GetModuleHandle(null);
                kbHook = InputNative.SetWindowsHookEx(InputNative.WH_KEYBOARD_LL, kbProc, mod, 0);
                msHook = InputNative.SetWindowsHookEx(InputNative.WH_MOUSE_LL, msProc, mod, 0);
            }
            catch { }
            hookReady.Set();
            if (kbHook != IntPtr.Zero && msHook != IntPtr.Zero && !returning)
            {
                InputNative.MSG m;
                while (InputNative.GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { }
            }
            if (kbHook != IntPtr.Zero) { InputNative.UnhookWindowsHookEx(kbHook); kbHook = IntPtr.Zero; }
            if (msHook != IntPtr.Zero) { InputNative.UnhookWindowsHookEx(msHook); msHook = IntPtr.Zero; }
        }

        bool ModDown(int a, int b, int c)
        {
            return downRemote[a] || downRemote[b] || downRemote[c] || passUp[a] || passUp[b] || passUp[c];
        }

        // Geri dönüş kısayolu mu? Ctrl+Alt+Shift+Esc her zaman acil dönüş olarak çalışır.
        bool IsReturnCombo(int vk)
        {
            int mods = (ModDown(0x11, 0xA2, 0xA3) ? HotkeyBox.MOD_CONTROL : 0) |
                       (ModDown(0x12, 0xA4, 0xA5) ? HotkeyBox.MOD_ALT : 0) |
                       (ModDown(0x10, 0xA0, 0xA1) ? HotkeyBox.MOD_SHIFT : 0);
            if (vk == 0x1B && mods == (HotkeyBox.MOD_CONTROL | HotkeyBox.MOD_ALT | HotkeyBox.MOD_SHIFT)) return true;
            return vk == retVk && mods == retMods;
        }

        IntPtr KbProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && active && !returning)
            {
                try
                {
                    var k = (InputNative.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(InputNative.KBDLLHOOKSTRUCT));
                    if ((k.flags & InputNative.LLKHF_INJECTED) == 0)
                    {
                        int msg = wParam.ToInt32();
                        bool up = msg == InputNative.WM_KEYUP || msg == InputNative.WM_SYSKEYUP;
                        int vk = (int)(k.vkCode & 0xFF);
                        if (passUp[vk])
                        {
                            // Geçişten önce basılan tuş: bırakılışı bu bilgisayara gitsin, tekrarları yutulsun
                            if (up) { passUp[vk] = false; return InputNative.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam); }
                            return (IntPtr)1;
                        }
                        if (!up && IsReturnCombo(vk))
                        {
                            RequestStop(null);
                            return (IntPtr)1;
                        }
                        downRemote[vk] = !up;
                        byte[] b = new byte[5];
                        b[0] = InputMsg.Key;
                        b[1] = (byte)vk;
                        b[2] = (byte)(k.scanCode & 0xFF);
                        b[3] = (byte)((k.scanCode >> 8) & 0xFF);
                        b[4] = (byte)((up ? 1 : 0) | ((k.flags & InputNative.LLKHF_EXTENDED) != 0 ? 2 : 0));
                        Enqueue(b);
                        return (IntPtr)1;
                    }
                }
                catch { }
            }
            return InputNative.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        IntPtr MsProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && active && !returning)
            {
                try
                {
                    var ms = (InputNative.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(InputNative.MSLLHOOKSTRUCT));
                    if ((ms.flags & InputNative.LLMHF_INJECTED) == 0)
                    {
                        int msg = wParam.ToInt32();
                        switch (msg)
                        {
                            case InputNative.WM_MOUSEMOVE:
                            {
                                // Hareket engellendiği için imleç yerinde kalır; fark = istenen konum - şimdiki konum
                                InputNative.POINT cur;
                                InputNative.GetCursorPos(out cur);
                                int dx = ms.pt.X - cur.X, dy = ms.pt.Y - cur.Y;
                                if (dx != 0 || dy != 0)
                                {
                                    dx = Math.Max(-32000, Math.Min(32000, dx));
                                    dy = Math.Max(-32000, Math.Min(32000, dy));
                                    Enqueue(new byte[] { InputMsg.Move, (byte)dx, (byte)(dx >> 8), (byte)dy, (byte)(dy >> 8) });
                                }
                                return (IntPtr)1;
                            }
                            case InputNative.WM_LBUTTONDOWN: return Btn(0, true, nCode, wParam, lParam);
                            case InputNative.WM_LBUTTONUP: return Btn(0, false, nCode, wParam, lParam);
                            case InputNative.WM_RBUTTONDOWN: return Btn(1, true, nCode, wParam, lParam);
                            case InputNative.WM_RBUTTONUP: return Btn(1, false, nCode, wParam, lParam);
                            case InputNative.WM_MBUTTONDOWN: return Btn(2, true, nCode, wParam, lParam);
                            case InputNative.WM_MBUTTONUP: return Btn(2, false, nCode, wParam, lParam);
                            case InputNative.WM_XBUTTONDOWN:
                            case InputNative.WM_XBUTTONUP:
                            {
                                int xb = (int)(ms.mouseData >> 16) == 1 ? 3 : 4;
                                return Btn(xb, msg == InputNative.WM_XBUTTONDOWN, nCode, wParam, lParam);
                            }
                            case InputNative.WM_MOUSEWHEEL:
                            case InputNative.WM_MOUSEHWHEEL:
                            {
                                short delta = (short)(ms.mouseData >> 16);
                                Enqueue(new byte[] { InputMsg.Wheel, (byte)delta, (byte)(delta >> 8), (byte)(msg == InputNative.WM_MOUSEHWHEEL ? 1 : 0) });
                                return (IntPtr)1;
                            }
                        }
                    }
                }
                catch { }
            }
            return InputNative.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        IntPtr Btn(int btn, bool down, int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (passBtn[btn])
            {
                if (!down) { passBtn[btn] = false; return InputNative.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam); }
                return (IntPtr)1;
            }
            Enqueue(new byte[] { InputMsg.Button, (byte)btn, (byte)(down ? 1 : 0) });
            return (IntPtr)1;
        }

        void Enqueue(byte[] b)
        {
            lock (queue) queue.Enqueue(b);
            signal.Set();
        }

        // Gönderme iş parçacığı: kuyruktakileri toplu gönderir, art arda fare hareketlerini birleştirir.
        void SendLoop()
        {
            var buf = new MemoryStream();
            byte[] ping = { InputMsg.Ping };
            while (sendRunning)
            {
                bool got = signal.WaitOne(1000);
                if (!sendRunning) break;
                buf.SetLength(0);
                if (!got) buf.Write(ping, 0, 1);
                lock (queue)
                {
                    int mx = 0, my = 0;
                    bool pendingMove = false;
                    while (queue.Count > 0)
                    {
                        byte[] b = queue.Dequeue();
                        if (b[0] == InputMsg.Move)
                        {
                            mx += (short)(b[1] | (b[2] << 8));
                            my += (short)(b[3] | (b[4] << 8));
                            pendingMove = true;
                            continue;
                        }
                        if (pendingMove) { WriteMove(buf, mx, my); mx = my = 0; pendingMove = false; }
                        buf.Write(b, 0, b.Length);
                    }
                    if (pendingMove) WriteMove(buf, mx, my);
                }
                if (buf.Length == 0) continue;
                try { stream.Write(buf.GetBuffer(), 0, (int)buf.Length); }
                catch
                {
                    RequestStop("Diğer bilgisayarla bağlantı koptu; klavye/fare bu bilgisayara döndü.");
                    break;
                }
            }
        }

        static void WriteMove(MemoryStream buf, int dx, int dy)
        {
            dx = Math.Max(-32000, Math.Min(32000, dx));
            dy = Math.Max(-32000, Math.Min(32000, dy));
            buf.WriteByte(InputMsg.Move);
            buf.WriteByte((byte)dx); buf.WriteByte((byte)(dx >> 8));
            buf.WriteByte((byte)dy); buf.WriteByte((byte)(dy >> 8));
        }

        // Klavye/fareyi bu bilgisayara geri verir. reason null ise normal dönüş.
        public void RequestStop(string reason)
        {
            lock (stopLock)
            {
                if (stopping) return;
                stopping = true;
            }
            returning = true; // kancalar artık her şeyi bu bilgisayara geçirsin
            ThreadPool.QueueUserWorkItem(delegate { DoStop(reason); });
        }

        void DoStop(string reason)
        {
            // Bu yordam hiçbir koşulda programı çökertmemeli: her adım ayrı korunuyor.
            try
            {
                // Önce kancaları kaldır (bu bilgisayar hemen normal çalışsın)
                uint tid = hookThreadId;
                if (tid != 0)
                {
                    // İş parçacığının mesaj kuyruğu henüz hazır değilse birkaç kez dene
                    for (int i = 0; i < 20; i++)
                    {
                        if (InputNative.PostThreadMessage(tid, InputNative.WM_QUIT, IntPtr.Zero, IntPtr.Zero)) break;
                        Thread.Sleep(50);
                    }
                }
            }
            catch { }

            sendRunning = false;
            try { signal.Set(); } catch { }
            SafeJoin(sendThread, 2500);

            if (stream != null)
            {
                try
                {
                    // Diğer bilgisayarda basılı kalan tuşları bırak, ayrıldığımızı bildir; panosu okuma iş parçacığına gelir
                    stream.Write(new byte[] { InputMsg.Release, InputMsg.Leave }, 0, 2);
                    if (reason == null && readThread != null) replyEvent.WaitOne(5000);
                }
                catch { }
            }
            string remoteClip = replyClip;
            FileOffer remoteOffer = replyOffer;
            SafeJoin(hookThread, 2000);
            Finish(reason, remoteClip, remoteOffer);
        }

        // Başlatılmamış ya da kendisi olan bir iş parçacığını beklemeye çalışmaz (ThreadStateException olmasın)
        static void SafeJoin(Thread t, int ms)
        {
            try
            {
                if (t == null || t == Thread.CurrentThread) return;
                if ((t.ThreadState & ThreadState.Unstarted) != 0) return;
                t.Join(ms);
            }
            catch { }
        }

        void Finish(string reason, string remoteClip, FileOffer remoteOffer)
        {
            active = false;
            try { if (client != null) client.Close(); } catch { }
            client = null;
            stream = null;
            stopping = true;
            try { if (Stopped != null) Stopped(reason, remoteClip, remoteOffer); } catch { }
        }
    }

    // =====================================================================
    //  Kontrol edilen taraf (medya bilgisayarı)
    // =====================================================================
    class InputServer
    {
        TcpListener listener;
        Thread thread;
        volatile bool running;
        volatile TcpClient current;
        volatile bool entered;   // bu bağlantıda kontrol bu bilgisayara geçti mi
        int returnEdge = -1;     // kenardan geçiş: bu ekranın geri dönüşe açılan kenarı (0 sağ,1 sol,2 üst,3 alt)
        bool returnSent;
        readonly bool[] downKeys = new bool[256];
        readonly bool[] downBtn = new bool[5];

        // Arka plan iş parçacığından çağrılırlar.
        public Func<IPAddress> AllowedPeer;          // bağlanmasına izin verilen bilgisayar (gönderim hedefi)
        public Action<bool> ControlChanged;          // true: klavye/fare bu bilgisayarda, false: geri gitti
        public Action<string> ClipboardReceived;
        public Func<string> GetClipboard;            // null dönerse pano gönderilmez
        public Action<FileOffer, IPAddress> OfferReceived; // diğer bilgisayar dosya teklif etti
        public Func<byte[]> GetFileOffer;            // geri dönerken bu bilgisayarın dosya teklifi (ya da null)
        public Action<string> Rejected;

        public bool Running { get { return running; } }
        public int Port { get; private set; }

        public void Start(int port)
        {
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            Port = port;
            running = true;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            try { listener.Stop(); } catch { }
            TcpClient c = current;
            if (c != null) { try { c.Close(); } catch { } }
            if (thread != null) thread.Join(1500);
            thread = null;
        }

        void Loop()
        {
            while (running)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch { if (!running) break; Thread.Sleep(200); continue; }
                entered = false;
                current = c;
                try { Serve(c); }
                catch { }
                finally
                {
                    ReleaseAll();
                    try { c.Close(); } catch { }
                    current = null;
                    if (entered && ControlChanged != null) ControlChanged(false);
                }
            }
        }

        // Bağlantıyı işler (kontrol geçtiyse "entered" alanı true olur).
        void Serve(TcpClient c)
        {
            IPAddress from = ((IPEndPoint)c.Client.RemoteEndPoint).Address;
            IPAddress allowed = AllowedPeer != null ? AllowedPeer() : null;
            if (allowed == null || !allowed.Equals(from))
            {
                if (Rejected != null)
                    Rejected(allowed == null
                        ? from + " klavye/fare göndermek istedi ama Gönder sekmesinde hedef bilgisayar ayarlı değil."
                        : from + " klavye/fare göndermek istedi; sadece " + allowed + " adresine izin var.");
                return;
            }
            c.NoDelay = true;
            NetworkStream s = c.GetStream();
            s.ReadTimeout = 5000;   // diğer taraf her saniye "ping" atar; 5 sn ses yoksa bağlantı kesilir
            s.WriteTimeout = 2000;
            byte[] b = new byte[8];
            while (running)
            {
                int t = s.ReadByte();
                if (t < 0) break;
                switch (t)
                {
                    case InputMsg.Key:
                        InputMsg.ReadExact(s, b, 4);
                        {
                            int vk = b[0];
                            int scan = b[1] | (b[2] << 8);
                            bool up = (b[3] & 1) != 0, ext = (b[3] & 2) != 0;
                            downKeys[vk] = !up;
                            Key(vk, scan, up, ext);
                        }
                        break;
                    case InputMsg.Move:
                        InputMsg.ReadExact(s, b, 4);
                        MoveRel((short)(b[0] | (b[1] << 8)), (short)(b[2] | (b[3] << 8)), s);
                        break;
                    case InputMsg.Edge:
                        InputMsg.ReadExact(s, b, 3);
                        {
                            // Medya PC sağdaysa (0) kullanıcı buraya sol kenardan (1) girer ve oradan döner
                            returnEdge = b[0] <= 3 ? (b[0] ^ 1) : -1;
                            returnSent = false;
                            int pos = b[1] | (b[2] << 8);
                            if (returnEdge >= 0 && pos != InputMsg.NoPos) PlaceAtEdge(returnEdge, pos);
                        }
                        break;
                    case InputMsg.Button:
                        InputMsg.ReadExact(s, b, 2);
                        if (b[0] < 5) { downBtn[b[0]] = b[1] != 0; Button(b[0], b[1] != 0); }
                        break;
                    case InputMsg.Wheel:
                        InputMsg.ReadExact(s, b, 3);
                        Wheel((short)(b[0] | (b[1] << 8)), b[2] != 0);
                        break;
                    case InputMsg.Release:
                        ReleaseAll();
                        break;
                    case InputMsg.Clip:
                        {
                            string text = InputMsg.ReadClip(s);
                            if (text.Length > 0 && ClipboardReceived != null) ClipboardReceived(text);
                        }
                        break;
                    case InputMsg.Ping:
                        break;
                    case InputMsg.Offer:
                        {
                            FileOffer o = FileOffer.Read(s);
                            if (OfferReceived != null) OfferReceived(o, from);
                        }
                        break;
                    case InputMsg.Enter:
                        entered = true;
                        returnEdge = -1;
                        returnSent = false;
                        if (ControlChanged != null) ControlChanged(true);
                        break;
                    case InputMsg.Leave:
                        {
                            ReleaseAll();
                            byte[] offerBytes = GetFileOffer != null ? GetFileOffer() : null;
                            if (offerBytes != null) s.Write(offerBytes, 0, offerBytes.Length);
                            string clip = GetClipboard != null ? GetClipboard() : null;
                            if (!string.IsNullOrEmpty(clip))
                            {
                                byte[] cb = InputMsg.ClipBytes(clip);
                                s.Write(cb, 0, cb.Length);
                            }
                            else s.Write(new byte[] { InputMsg.Leave }, 0, 1);
                        }
                        return;
                    default:
                        return; // tanınmayan veri: bağlantıyı kapat
                }
            }
        }

        // ------------------------------------------------------------ Windows'a uygulama
        static int InputSize { get { return Marshal.SizeOf(typeof(InputNative.INPUT)); } }

        static void Key(int vk, int scan, bool up, bool ext)
        {
            var inp = new InputNative.INPUT[1];
            inp[0].type = 1; // klavye
            inp[0].u.ki.wVk = (ushort)vk;
            inp[0].u.ki.wScan = (ushort)scan;
            inp[0].u.ki.dwFlags = (up ? 2u : 0u) | (ext ? 1u : 0u);
            InputNative.SendInput(1, inp, InputSize);
        }

        static void VirtualScreen(out int vx, out int vy, out int vw, out int vh)
        {
            vx = InputNative.GetSystemMetrics(76); vy = InputNative.GetSystemMetrics(77);
            vw = Math.Max(2, InputNative.GetSystemMetrics(78)); vh = Math.Max(2, InputNative.GetSystemMetrics(79));
        }

        // Göreli hareketi mutlak konuma çevirir (bu bilgisayarın fare hızlandırması ikinci kez uygulanmasın).
        // Kenardan geçiş açıksa ve imleç dönüş kenarını aşmak istiyorsa, kontrol eden tarafa dönüş isteği gönderir.
        void MoveRel(int dx, int dy, Stream s)
        {
            InputNative.POINT p;
            if (!InputNative.GetCursorPos(out p)) return;
            int vx, vy, vw, vh;
            VirtualScreen(out vx, out vy, out vw, out vh);
            int tx = p.X + dx, ty = p.Y + dy;
            if (returnEdge >= 0 && !returnSent)
            {
                bool cross = (returnEdge == 0 && dx > 0 && tx > vx + vw - 1) || (returnEdge == 1 && dx < 0 && tx < vx) ||
                             (returnEdge == 2 && dy < 0 && ty < vy) || (returnEdge == 3 && dy > 0 && ty > vy + vh - 1);
                if (cross)
                {
                    int pos = returnEdge <= 1 ? InputMsg.Frac(p.Y - vy, vh) : InputMsg.Frac(p.X - vx, vw);
                    returnSent = true;
                    try { s.Write(new byte[] { InputMsg.ReturnReq, (byte)pos, (byte)(pos >> 8) }, 0, 3); } catch { }
                    return;
                }
            }
            MoveAbs(Math.Max(vx, Math.Min(vx + vw - 1, tx)), Math.Max(vy, Math.Min(vy + vh - 1, ty)));
        }

        // İmleci verilen kenarın biraz içine, kenar boyunca "pos" konumuna koyar
        static void PlaceAtEdge(int edge, int pos)
        {
            int vx, vy, vw, vh;
            VirtualScreen(out vx, out vy, out vw, out vh);
            int x, y;
            int along = (int)((long)pos * ((edge <= 1 ? vh : vw) - 1) / 65534);
            if (edge <= 1) { y = vy + along; x = edge == 1 ? vx + 2 : vx + vw - 3; }
            else { x = vx + along; y = edge == 2 ? vy + 2 : vy + vh - 3; }
            MoveAbs(x, y);
        }

        static void MoveAbs(int nx, int ny)
        {
            int vx, vy, vw, vh;
            VirtualScreen(out vx, out vy, out vw, out vh);
            var inp = new InputNative.INPUT[1];
            inp[0].type = 0; // fare
            inp[0].u.mi.dx = (int)((long)(nx - vx) * 65535 / (vw - 1));
            inp[0].u.mi.dy = (int)((long)(ny - vy) * 65535 / (vh - 1));
            inp[0].u.mi.dwFlags = 0x0001 | 0x8000 | 0x4000; // MOVE | ABSOLUTE | VIRTUALDESK
            InputNative.SendInput(1, inp, InputSize);
        }

        static void Button(int btn, bool down)
        {
            uint flags; uint data = 0;
            switch (btn)
            {
                case 0: flags = down ? 0x0002u : 0x0004u; break;
                case 1: flags = down ? 0x0008u : 0x0010u; break;
                case 2: flags = down ? 0x0020u : 0x0040u; break;
                case 3: flags = down ? 0x0080u : 0x0100u; data = 1; break;
                default: flags = down ? 0x0080u : 0x0100u; data = 2; break;
            }
            var inp = new InputNative.INPUT[1];
            inp[0].type = 0;
            inp[0].u.mi.dwFlags = flags;
            inp[0].u.mi.mouseData = data;
            InputNative.SendInput(1, inp, InputSize);
        }

        static void Wheel(int delta, bool horizontal)
        {
            var inp = new InputNative.INPUT[1];
            inp[0].type = 0;
            inp[0].u.mi.dwFlags = horizontal ? 0x1000u : 0x0800u;
            inp[0].u.mi.mouseData = unchecked((uint)delta);
            InputNative.SendInput(1, inp, InputSize);
        }

        // Bağlantı koparsa ya da kontrol geri dönerse basılı kalmış tuş/düğme olmasın.
        void ReleaseAll()
        {
            for (int vk = 0; vk < 256; vk++)
                if (downKeys[vk]) { downKeys[vk] = false; try { Key(vk, 0, true, false); } catch { } }
            for (int i = 0; i < 5; i++)
                if (downBtn[i]) { downBtn[i] = false; try { Button(i, false); } catch { } }
        }
    }
}
