// Ses Merkezi - Ağ taraması
// Yerel ağdaki cihazları bulur (ping + ARP tablosu + ad çözümleme) ve Ses Merkezi
// çalışan bilgisayarlardan durumlarını sorar (uzaktan kontrol portu, "SKN?" mesajı).
// C# 5 uyumludur.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SesKoprusu
{
    // Ses Merkezi durum bayrakları (SKN! cevabında)
    static class NetFlags
    {
        public const int Listening = 1;       // ses almaya hazır (dinliyor)
        public const int AudioIn = 2;         // şu an ses geliyor
        public const int Sending = 4;         // ses gönderiyor
        public const int SendPaused = 8;      // gönderim duraklatılmış
        public const int Input = 16;          // klavye/fare paylaşımı açık
        public const int Files = 32;          // dosya aktarımı hazır
        public const int Mic = 64;            // mikrofon özellikleri açık
        public const int Controlled = 128;    // şu an diğer bilgisayardan klavye/fare ile kontrol ediliyor
        public const int Rdp = 256;           // Windows Uzak Masaüstü açık
    }

    class NetDevice
    {
        public IPAddress Ip;
        public string Name = "";
        public string Mac = "";
        public bool IsSelf;
        public bool HasSM;          // Ses Merkezi çalışıyor
        public int Flags;
        public int RecvPort, SendPort; // o bilgisayarın ses alma / gönderme portu (0 = bilinmiyor)
        public int LastSeenTick;

        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(Name)) return Name + (IsSelf ? " (bu bilgisayar)" : "");
                return IsSelf ? "(bu bilgisayar)" : "(adı bilinmiyor)";
            }
        }

        public bool Has(int f) { return (Flags & f) != 0; }

        public string ShortStatus
        {
            get
            {
                if (!HasSM) return "";
                var p = new List<string>();
                if (Has(NetFlags.Listening)) p.Add(Has(NetFlags.AudioIn) ? "ses alıyor" : "dinliyor");
                if (Has(NetFlags.Sending)) p.Add(Has(NetFlags.SendPaused) ? "gönderim duraklatıldı" : "ses gönderiyor");
                if (!Has(NetFlags.Listening) && !Has(NetFlags.Sending)) p.Add("ses kapalı");
                if (Has(NetFlags.Input)) p.Add("klavye/fare");
                if (Has(NetFlags.Files)) p.Add("dosya");
                if (Has(NetFlags.Rdp)) p.Add("RDP");
                return string.Join(" · ", p.ToArray());
            }
        }

        public string Details
        {
            get
            {
                var sb = new StringBuilder();
                sb.Append(DisplayName).Append("   ").Append(Ip);
                if (Mac.Length > 0) sb.Append("   MAC ").Append(Mac);
                sb.Append("\n");
                if (!HasSM)
                {
                    sb.Append("Ses Merkezi bulunamadı (kurulu değil, kapalı ya da Ayarlar'da \"Uzaktan kontrol\" işaretsiz).");
                    return sb.ToString();
                }
                sb.Append("Ses: ");
                if (Has(NetFlags.Listening)) sb.Append(Has(NetFlags.AudioIn) ? "ses alıyor" : "dinliyor, ses almaya hazır");
                else if (Has(NetFlags.Sending)) sb.Append(Has(NetFlags.SendPaused) ? "gönderim duraklatıldı" : "ses gönderiyor");
                else sb.Append("kapalı");
                if (Has(NetFlags.Listening) && Has(NetFlags.Sending)) sb.Append(", ayrıca ses gönderiyor");
                sb.Append("\nKlavye/fare paylaşımı: ").Append(Has(NetFlags.Input) ? "açık" : "kapalı");
                if (Has(NetFlags.Controlled)) sb.Append(" (şu an diğer bilgisayardan kontrol ediliyor)");
                sb.Append("   Dosya aktarımı: ").Append(Has(NetFlags.Files) ? "hazır" : "kapalı");
                sb.Append("\nUzak Masaüstü: ").Append(Has(NetFlags.Rdp) ? "açık" : "kapalı");
                sb.Append("   Mod: ").Append(Has(NetFlags.Mic) ? "tam (mikrofon dahil)" : "sadece Ses Köprüsü");
                return sb.ToString();
            }
        }
    }

    static class NetScanner
    {
        public static readonly byte[] NetQ = Encoding.ASCII.GetBytes("SKN?");
        public static readonly byte[] NetR = Encoding.ASCII.GetBytes("SKN!");
        public const byte Version = 4;

        // SKN! + sürüm(1) + bayraklar(2) + alma portu(2) + gönderme portu(2) + bilgisayar adı
        public static byte[] MakeReply(int flags, int recvPort, int sendPort)
        {
            byte[] name = Encoding.UTF8.GetBytes(Environment.MachineName);
            byte[] r = new byte[11 + name.Length];
            Buffer.BlockCopy(NetR, 0, r, 0, 4);
            r[4] = Version;
            r[5] = (byte)flags;
            r[6] = (byte)(flags >> 8);
            r[7] = (byte)recvPort; r[8] = (byte)(recvPort >> 8);
            r[9] = (byte)sendPort; r[10] = (byte)(sendPort >> 8);
            Buffer.BlockCopy(name, 0, r, 11, name.Length);
            return r;
        }

        // Ses Merkezi çalışan bilgisayarlara sorar (yayın + bilinen adresler). Arka planda çağrılır.
        public static Dictionary<string, NetDevice> QuerySesMerkezi(int[] ctlPorts, IEnumerable<IPAddress> extra, int waitMs)
        {
            var found = new Dictionary<string, NetDevice>();
            UdpClient udp = null;
            try
            {
                udp = new UdpClient(0);
                udp.EnableBroadcast = true;
                Proto.DisableConnReset(udp.Client);
                udp.Client.ReceiveTimeout = 200;
                var dests = new List<IPAddress>(Proto.BroadcastAddresses());
                if (extra != null) dests.AddRange(extra);
                foreach (int ctlPort in ctlPorts)
                    foreach (IPAddress a in dests)
                    {
                        try { udp.Send(NetQ, NetQ.Length, new IPEndPoint(a, ctlPort)); } catch { }
                    }
                int end = Environment.TickCount + waitMs;
                while (Environment.TickCount - end < 0)
                {
                    IPEndPoint from = null;
                    byte[] d;
                    try { d = udp.Receive(ref from); }
                    catch { continue; }
                    if (d.Length < 7 || !Proto.StartsWith(d, d.Length, NetR)) continue;
                    var dev = new NetDevice
                    {
                        Ip = from.Address,
                        HasSM = true,
                        Flags = d[5] | (d[6] << 8),
                        LastSeenTick = Environment.TickCount
                    };
                    if (d[4] >= 4 && d.Length >= 11)
                    {
                        dev.RecvPort = d[7] | (d[8] << 8);
                        dev.SendPort = d[9] | (d[10] << 8);
                        dev.Name = Encoding.UTF8.GetString(d, 11, d.Length - 11);
                    }
                    else dev.Name = Encoding.UTF8.GetString(d, 7, d.Length - 7);
                    found[from.Address.ToString()] = dev;
                }
            }
            catch { }
            finally { try { if (udp != null) udp.Close(); } catch { } }
            return found;
        }

        // Tam tarama. Arka planda çağrılır; progress UI'ya yazı iletir (arka plandan).
        public static List<NetDevice> Scan(int[] ctlPorts, Action<string> progress)
        {
            var targets = new List<IPAddress>();
            var self = new HashSet<string>();
            foreach (var net in LocalNetworks())
            {
                self.Add(net.Key.ToString());
                foreach (IPAddress ip in Hosts(net.Key, net.Value))
                    if (!targets.Contains(ip)) targets.Add(ip);
            }

            // 1) Ses Merkezi'ne sor (paralel başlasın diye ayrı iş parçacığında)
            Dictionary<string, NetDevice> sm = null;
            Thread smThread = new Thread(delegate() { sm = QuerySesMerkezi(ctlPorts, null, 1500); });
            smThread.IsBackground = true;
            smThread.Start();

            // 2) Ping taraması (cevap vermeyen cihazlar da ARP tablosuna düşer)
            if (progress != null) progress("Ağ taranıyor (" + targets.Count + " adres)...");
            var alive = new HashSet<string>();
            RunParallel(targets, 64, delegate(IPAddress ip)
            {
                try
                {
                    using (var p = new Ping())
                    {
                        PingReply r = p.Send(ip, 500);
                        if (r != null && r.Status == IPStatus.Success) lock (alive) alive.Add(ip.ToString());
                    }
                }
                catch { }
            });

            // 3) ARP tablosu (ping'e cevap vermeyen Windows bilgisayarlar vb.)
            var devices = new Dictionary<string, NetDevice>();
            Dictionary<string, string> arp = ReadArpTable();
            foreach (IPAddress ip in targets)
            {
                string k = ip.ToString();
                string mac;
                bool inArp = arp.TryGetValue(k, out mac);
                if (alive.Contains(k) || inArp || self.Contains(k))
                    devices[k] = new NetDevice { Ip = ip, Mac = mac ?? "", IsSelf = self.Contains(k) };
            }

            smThread.Join(3000);
            if (sm != null)
            {
                foreach (var kv in sm)
                {
                    NetDevice d;
                    if (devices.TryGetValue(kv.Key, out d))
                    {
                        d.HasSM = true; d.Flags = kv.Value.Flags; d.Name = kv.Value.Name; d.LastSeenTick = kv.Value.LastSeenTick;
                        d.RecvPort = kv.Value.RecvPort; d.SendPort = kv.Value.SendPort;
                    }
                    else devices[kv.Key] = kv.Value;
                    if (self.Contains(kv.Key)) devices[kv.Key].IsSelf = true;
                }
            }

            // 4) Adlar (Ses Merkezi adını kendisi söyledi; diğerleri için ad çözümleme)
            if (progress != null) progress("Cihaz adları bulunuyor...");
            var noName = new List<NetDevice>();
            foreach (NetDevice d in devices.Values)
            {
                if (d.IsSelf && string.IsNullOrEmpty(d.Name)) d.Name = Environment.MachineName;
                if (string.IsNullOrEmpty(d.Name)) noName.Add(d);
            }
            RunParallel(noName, 32, delegate(NetDevice d)
            {
                string n = ResolveName(d.Ip, 1500);
                if (!string.IsNullOrEmpty(n)) d.Name = n;
            });

            var list = new List<NetDevice>(devices.Values);
            list.Sort(delegate(NetDevice a, NetDevice b)
            {
                if (a.HasSM != b.HasSM) return a.HasSM ? -1 : 1;
                return IpKey(a.Ip).CompareTo(IpKey(b.Ip));
            });
            return list;
        }

        static uint IpKey(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return b.Length == 4 ? ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3] : 0;
        }

        static void RunParallel<T>(List<T> items, int workers, Action<T> work)
        {
            int next = -1;
            var threads = new List<Thread>();
            int n = Math.Min(workers, Math.Max(1, items.Count));
            for (int i = 0; i < n; i++)
            {
                Thread t = new Thread(delegate()
                {
                    while (true)
                    {
                        int idx = Interlocked.Increment(ref next);
                        if (idx >= items.Count) break;
                        try { work(items[idx]); } catch { }
                    }
                });
                t.IsBackground = true;
                t.Start();
                threads.Add(t);
            }
            foreach (Thread t in threads) t.Join(30000);
        }

        static string ResolveName(IPAddress ip, int timeoutMs)
        {
            try
            {
                IAsyncResult ar = Dns.BeginGetHostEntry(ip, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return null;
                IPHostEntry e = Dns.EndGetHostEntry(ar);
                string n = e.HostName;
                if (string.IsNullOrEmpty(n) || n == ip.ToString()) return null;
                int dot = n.IndexOf('.');
                if (dot > 0) n = n.Substring(0, dot); // "MEDYA-PC.lan" -> "MEDYA-PC"
                return n;
            }
            catch { return null; }
        }

        // Bu bilgisayarın (ağ geçidi olan) IPv4 ağları: adres -> maske
        static List<KeyValuePair<IPAddress, IPAddress>> LocalNetworks()
        {
            var r = new List<KeyValuePair<IPAddress, IPAddress>>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties props = ni.GetIPProperties();
                    if (props.GatewayAddresses.Count == 0) continue; // sanal bağdaştırıcıları atla
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        r.Add(new KeyValuePair<IPAddress, IPAddress>(ua.Address, ua.IPv4Mask));
                    }
                }
            }
            catch { }
            return r;
        }

        // Ağdaki adresler (büyük ağlarda yalnızca bu bilgisayarın bulunduğu /24)
        static List<IPAddress> Hosts(IPAddress ip, IPAddress mask)
        {
            var list = new List<IPAddress>();
            uint a = IpKey(ip), m = IpKey(mask);
            if (m < 0xFFFFFC00u) m = 0xFFFFFF00u; // /22'den büyükse /24 ile sınırla
            uint netw = a & m, bcast = netw | ~m;
            for (uint h = netw + 1; h < bcast; h++)
                list.Add(new IPAddress(new byte[] { (byte)(h >> 24), (byte)(h >> 16), (byte)(h >> 8), (byte)h }));
            return list;
        }

        // ------------------------------------------------------------ ARP tablosu
        [DllImport("iphlpapi.dll")]
        static extern int GetIpNetTable(IntPtr table, ref int size, bool order);

        static Dictionary<string, string> ReadArpTable()
        {
            var r = new Dictionary<string, string>();
            int size = 0;
            GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 0) return r;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetIpNetTable(buf, ref size, false) != 0) return r;
                int count = Marshal.ReadInt32(buf);
                for (int i = 0; i < count; i++)
                {
                    IntPtr row = new IntPtr(buf.ToInt64() + 4 + i * 24);
                    int macLen = Marshal.ReadInt32(row, 4);
                    int addr = Marshal.ReadInt32(row, 16);
                    int type = Marshal.ReadInt32(row, 20);
                    if (type == 2 || macLen != 6) continue; // geçersiz kayıt
                    byte[] mac = new byte[6];
                    for (int j = 0; j < 6; j++) mac[j] = Marshal.ReadByte(row, 8 + j);
                    if ((mac[0] & 1) != 0) continue; // yayın/çoklu yayın
                    bool zero = true;
                    foreach (byte x in mac) if (x != 0) zero = false;
                    if (zero) continue;
                    var ip = new IPAddress(BitConverter.GetBytes(addr));
                    r[ip.ToString()] = BitConverter.ToString(mac).Replace('-', ':');
                }
            }
            catch { }
            finally { Marshal.FreeHGlobal(buf); }
            return r;
        }
    }
}
