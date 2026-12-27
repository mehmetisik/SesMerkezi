// Ses Merkezi - Kurulum kontrolü yardımcıları (Yardım sekmesi)
// C# 5 uyumludur.

using System;
using System.Collections;
using System.IO;
using System.Reflection;

namespace SesKoprusu
{
    static class FirewallInfo
    {
        public const int Ok = 0, Missing = 1, Blocked = 2, Unknown = -1;

        // Windows Güvenlik Duvarı'nda bu program için gelen bağlantı izni var mı?
        // Ok: izin var; Missing: izin yok; Blocked: engelleme kuralı var (izinden önce gelir); Unknown: okunamadı.
        // Birkaç yüz kural taranır; arka plan iş parçacığında çağırın.
        public static int Check(string exe)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (t == null) return Unknown;
                object pol = Activator.CreateInstance(t);
                object rules = t.InvokeMember("Rules", BindingFlags.GetProperty, null, pol, null);
                string me = Normalize(exe);
                bool allow = false, block = false;
                foreach (object r in (IEnumerable)rules)
                {
                    try
                    {
                        Type rt = r.GetType();
                        string app = rt.InvokeMember("ApplicationName", BindingFlags.GetProperty, null, r, null) as string;
                        if (string.IsNullOrEmpty(app) || !string.Equals(Normalize(app), me, StringComparison.OrdinalIgnoreCase)) continue;
                        bool enabled = Convert.ToBoolean(rt.InvokeMember("Enabled", BindingFlags.GetProperty, null, r, null));
                        int dir = Convert.ToInt32(rt.InvokeMember("Direction", BindingFlags.GetProperty, null, r, null));
                        int action = Convert.ToInt32(rt.InvokeMember("Action", BindingFlags.GetProperty, null, r, null));
                        if (!enabled || dir != 1) continue;           // 1 = gelen
                        if (action == 0) block = true;                 // 0 = engelle
                        else if (action == 1) allow = true;            // 1 = izin ver
                    }
                    catch { }
                }
                if (block) return Blocked;
                return allow ? Ok : Missing;
            }
            catch { return Unknown; }
        }

        static string Normalize(string path)
        {
            try { return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'))); }
            catch { return path; }
        }
    }
}
