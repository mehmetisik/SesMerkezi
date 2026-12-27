// Ses Merkezi - "Hakkında" penceresi (Yardım sekmesindeki düğmeyle açılır).
// Program her geliştirildiğinde burası da güncellenir: Surum, Tarih, özellikler ve Gecmis().
// (SesMerkezi.cs içindeki AssemblyVersion da aynı sürüme getirilir.)
// C# 5 uyumludur.

using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace SesMerkezi
{
    class AboutForm : Form
    {
        const string Program = "Ses Merkezi";
        const string Surum = "3.4";
        const string Tarih = "24.12.2026";
        const string Gelistiren = "Mehmet Işık";
        const string Kodlayan = "Claude (Anthropic'in yapay zekâ asistanı)";

        static AboutForm current;

        readonly Font normal = new Font("Segoe UI", 9.5f);
        readonly Font bold = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        readonly Font heading = new Font("Segoe UI", 11f, FontStyle.Bold);
        readonly Font title = new Font("Segoe UI", 15f, FontStyle.Bold);
        Bitmap iconImage;

        // Pencere zaten açıksa öne getirir. Ana pencereyi kilitlemez; ana pencere gizlenince kapanır.
        public static void Open(Form owner)
        {
            if (current != null) { current.Activate(); return; }
            current = new AboutForm(owner);
            current.Show(owner);
        }

        AboutForm(Form owner)
        {
            SuspendLayout();
            Text = "Hakkında — " + Program;
            Font = new Font("Segoe UI", 9f);
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 560);
            MinimumSize = new Size(480, 400);
            MinimizeBox = false;
            ShowInTaskbar = false;
            Icon = owner.Icon;

            iconImage = LoadIconImage(128);
            var pic = new PictureBox { Image = iconImage, SizeMode = PictureBoxSizeMode.Zoom };
            pic.SetBounds(14, 12, 64, 64);
            Controls.Add(pic);
            AddLabel(Program, title, SystemColors.ControlText, 90, 8, 510, 30);
            AddLabel("Sürüm " + Surum + " · " + Tarih, normal, SystemColors.GrayText, 92, 38, 510, 20);
            AddLabel(Gelistiren + " için Claude ile birlikte geliştirildi", normal, SystemColors.ControlText, 92, 58, 510, 20);

            var tabs = new TabControl();
            tabs.SetBounds(12, 88, 596, 426);
            tabs.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(tabs);
            ProgramPage(AddPage(tabs, "Ne işe yarar?"));
            KullanimPage(AddPage(tabs, "Nasıl kullanılır?"));
            NasilPage(AddPage(tabs, "Nasıl yapıldı"));
            EmekPage(AddPage(tabs, "Emeği geçenler"));
            GecmisPage(AddPage(tabs, "Sürüm geçmişi"));
            foreach (TabPage p in tabs.TabPages) ((RichTextBox)p.Controls[0]).Select(0, 0);

            var close = new Button { Text = "Kapat" };
            close.SetBounds(508, 522, 100, 28);
            close.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            close.Click += delegate { Close(); };
            Controls.Add(close);
            CancelButton = close; // Esc ile de kapanır
            ActiveControl = close;

            EventHandler ownerHidden = delegate { if (!owner.Visible) Close(); };
            owner.VisibleChanged += ownerHidden;
            FormClosed += delegate
            {
                owner.VisibleChanged -= ownerHidden;
                current = null;
            };
            ResumeLayout(false);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            if (iconImage != null) { iconImage.Dispose(); iconImage = null; }
            normal.Dispose(); bold.Dispose(); heading.Dispose(); title.Dispose();
        }

        // ------------------------------------------------------------ İçerik
        void ProgramPage(RichTextBox r)
        {
            Para(r, "Ses Merkezi, yan yana duran iki bilgisayarı tek bilgisayar gibi rahat kullanmanızı ve mikrofonunuzu " +
                    "tek tuşla açıp kapatmanızı sağlar.");
            Head(r, "Ne zaman işinize yarar?");
            Items(r,
                "Oyunda ya da görüşmede mikrofonu hemen kapatmak istiyorsunuz: bir kısayola basarsınız, kapandığını ekranda görürsünüz.",
                "Müzik ya da film diğer bilgisayarda çalıyor, kulaklığınız buna takılı: diğerinin sesi bu bilgisayardan gelir.",
                "Masada iki bilgisayar var: tek klavye ve fareyle ikisini de kullanırsınız.",
                "Bir dosyayı diğer bilgisayara atacaksınız: burada kopyalar, orada yapıştırırsınız. USB belleğe gerek kalmaz.");
            Para(r, "");
            Para(r, "Mikrofon özellikleri tek bilgisayarda da çalışır. Diğerleri için iki bilgisayar aynı ev ağında olmalı " +
                    "ve ikisinde de Ses Merkezi açık olmalı. Her şey kendi ağınızda kalır; internete hiçbir şey gönderilmez.");
            Para(r, "Adım adım anlatım \"Nasıl kullanılır?\" sekmesindedir.");
            Head(r, "Mikrofon");
            Items(r,
                "Kısayolla susturma/açma; oyun odaktayken de çalışır.",
                "Bas-Konuş: tuşa basılı tutunca mikrofon açılır, bırakınca kapanır.",
                "Sağırlaştırma: mikrofon ve hoparlörü tek tuşla birlikte kapatır.",
                "Türkçe sesli anons, ton ya da kendi .wav dosyanız; ses düzeyleri ayrı ayrı ayarlanır.",
                "Mikrofon kapalıyken ekranda taşınabilen kırmızı simge, \"hâlâ kapalı\" hatırlatması.");
            Head(r, "Ses Köprüsü");
            Items(r,
                "Bir bilgisayarda çalan sesi diğerinde çalar: bütün sistem sesi ya da (Windows destekliyorsa) tek bir program.",
                "Otomatik gecikme ayarı ve paket kaybı koruması.",
                "Diğer bilgisayarın gönderimini uzaktan başlatma/durdurma.",
                "Kısayolla uzak sesi kısma, artırma, kapatma; ekranda bilgi kutusu.",
                "Mikrofon aktarma: bu bilgisayarın mikrofonunu diğerindeki Discord, OBS gibi programlarda kullanma.");
            Head(r, "Klavye/fare ve dosya paylaşımı");
            Items(r,
                "Tek klavye ve fareyle iki bilgisayar: kısayolla ya da fareyi ekran kenarına götürerek geçiş.",
                "Kopyalanan yazı diğer bilgisayara taşınır.",
                "Dosya aktarımı: kopyala → geç → yapıştır. Hız sınırı ve büyük dosyada onay ayarlanabilir.",
                "Bağlantı koparsa klavye/fare kendiliğinden geri döner.");
            Head(r, "Ağ ve kurulum");
            Items(r,
                "Ağdaki cihazları listeleme, Ses Merkezi çalışan bilgisayarların durumunu görme, Uzak Masaüstü açma.",
                "Kurulum kontrolü ve tek tuşla güvenlik duvarı izni.",
                "Bütün ayarları tek dosyaya yedekleme ve geri yükleme.");
        }

        void KullanimPage(RichTextBox r)
        {
            Head(r, "Önce bilmeniz gerekenler");
            Items(r,
                "Program saatin yanındaki simgede çalışır. Simgeye çift tıklayınca pencere açılır, sağ tıklayınca menü çıkar.",
                "Pencereyi çarpıdan kapatmak programı kapatmaz. Tamamen kapatmak için: simgeye sağ tık → Çıkış.");
            Head(r, "İlk kurulum (iki bilgisayarda da bir kez)");
            Steps(r,
                "Ses Merkezi'ni iki bilgisayarda da açın.",
                "Yardım sekmesinde \"Tek Tuşla Kur\"a basın ve yönetici iznini onaylayın. Bu, güvenlik duvarı iznini ekler.",
                "Gönder ve Al sekmelerindeki port numarası iki bilgisayarda da aynı olsun (normalde 24680, değiştirmeyin).",
                "Her açılışta kendiliğinden başlasın isterseniz Ayarlar'da \"Windows açılınca başlat\"ı işaretleyin.");
            Head(r, "Mikrofonu kapatıp açmak");
            Steps(r,
                "Ctrl+Alt+M'ye basın: mikrofon kapanır. Tekrar basın: açılır.",
                "Kısayolu, sesli uyarıyı, ekran simgesini ve Bas-Konuş'u Mikrofon sekmesinden ayarlayıp Kaydet'e basın.");
            Para(r, "Mikrofon sekmesi görünmüyorsa Ayarlar'da \"Mikrofon özelliklerini kullan\"ı işaretleyin.");
            Head(r, "Diğer bilgisayarın sesini buradan duymak");
            Steps(r,
                "Sesi duyacağınız bilgisayarda: Al sekmesi → \"Dinlemeyi Başlat\".",
                "Sesin çaldığı bilgisayarda: Gönder sekmesi → \"Ağda Bul\" → diğer bilgisayarı seçin → \"Göndermeyi Başlat\".",
                "Ses düzeyini Al sekmesinden ya da Ctrl+Alt+Yukarı / Aşağı ile ayarlayın.");
            Head(r, "Mikrofonu diğer bilgisayarda kullanmak");
            Steps(r,
                "Mikrofonun kullanılacağı bilgisayara VB-CABLE kurun (vb-audio.com/Cable) ve yeniden başlatın.",
                "O bilgisayarda: Mik Aktar sekmesi → \"AL\" → diğer bilgisayarı seçin → çıkış \"CABLE Input\" → etkinleştirin.",
                "Mikrofonun takılı olduğu bilgisayarda: Mik Aktar sekmesi → \"GÖNDER\" → diğer bilgisayarı seçin → etkinleştirin.",
                "Discord ya da OBS'de mikrofon olarak \"CABLE Output\"u seçin.");
            Head(r, "Tek klavye ve fareyle iki bilgisayar");
            Steps(r,
                "İki bilgisayarda da Klavye/Fare sekmesinde paylaşımı etkinleştirin.",
                "Klavyenin takılı olduğu bilgisayarda: Ayarlar'da \"Uzaktan kontrol\" işaretli olsun, Al sekmesinde \"Bul\" ile diğer bilgisayarı seçin.",
                "Diğer bilgisayarda: Gönder sekmesinde klavyenin takılı olduğu bilgisayar seçili olsun.",
                "Scroll Lock'a basın: klavye ve fare diğer bilgisayara geçer. Tekrar basın: geri gelir.");
            Para(r, "Takılırsa Ctrl+Alt+Shift+Esc klavye ve fareyi her zaman geri getirir.");
            Head(r, "Dosya göndermek");
            Para(r, "Klavye/fare paylaşımı kurulduktan sonra:");
            Steps(r,
                "Dosyayı seçip Ctrl+C ile kopyalayın.",
                "Scroll Lock ile diğer bilgisayara geçin.",
                "\"DOSYALAR HAZIR\" yazısını görünce istediğiniz klasörde Ctrl+V yapın.");
            Head(r, "Ayarları yedeklemek");
            Steps(r,
                "Yardım sekmesinde \"Ayarları Yedekle\"ye basın ve dosyayı güvenli bir yere koyun.",
                "Windows'u yeniden kurunca aynı sekmede \"Yedeği Geri Yükle\" ile o dosyayı seçin.");
            Head(r, "Çalışmıyorsa");
            Items(r,
                "Yardım sekmesine bakın: güvenlik duvarı satırı yeşil değilse \"Tek Tuşla Kur\"a basın (iki bilgisayarda da).",
                "Ağ sekmesinde \"Ağı Tara\"ya basın: diğer bilgisayar yeşil grupta görünmüyorsa orada program kapalıdır ya da izni eksiktir.",
                "Ayrıntılı anlatım için Yardım sekmesinde \"Kullanım Kılavuzu\"na basın.");
            Head(r, "Varsayılan kısayollar");
            Pair(r, "Ctrl+Alt+M", "mikrofonu sustur / aç");
            Pair(r, "Ctrl+Alt+K", "uzak sesi kapat / aç");
            Pair(r, "Ctrl+Alt+Yukarı / Aşağı", "uzak sesi artır / azalt");
            Pair(r, "Scroll Lock", "klavye/fareyi diğer bilgisayara geçir / geri al");
            Pair(r, "Pause", "kenardan geçişi aç / kapat");
            Pair(r, "Ctrl+Alt+Shift+Esc", "klavye/fareyi geri almak için acil dönüş (değiştirilemez)");
            Para(r, "Kısayolları değiştirdiyseniz geçerli olanlar ilgili sekmelerde yazar.");
        }

        void NasilPage(RichTextBox r)
        {
            Head(r, "Kullanılan teknolojiler");
            Pair(r, "C# ve .NET Framework 4", "programlama dili ve altyapı; Windows'ta hazır gelir, ek kurulum gerekmez");
            Pair(r, "Windows Forms", "pencere, sekmeler, tepsi simgesi");
            Pair(r, "Windows Core Audio (WASAPI)", "mikrofonu susturma ve bilgisayarda çalan sesi yakalama");
            Pair(r, "Windows Multimedia (WinMM)", "gelen sesi çalma");
            Pair(r, "System.Speech", "Türkçe sesli anons");
            Pair(r, "UDP ve TCP", "ses ve uzaktan kontrol UDP ile, klavye/fare ve dosyalar TCP ile gider");
            Head(r, "Kullanılan yöntemler");
            Pair(r, "Ses tamponu", "gelen ses çok kısa süre bekletilir; böylece ağdaki küçük gecikmeler duyulmaz");
            Pair(r, "Yeniden örnekleme", "iki bilgisayarın saatleri arasındaki ufak fark, tık sesi olmadan kapatılır");
            Pair(r, "Paket kaybı koruması", "her ses paketi bir öncekinin kopyasını da taşır; kaybolan paket kurtarılabilir");
            Pair(r, "Klavye/fare yakalama", "geçişten sonra basılan tuşlar bu bilgisayarda işlenmez, diğerine gönderilir");
            Head(r, "Bilinmesi gerekenler");
            Items(r,
                "Ses, tuşlar ve dosyalar ev ağında şifrelenmeden gider; programı yalnızca güvendiğiniz ağda kullanın.",
                "Klavye/fare bağlantısı yalnızca Gönder sekmesinde seçili bilgisayardan kabul edilir.");
        }

        void EmekPage(RichTextBox r)
        {
            Head(r, "Emeği geçenler");
            Pair(r, "Fikir, istekler, tasarım kararları ve testler", Gelistiren);
            Pair(r, "Programlama", Kodlayan);
            Head(r, "Nasıl geliştirildi?");
            Para(r, "Program, " + Gelistiren + " ile Claude arasındaki sohbetlerde adım adım geliştirildi. " + Gelistiren +
                    " neye ihtiyacı olduğunu anlattı ve programı kendi bilgisayarlarında denedi; Claude kodu yazdı ve düzeltti.");
            Para(r, "Önce iki ayrı program vardı: mikrofonu susturan MicMuter ve bilgisayarlar arası ses aktaran Ses Köprüsü. " +
                    "İkisi Ses Merkezi adıyla tek programda birleşti.");
        }

        // Sürüm geçmişi: en yeni en üstte
        void GecmisPage(RichTextBox r)
        {
            Head(r, "Sürüm 3.4 — 24.12.2026");
            Items(r, "Yeni: Mik Aktar sekmesi. Bir bilgisayarın mikrofonu diğer bilgisayarda mikrofon olarak kullanılabilir (VB-CABLE gerekir). İstenince kapatılır.");
            Head(r, "Sürüm 3.3 — 24.12.2026");
            Items(r, "Yeni: Gönder sekmesinde \"Program açılınca göndermeye otomatik başla\" seçeneği.");
            Head(r, "Sürüm 3.2 — 20.12.2026");
            Items(r,
                "Yeni: Ayarları tek dosyaya yedekleme ve geri yükleme (Yardım sekmesinde).",
                "Ayarlar daha güvenli kaydedilir; kayıt sırasında elektrik kesilirse bir önceki ayarlar kullanılır.",
                "Mikrofon özellikleri kapalıyken tepsi simgesinin bozuk görünmesi düzeltildi.",
                "Hakkında penceresine \"Ne işe yarar?\" ve \"Nasıl kullanılır?\" sekmeleri eklendi.");
            Head(r, "Sürüm 3.1 — 20.12.2026");
            Items(r, "Yeni: Hakkında penceresi (Yardım sekmesinde).");
            Head(r, "Sürüm 3.0 — Aralık 2026");
            Items(r,
                "MicMuter ve Ses Köprüsü tek programda birleşti; eski ayarlar korunur.",
                "Klavye/fare paylaşımı, kenardan geçiş, pano ve dosya aktarımı.",
                "Ağ ve Yardım sekmeleri.",
                "Klavye/fare geçişinde bağlantı kurulamadığında programın kapanması düzeltildi.");
            Head(r, "Öncesi");
            Items(r, "MicMuter ve Ses Köprüsü ayrı programlardı.");
        }

        // ------------------------------------------------------------ Yardımcılar
        // SesKoprusu.ico içindeki resimler PNG biçiminde; .NET'in Icon sınıfı bunları çizerken bozuyor.
        // Bu yüzden istenen boyuttaki PNG doğrudan okunur. Okunamazsa null (pencere simgesiz açılır).
        public static Bitmap LoadIconImage(int size)
        {
            try
            {
                byte[] b;
                using (Stream st = typeof(AboutForm).Assembly.GetManifestResourceStream("SesKoprusu.ico"))
                using (var ms = new MemoryStream())
                {
                    st.CopyTo(ms);
                    b = ms.ToArray();
                }
                int count = BitConverter.ToUInt16(b, 4);
                for (int i = 0; i < count; i++)
                {
                    int entry = 6 + 16 * i;
                    if (b[entry] != size) continue;
                    using (var png = new MemoryStream(b, BitConverter.ToInt32(b, entry + 12), BitConverter.ToInt32(b, entry + 8)))
                    using (var img = Image.FromStream(png))
                        return new Bitmap(img);
                }
            }
            catch { }
            return null;
        }

        void AddLabel(string text, Font f, Color c, int x, int y, int w, int h)
        {
            var l = new Label { Text = text, Font = f, ForeColor = c };
            l.SetBounds(x, y, w, h);
            Controls.Add(l);
        }

        static RichTextBox AddPage(TabControl tabs, string name)
        {
            var p = new TabPage(name) { Padding = new Padding(8), BackColor = SystemColors.Window };
            var r = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BackColor = SystemColors.Window,
                BorderStyle = BorderStyle.None,
                DetectUrls = false,
                LanguageOption = RichTextBoxLanguageOptions.UIFonts
            };
            p.Controls.Add(r);
            tabs.TabPages.Add(p);
            return r;
        }

        static void Add(RichTextBox r, string text, Font f)
        {
            r.Select(r.TextLength, 0);
            r.SelectionFont = f;
            r.SelectedText = text;
        }

        void Head(RichTextBox r, string text)
        {
            Add(r, (r.TextLength > 0 ? "\n" : "") + text + "\n", heading);
        }

        void Para(RichTextBox r, string text) { Add(r, text + "\n", normal); }

        void Items(RichTextBox r, params string[] items)
        {
            foreach (string s in items) Add(r, "•  " + s + "\n", normal);
        }

        void Steps(RichTextBox r, params string[] items)
        {
            for (int i = 0; i < items.Length; i++) Add(r, (i + 1) + ".  " + items[i] + "\n", normal);
        }

        void Pair(RichTextBox r, string key, string value)
        {
            Add(r, key + ": ", bold);
            Add(r, value + "\n", normal);
        }
    }
}
