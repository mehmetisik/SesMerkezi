// Ses Merkezi - ayar dosyalarını güvenli kaydetme, yedekleme ve geri yükleme.
// C# 5 uyumludur.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SesMerkezi
{
    // Ayar dosyası yarım kalmasın: önce geçici dosyaya yazılır, sonra tek adımda asıl dosyanın yerine konur.
    // Bir önceki hali ".yedek" uzantısıyla durur; asıl dosya bozuksa ya da yoksa o okunur.
    static class SafeFile
    {
        // Ayar klasörlerinin bulunduğu yer (%APPDATA%)
        public static string Root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        // Yedek geri yüklendikten sonra kapanan program eski ayarları üstüne yazmasın.
        public static bool Frozen;

        public static string BridgePath { get { return Path.Combine(Path.Combine(Root, "SesKoprusu"), "ayarlar.txt"); } }
        public static string MicPath { get { return Path.Combine(Path.Combine(Root, "MicMuter"), "settings.ini"); } }

        public static void WriteLines(string path, IEnumerable<string> lines, bool bom)
        {
            if (Frozen) return;
            var sb = new StringBuilder();
            foreach (string s in lines) sb.Append(s).Append("\r\n");
            byte[] text = new UTF8Encoding(false).GetBytes(sb.ToString());
            byte[] pre = bom ? Encoding.UTF8.GetPreamble() : new byte[0];
            byte[] data = new byte[pre.Length + text.Length];
            Buffer.BlockCopy(pre, 0, data, 0, pre.Length);
            Buffer.BlockCopy(text, 0, data, pre.Length, text.Length);
            if (SameContent(path, data)) return; // değişiklik yoksa diske yazma

            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(true); // gerçekten diske yazılsın
            }
            if (!File.Exists(path)) { File.Move(tmp, path); return; }
            try { File.Replace(tmp, path, path + ".yedek", true); }
            catch
            {
                // Dosya o an başka bir programca (ör. virüs tarayıcı) tutuluyorsa eski yöntemle yaz
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
        }

        static bool SameContent(string path, byte[] data)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length != data.Length) return false;
                byte[] old = File.ReadAllBytes(path);
                if (old.Length != data.Length) return false;
                for (int i = 0; i < old.Length; i++) if (old[i] != data[i]) return false;
                return true;
            }
            catch { return false; }
        }

        // Asıl dosya sağlamsa onu, değilse bir önceki halini okur. İkisi de yoksa boş liste döner.
        public static string[] ReadLines(string path)
        {
            foreach (string p in new[] { path, path + ".yedek" })
            {
                try
                {
                    if (!File.Exists(p)) continue;
                    string[] lines = File.ReadAllLines(p, Encoding.UTF8);
                    if (LooksValid(lines)) return lines;
                }
                catch { }
            }
            return new string[0];
        }

        // Elektrik kesintisinde bozulan dosya genelde boş ya da sıfır baytlarıyla dolu olur.
        public static bool LooksValid(ICollection<string> lines)
        {
            bool any = false;
            foreach (string s in lines)
            {
                if (s.IndexOf('\0') >= 0) return false;
                if (s.IndexOf('=') > 0) any = true;
            }
            return any;
        }
    }

    // Bütün ayarları tek dosyada saklar / geri yükler.
    static class SettingsBackup
    {
        public const string Extension = ".smyedek";
        const string Header = "SES MERKEZI AYAR YEDEGI 1";
        const string BridgeSection = "[SesKoprusu]", MicSection = "[MicMuter]";

        public static void ExportTo(string file)
        {
            var all = new List<string> { Header, BridgeSection };
            all.AddRange(SafeFile.ReadLines(SafeFile.BridgePath));
            string[] mic = SafeFile.ReadLines(SafeFile.MicPath);
            if (mic.Length > 0) { all.Add(MicSection); all.AddRange(mic); }
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllLines(file, all.ToArray(), Encoding.UTF8);
        }

        // Dosya uygun değilse hiçbir şeyi değiştirmeden hata verir. Önceki ayarlar ayrıca saklanır.
        public static void ImportFrom(string file)
        {
            const string bad = "Bu dosya bir Ses Merkezi ayar yedeği değil ya da bozuk.";
            if (new FileInfo(file).Length > 1024 * 1024) throw new Exception(bad);
            string[] lines = File.ReadAllLines(file, Encoding.UTF8);
            if (lines.Length == 0 || lines[0].Trim() != Header) throw new Exception(bad);
            var bridge = new List<string>();
            var mic = new List<string>();
            List<string> cur = null;
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i] == BridgeSection) cur = bridge;
                else if (lines[i] == MicSection) cur = mic;
                else if (cur != null && lines[i].Length > 0) cur.Add(lines[i]);
            }
            if (!SafeFile.LooksValid(bridge) || (mic.Count > 0 && !SafeFile.LooksValid(mic))) throw new Exception(bad);

            ExportTo(BeforeRestorePath);
            SafeFile.WriteLines(SafeFile.BridgePath, bridge, true);
            if (mic.Count > 0) SafeFile.WriteLines(SafeFile.MicPath, mic, false);
        }

        public static string BeforeRestorePath
        {
            get { return Path.Combine(Path.Combine(SafeFile.Root, "SesKoprusu"), "geri-yukleme-oncesi" + Extension); }
        }
    }
}
