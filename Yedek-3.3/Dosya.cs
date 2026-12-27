// Ses Merkezi - Dosya aktarımı (kopyala → diğer bilgisayara geç → yapıştır)
// Bir bilgisayarda Gezgin'de kopyalanan dosyalar, klavye/fare diğer bilgisayara geçerken
// "teklif" edilir; diğer bilgisayar (gerekirse onay sorup) dosyaları ayrı bir TCP
// bağlantısıyla (ses portu + 3, varsayılan 24683) hız sınırlı olarak çeker ve panosuna koyar.
// C# 5 uyumludur.

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace SesKoprusu
{
    // Klavye/fare bağlantısı üzerinden gönderilen dosya teklifi
    class FileOffer
    {
        public long Id;
        public long Total;     // toplam bayt
        public int Count;      // dosya sayısı
        public string Name;    // gösterilecek ad ("film.mkv" ya da "film.mkv ve 3 öğe daha")

        public byte[] ToBytes()
        {
            string name = Name ?? "";
            if (name.Length > 200) name = name.Substring(0, 200);
            byte[] n = Encoding.UTF8.GetBytes(name);
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(InputMsg.Offer);
            w.Write(Id);
            w.Write(Total);
            w.Write(Count);
            w.Write((ushort)n.Length);
            w.Write(n);
            w.Flush();
            return ms.ToArray();
        }

        // Tür baytı okunduktan sonra gövdeyi okur
        public static FileOffer Read(Stream s)
        {
            byte[] h = new byte[22];
            InputMsg.ReadExact(s, h, 22);
            var o = new FileOffer
            {
                Id = BitConverter.ToInt64(h, 0),
                Total = BitConverter.ToInt64(h, 8),
                Count = BitConverter.ToInt32(h, 16)
            };
            int nl = BitConverter.ToUInt16(h, 20);
            byte[] n = new byte[nl];
            InputMsg.ReadExact(s, n, nl);
            o.Name = Encoding.UTF8.GetString(n);
            return o;
        }
    }

    // Devam eden bir indirme (alan tarafta)
    class FileDownload
    {
        public volatile bool Cancel;
        public volatile bool Done;
        public long Total;
        public long Received;               // Interlocked ile okunur
        public string Error;
        public readonly List<string> TopItems = new List<string>();
    }

    class FileTransfer
    {
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("SMF1");
        const byte EntryEnd = 0, EntryDir = 1, EntryFile = 2, EntryError = 255;

        [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();

        readonly Dictionary<long, string[]> offers = new Dictionary<long, string[]>();
        readonly List<long> offerOrder = new List<long>();
        readonly Random rnd = new Random();
        uint lastSeq;
        TcpListener listener;
        Thread thread;
        volatile bool running;

        public Func<IPAddress, bool> IsAllowed;   // sadece diğer bilgisayardan gelen isteklere izin
        public volatile int LimitPercent = 70;    // ağ hızının yüzde kaçı kullanılsın (100 = sınırsız)

        public bool Running { get { return running; } }
        public int Port { get; private set; }

        public static string IncomingRoot
        {
            get
            {
                return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SesMerkezi"), "Gelen");
            }
        }

        // ------------------------------------------------------------ Teklif (gönderen taraf)

        // UI iş parçacığında çağrılır. Panoya son geçişten beri YENİ dosya kopyalandıysa yollarını döner.
        // Bu programın kendi aldığı (Gelen klasöründeki) dosyalar geri gönderilmez.
        public string[] TakeNewClipboardFiles()
        {
            try
            {
                uint seq = GetClipboardSequenceNumber();
                if (seq == lastSeq) return null;
                if (!Clipboard.ContainsFileDropList()) return null;
                lastSeq = seq;
                StringCollection list = Clipboard.GetFileDropList();
                var paths = new List<string>();
                string root = IncomingRoot.TrimEnd('\\') + "\\";
                foreach (string p in list)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    if (p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(p) || Directory.Exists(p)) paths.Add(p);
                }
                return paths.Count > 0 ? paths.ToArray() : null;
            }
            catch { return null; }
        }

        // Arka planda çağrılabilir: boyutları hesaplar, teklifi kaydeder.
        public FileOffer CreateOffer(string[] paths)
        {
            if (paths == null || paths.Length == 0) return null;
            long total = 0;
            int count = 0;
            foreach (string p in paths)
            {
                foreach (var e in Walk(p))
                {
                    if (!e.IsDir) { total += e.Size; count++; }
                }
            }
            if (count == 0 && !HasDir(paths)) return null;
            long id;
            lock (offers)
            {
                byte[] b = new byte[8];
                rnd.NextBytes(b);
                id = BitConverter.ToInt64(b, 0);
                offers[id] = paths;
                offerOrder.Add(id);
                while (offerOrder.Count > 5) { offers.Remove(offerOrder[0]); offerOrder.RemoveAt(0); }
            }
            string first = Path.GetFileName(paths[0].TrimEnd('\\'));
            string name = paths.Length == 1 ? first : first + " ve " + (paths.Length - 1) + " öğe daha";
            return new FileOffer { Id = id, Total = total, Count = count, Name = name };
        }

        static bool HasDir(string[] paths)
        {
            foreach (string p in paths) if (Directory.Exists(p)) return true;
            return false;
        }

        class Entry { public string Rel; public string Full; public bool IsDir; public long Size; }

        // Dosya/klasörü (alt klasörleriyle) gezer. Rel: üst öğenin adından başlayan göreli yol.
        static IEnumerable<Entry> Walk(string top)
        {
            var result = new List<Entry>();
            string t = top.TrimEnd('\\');
            string baseName = Path.GetFileName(t);
            if (string.IsNullOrEmpty(baseName)) baseName = "Sürücü";
            if (File.Exists(t))
            {
                long size = 0;
                try { size = new FileInfo(t).Length; } catch { }
                result.Add(new Entry { Rel = baseName, Full = t, IsDir = false, Size = size });
                return result;
            }
            if (!Directory.Exists(t)) return result;
            var stack = new Stack<KeyValuePair<string, string>>();
            stack.Push(new KeyValuePair<string, string>(t, baseName));
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                result.Add(new Entry { Rel = cur.Value, Full = cur.Key, IsDir = true });
                try
                {
                    foreach (string f in Directory.GetFiles(cur.Key))
                    {
                        long size = 0;
                        try { size = new FileInfo(f).Length; } catch { continue; }
                        result.Add(new Entry { Rel = cur.Value + "\\" + Path.GetFileName(f), Full = f, IsDir = false, Size = size });
                    }
                    foreach (string d in Directory.GetDirectories(cur.Key))
                    {
                        try { if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                        stack.Push(new KeyValuePair<string, string>(d, cur.Value + "\\" + Path.GetFileName(d)));
                    }
                }
                catch { }
            }
            return result;
        }

        // ------------------------------------------------------------ Sunucu (gönderen taraf)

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
                Thread t = new Thread(delegate() { try { Serve(c); } catch { } finally { try { c.Close(); } catch { } } });
                t.IsBackground = true;
                t.Start();
            }
        }

        void Serve(TcpClient c)
        {
            IPAddress from = ((IPEndPoint)c.Client.RemoteEndPoint).Address;
            if (IsAllowed == null || !IsAllowed(from)) return;
            c.SendBufferSize = 1 << 20;
            NetworkStream s = c.GetStream();
            s.ReadTimeout = 10000;
            s.WriteTimeout = 30000;

            // İstek: SMF1 + teklif no(8) + alan tarafın ağ hızı(8, bit/sn) + alan tarafın yüzde sınırı(4)
            byte[] h = new byte[24];
            InputMsg.ReadExact(s, h, 24);
            for (int i = 0; i < 4; i++) if (h[i] != Magic[i]) return;
            long id = BitConverter.ToInt64(h, 4);
            long peerSpeed = BitConverter.ToInt64(h, 12);
            int peerPct = BitConverter.ToInt32(h, 20);

            string[] paths;
            lock (offers) offers.TryGetValue(id, out paths);
            if (paths == null) { WriteError(s, "Bu dosyalar artık sunulmuyor. Diğer bilgisayarda tekrar kopyalayıp geçiş yapın."); return; }

            long own = LinkSpeed(((IPEndPoint)c.Client.LocalEndPoint).Address);
            long speed = own > 0 && peerSpeed > 0 ? Math.Min(own, peerSpeed) : Math.Max(own, peerSpeed);
            int pct = Math.Min(LimitPercent, peerPct > 0 ? peerPct : 100);
            long rate = speed > 0 && pct < 100 ? speed / 8 * pct / 100 : 0; // bayt/sn, 0 = sınırsız
            var th = new Throttle(rate);

            byte[] buf = new byte[64 * 1024];
            foreach (string p in paths)
            {
                foreach (var e in Walk(p))
                {
                    if (e.IsDir) { WriteHeader(s, EntryDir, e.Rel); continue; }
                    FileStream fs;
                    try { fs = new FileStream(e.Full, FileMode.Open, FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete, 1 << 16); }
                    catch { continue; } // açılamayan dosya (kullanımda/izin yok) atlanır
                    using (fs)
                    {
                        long len = fs.Length;
                        WriteHeader(s, EntryFile, e.Rel);
                        s.Write(BitConverter.GetBytes(len), 0, 8);
                        long left = len;
                        while (left > 0)
                        {
                            int want = (int)Math.Min(buf.Length, left);
                            int n = fs.Read(buf, 0, want);
                            if (n <= 0) { Array.Clear(buf, 0, want); n = want; } // dosya küçüldüyse boşlukla tamamla
                            s.Write(buf, 0, n);
                            left -= n;
                            th.Wait(n);
                        }
                    }
                }
            }
            s.WriteByte(EntryEnd);
            s.Flush();
        }

        static void WriteHeader(Stream s, byte type, string rel)
        {
            byte[] r = Encoding.UTF8.GetBytes(rel.Replace('\\', '/'));
            byte[] h = new byte[3 + r.Length];
            h[0] = type;
            h[1] = (byte)r.Length;
            h[2] = (byte)(r.Length >> 8);
            Buffer.BlockCopy(r, 0, h, 3, r.Length);
            s.Write(h, 0, h.Length);
        }

        static void WriteError(Stream s, string msg)
        {
            try { WriteHeader(s, EntryError, msg); s.Flush(); } catch { }
        }

        // Saniyede en fazla "rate" bayt gönderilsin diye bekletir.
        class Throttle
        {
            readonly long rate;
            readonly Stopwatch sw = Stopwatch.StartNew();
            long sent;
            public Throttle(long rate) { this.rate = rate; }
            public void Wait(int n)
            {
                if (rate <= 0) return;
                sent += n;
                double ahead = (double)sent / rate - sw.Elapsed.TotalSeconds;
                if (ahead > 0.002) Thread.Sleep((int)Math.Min(1000, ahead * 1000));
            }
        }

        // Bu IP adresine sahip ağ bağdaştırıcısının hızı (bit/sn); bulunamazsa 0
        public static long LinkSpeed(IPAddress local)
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.Equals(local)) return ni.Speed > 0 ? ni.Speed : 0;
                }
            }
            catch { }
            return 0;
        }

        // ------------------------------------------------------------ İndirme (alan taraf)

        // Arka plan iş parçacığında çalışır. Bitince d.Done = true olur (d.Error doluysa başarısız).
        public static void RunDownload(FileDownload d, IPAddress peer, int port, long offerId, int pct)
        {
            TcpClient c = null;
            string dest = null;
            try
            {
                string root = IncomingRoot;
                Directory.CreateDirectory(root);
                DeleteOld(root, TimeSpan.Zero); // önceki (yapıştırılmamış) aktarımları temizle

                var drive = new DriveInfo(Path.GetPathRoot(root));
                if (drive.AvailableFreeSpace < d.Total + 200L * 1024 * 1024)
                    throw new Exception("Diskte yeterli yer yok (" + drive.Name + " sürücüsünde " +
                                        FormatSize(drive.AvailableFreeSpace) + " boş, " + FormatSize(d.Total) + " gerekli).");

                c = new TcpClient();
                c.ReceiveBufferSize = 1 << 20;
                IAsyncResult ar = c.BeginConnect(peer, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(3000))
                    throw new Exception("Diğer bilgisayara bağlanılamadı (" + peer + ":" + port + "). Güvenlik duvarı izni eklendi mi?");
                c.EndConnect(ar);
                NetworkStream s = c.GetStream();
                s.ReadTimeout = 30000;

                long mySpeed = LinkSpeed(((IPEndPoint)c.Client.LocalEndPoint).Address);
                byte[] req = new byte[24];
                Buffer.BlockCopy(Magic, 0, req, 0, 4);
                BitConverter.GetBytes(offerId).CopyTo(req, 4);
                BitConverter.GetBytes(mySpeed).CopyTo(req, 12);
                BitConverter.GetBytes(pct).CopyTo(req, 20);
                s.Write(req, 0, req.Length);

                dest = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
                Directory.CreateDirectory(dest);
                string destFull = Path.GetFullPath(dest).TrimEnd('\\') + "\\";

                byte[] buf = new byte[64 * 1024];
                byte[] hh = new byte[3];
                while (true)
                {
                    if (d.Cancel) throw new OperationCanceledException();
                    InputMsg.ReadExact(s, hh, 1);
                    byte type = hh[0];
                    if (type == EntryEnd) break;
                    InputMsg.ReadExact(s, hh, 2);
                    int rl = hh[0] | (hh[1] << 8);
                    byte[] rb = new byte[rl];
                    InputMsg.ReadExact(s, rb, rl);
                    string rel = Encoding.UTF8.GetString(rb);
                    if (type == EntryError) throw new Exception(rel);

                    string full = SafeCombine(destFull, rel);
                    if (rel.IndexOf('/') < 0) d.TopItems.Add(full);

                    if (type == EntryDir) { Directory.CreateDirectory(full); continue; }
                    if (type != EntryFile) throw new Exception("Beklenmeyen veri alındı.");

                    byte[] lb = new byte[8];
                    InputMsg.ReadExact(s, lb, 8);
                    long len = BitConverter.ToInt64(lb, 0);
                    if (len < 0) throw new Exception("Geçersiz dosya boyutu.");

                    Directory.CreateDirectory(Path.GetDirectoryName(full));
                    using (var fs = new FileStream(full, FileMode.Create, FileAccess.Write, System.IO.FileShare.None, 1 << 16))
                    {
                        long left = len;
                        while (left > 0)
                        {
                            if (d.Cancel) throw new OperationCanceledException();
                            int n = s.Read(buf, 0, (int)Math.Min(buf.Length, left));
                            if (n <= 0) throw new IOException("Bağlantı koptu.");
                            fs.Write(buf, 0, n);
                            left -= n;
                            Interlocked.Add(ref d.Received, n);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                d.Error = "İptal edildi.";
            }
            catch (Exception ex)
            {
                d.Error = ex.Message;
            }
            finally
            {
                try { if (c != null) c.Close(); } catch { }
                if (d.Error != null && dest != null) { try { Directory.Delete(dest, true); } catch { } }
                d.Done = true;
            }
        }

        // Göreli yolu hedef klasörün DIŞINA çıkamayacak şekilde birleştirir.
        static string SafeCombine(string destFull, string rel)
        {
            if (string.IsNullOrEmpty(rel)) throw new Exception("Geçersiz dosya adı.");
            string[] parts = rel.Split('/');
            foreach (string part in parts)
            {
                if (part.Length == 0 || part == "." || part == ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new Exception("Geçersiz dosya adı: " + rel);
            }
            string full = Path.GetFullPath(Path.Combine(destFull, string.Join("\\", parts)));
            if (!full.StartsWith(destFull, StringComparison.OrdinalIgnoreCase)) throw new Exception("Geçersiz dosya adı: " + rel);
            return full;
        }

        // Gelen klasöründeki eski aktarım klasörlerini siler.
        public static void DeleteOld(string root, TimeSpan olderThan)
        {
            try
            {
                if (!Directory.Exists(root)) return;
                foreach (string dir in Directory.GetDirectories(root))
                {
                    try
                    {
                        if (DateTime.Now - Directory.GetCreationTime(dir) >= olderThan) Directory.Delete(dir, true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // UI iş parçacığında: alınan dosyaları panoya "kes" olarak koyar; Ctrl+V ile yapıştırılınca taşınır.
        public static bool PutOnClipboard(List<string> items)
        {
            try
            {
                var files = new StringCollection();
                foreach (string f in items) files.Add(f);
                var data = new DataObject();
                data.SetFileDropList(files);
                data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(2))); // 2 = taşı
                Clipboard.SetDataObject(data, true);
                return true;
            }
            catch { return false; }
        }

        public static string FormatSize(long b)
        {
            if (b >= 1024L * 1024 * 1024) return (b / (1024.0 * 1024 * 1024)).ToString("0.0") + " GB";
            if (b >= 1024L * 1024) return (b / (1024.0 * 1024)).ToString("0.0") + " MB";
            if (b >= 1024) return (b / 1024.0).ToString("0") + " KB";
            return b + " bayt";
        }
    }
}
