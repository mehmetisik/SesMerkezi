// Ses Merkezi - MicMuter ve Ses Köprüsü'nün birleşik hali.
//   Mikrofon.cs : kısayolla mikrofon susturma, bas-konuş, sağırlaştırma (eski MicMuter)
//   Kopru.cs    : bilgisayarlar arası ses aktarma + ana pencere (eski Ses Köprüsü)
//   MikAktar.cs : bir bilgisayarın mikrofonunu diğerine düşük gecikmeyle aktarma
//   SesMerkezi.cs (bu dosya): programın başlangıcı, ikisini birbirine bağlar.
// Derleme: Derle.bat (Windows'ta hazır gelen .NET Framework 4 derleyicisiyle). C# 5 uyumludur.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Ses Merkezi")]
[assembly: System.Reflection.AssemblyProduct("Ses Merkezi")]
[assembly: System.Reflection.AssemblyVersion("3.4.0.0")]

namespace SesMerkezi
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            bool tray = false;
            foreach (string a in args)
                if (a.Equals("/tray", StringComparison.OrdinalIgnoreCase)) tray = true;

            bool created;
            using (var mtx = new Mutex(true, "SesMerkezi_SingleInstance_4C91B7", out created))
            {
                if (!created)
                {
                    MessageBox.Show("Ses Merkezi zaten çalışıyor (saatin yanındaki sistem tepsisine bakın).", "Ses Merkezi");
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                // Beklenmeyen hatalar: sebebini hata.log'a yaz; pencere tarafındaki hatalarda program kapanmasın
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    LogCrash(e.Exception, false);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    LogCrash(e.ExceptionObject as Exception, true);
                };
                CloseOldVersions(tray);
                MigrateAutostart();
                Application.Run(new AppHost(tray));
            }
            // Tek kopya kilidi bırakıldıktan sonra: ayar yedeği geri yüklendiyse yeniden aç
            if (RestartRequested)
            {
                try { Process.Start(Application.ExecutablePath); } catch { }
            }
        }

        public static bool RestartRequested;

        static int lastCrashTick;

        public static string LogPath
        {
            get { return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SesKoprusu"), "hata.log"); }
        }

        static void LogCrash(Exception ex, bool fatal)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath, "==== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                    (fatal ? "  (program kapandı)" : "  (program çalışmaya devam etti)") + "\r\n" +
                    (ex != null ? ex.ToString() : "(bilinmeyen hata)") + "\r\n\r\n");
            }
            catch { }
            if (fatal) return;
            if (Environment.TickCount - lastCrashTick < 60000) return; // dakikada en fazla bir uyarı
            lastCrashTick = Environment.TickCount;
            try
            {
                MessageBox.Show("Ses Merkezi'nde bir hata oluştu ama program çalışmaya devam ediyor.\n\n" +
                    (ex != null ? ex.Message : "") + "\n\nAyrıntılar şu dosyaya yazıldı:\n" + LogPath,
                    "Ses Merkezi - Hata", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch { }
        }

        // Eski MicMuter / Ses Köprüsü hâlâ açıksa aynı kısayolları ve portları kullandıkları için çakışır.
        static void CloseOldVersions(bool silent)
        {
            var olds = new List<Process>();
            foreach (string n in new[] { "MicMuter", "SesKoprusu" })
            {
                try { olds.AddRange(Process.GetProcessesByName(n)); } catch { }
            }
            if (olds.Count == 0) return;
            try
            {
                // Windows açılışında (tepsiden) sormadan kapat; elle açılınca sor.
                bool close = silent || MessageBox.Show(
                    "Eski MicMuter / Ses Köprüsü programı hâlâ çalışıyor. Ses Merkezi ile aynı kısayolları ve " +
                    "portları kullandıkları için birlikte düzgün çalışmazlar.\n\nŞimdi kapatılsınlar mı?",
                    "Ses Merkezi", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                if (!close) return;
                foreach (Process p in olds)
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
            }
            finally
            {
                foreach (Process p in olds) { try { p.Dispose(); } catch { } }
            }
        }

        // Eski programların "Windows açılınca başlat" kayıtlarını kaldırır; biri açıksa
        // Ses Merkezi için aynı ayarı açar.
        static void MigrateAutostart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    bool had = false;
                    foreach (string n in new[] { "MicMuter", "SesKoprusu" })
                    {
                        if (k.GetValue(n) != null) { had = true; k.DeleteValue(n, false); }
                    }
                    if (had && k.GetValue("SesMerkezi") == null)
                        k.SetValue("SesMerkezi", "\"" + Application.ExecutablePath + "\" /tray");
                }
            }
            catch { }
        }
    }

    // Tek tepsi simgesi (mikrofon motoru) + tek pencere (Ses Köprüsü ana penceresi)
    class AppHost : ApplicationContext
    {
        readonly MicMuter.MicEngine mic;
        readonly SesKoprusu.MainForm window;
        bool exiting, windowClosed;

        public AppHost(bool startInTray)
        {
            // "Sadece Ses Köprüsü" modu ayarı (Ayarlar sekmesindeki "Mikrofon özelliklerini kullan")
            bool micEnabled = new SesKoprusu.Settings().GetBool("f_mikrofon", true);
            mic = new MicMuter.MicEngine(startInTray, micEnabled, AboutForm.LoadIconImage(32));
            window = new SesKoprusu.MainForm(mic);
            mic.OpenWindow = delegate { window.ShowFromTray(); };
            mic.ExitRequested = delegate { ExitAll(); };
            window.FormClosed += delegate { windowClosed = true; ExitAll(); };
            window.Initialize();
            if (startInTray) window.StartHidden();
            else window.Show();
        }

        void ExitAll()
        {
            if (exiting) return;
            exiting = true;
            if (!windowClosed) { try { window.ExitApp(); } catch { } }
            try { mic.Shutdown(); } catch { }
            ExitThread();
        }
    }
}
