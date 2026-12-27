// Ses Merkezi - Mikrofon bölümü (eski MicMuter): kısayol tuşuyla mikrofon susturma
// (oyun odaktayken de çalışır). Derleme: Derle.bat (SesMerkezi.cs + Mikrofon.cs + Kopru.cs)
// C# 5 uyumludur (csc.exe v4.0.30319).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MicMuter
{
    // =====================================================================
    //  Windows Core Audio (COM) tanımları
    // =====================================================================
    enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    // Cihaz tak/çıkar, varsayılan cihaz değişimi gibi olayları anında (bekleme olmadan) almak için.
    // Bu olmadan da program her saniye kontrol ettiğinden çalışır; bu sadece tepkiyi hızlandırır.
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int newState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDefaultDeviceChanged(EDataFlow flow, ERole role, [MarshalAs(UnmanagedType.LPWStr)] string defaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, PROPERTYKEY key);
    }

    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                                   [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROPERTYKEY { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Sequential)]
    struct PROPVARIANT
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public IntPtr p;
        public IntPtr p2;
    }

    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    // Uygulama bazlı (örn. Discord'un kendi ses akışı) susturma için: bazı sürücüler/uygulamalar
    // cihaz seviyesindeki "mute"u tam uygulamıyor; bu yüzden ayrıca her uygulamanın kendi
    // ses oturumunu (audio session) da susturuyoruz - Windows'un "Uygulama ses ayarları"nın
    // arkasındaki aynı mekanizma.
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(ref Guid audioSessionGuid, int streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(ref Guid audioSessionGuid, int streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
    }

    [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid ctx);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid ctx);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid ctx);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    // Ayarlar penceresindeki canlı seviye göstergesi için; sadece ilk metodu (en önemlisi) kullanıyoruz.
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }

    static class NativeMethods
    {
        [DllImport("ole32.dll")] public static extern int PropVariantClear(ref PROPVARIANT pvar);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint mapType);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetKeyNameText(int lParam, StringBuilder buffer, int size);
        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    }

    // =====================================================================
    //  Mikrofon işlemleri
    // =====================================================================
    class Mic
    {
        public string Id;
        public string Name;
        public bool IsDefault;
        public IAudioEndpointVolume Vol;
        public IMMDevice Dev;
        public IAudioMeterInformation Meter;

        public bool Muted
        {
            get { bool m; return Vol.GetMute(out m) == 0 && m; }
        }

        public void SetMute(bool mute)
        {
            Guid ctx = Guid.Empty;
            Vol.SetMute(mute, ref ctx);
        }

        // Bazı sürücüler/uygulamalar "mute" bayrağını tam dikkate almıyor; bu yüzden
        // ek olarak seviyeyi gerçekten 0'a çekiyoruz (ham ses verisini 0 ile çarpar,
        // bir bayrağı görmezden gelmekten çok daha zordur). Açarken önceki seviyeye döneriz.
        public void ApplyMute(bool mute)
        {
            Guid ctx = Guid.Empty;
            if (mute)
            {
                float level;
                if (Vol.GetMasterVolumeLevelScalar(out level) == 0 && level > 0.01f)
                    Audio.RememberVolume(Id, level);
                Vol.SetMasterVolumeLevelScalar(0f, ref ctx);
                Vol.SetMute(true, ref ctx);
            }
            else
            {
                float restore = Audio.RecallVolume(Id);
                Vol.SetMasterVolumeLevelScalar(restore > 0.01f ? restore : 1f, ref ctx);
                Vol.SetMute(false, ref ctx);
            }
        }
    }

    // =====================================================================
    //  Türkçe sesli anons (System.Speech) - reflection ile, derleme zamanında
    //  bu DLL'e referans gerektirmez; her Windows'ta GAC'de hazır bulunur.
    // =====================================================================
    static class Speech
    {
        static object synth;
        static volatile int volume = 100; // anons ses düzeyi (0-100)
        static MethodInfo miSpeakAsync, miSpeakSync, miCancelAll, miDispose;
        static bool triedInit;

        public static bool Available { get { if (!triedInit) Init(); return synth != null; } }

        public static void Init()
        {
            if (triedInit) return;
            triedInit = true;
            try
            {
                Assembly asm = null;
                try { asm = Assembly.Load("System.Speech, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35"); }
                catch { }
                if (asm == null) { try { asm = Assembly.Load("System.Speech"); } catch { } }
                if (asm == null)
                {
#pragma warning disable 618
                    try { asm = Assembly.LoadWithPartialName("System.Speech"); } catch { }
#pragma warning restore 618
                }
                if (asm == null) return;

                Type tSynth = asm.GetType("System.Speech.Synthesis.SpeechSynthesizer");
                if (tSynth == null) return;
                object s = Activator.CreateInstance(tSynth);
                if (s == null) return;

                MethodInfo miSetOut = tSynth.GetMethod("SetOutputToDefaultAudioDevice", Type.EmptyTypes);
                if (miSetOut != null) { try { miSetOut.Invoke(s, null); } catch { } }

                SelectTurkishVoice(tSynth, s);

                miCancelAll = tSynth.GetMethod("SpeakAsyncCancelAll", Type.EmptyTypes);
                miSpeakAsync = tSynth.GetMethod("SpeakAsync", new[] { typeof(string) });
                miSpeakSync = tSynth.GetMethod("Speak", new[] { typeof(string) });
                miDispose = tSynth.GetMethod("Dispose", Type.EmptyTypes);
                synth = s;
                ApplyVolume();
            }
            catch { synth = null; }
        }

        static void SelectTurkishVoice(Type tSynth, object s)
        {
            try
            {
                MethodInfo miGetVoices = tSynth.GetMethod("GetInstalledVoices", Type.EmptyTypes);
                if (miGetVoices == null) return;
                var voices = miGetVoices.Invoke(s, null) as System.Collections.IEnumerable;
                if (voices == null) return;

                MethodInfo miSelect = tSynth.GetMethod("SelectVoice", new[] { typeof(string) });
                if (miSelect == null) return;

                foreach (var v in voices)
                {
                    try
                    {
                        bool enabled = (bool)v.GetType().GetProperty("Enabled").GetValue(v, null);
                        object info = v.GetType().GetProperty("VoiceInfo").GetValue(v, null);
                        object culture = info.GetType().GetProperty("Culture").GetValue(info, null);
                        string lang = (string)culture.GetType().GetProperty("TwoLetterISOLanguageName").GetValue(culture, null);
                        if (enabled && string.Equals(lang, "tr", StringComparison.OrdinalIgnoreCase))
                        {
                            string name = (string)info.GetType().GetProperty("Name").GetValue(info, null);
                            miSelect.Invoke(s, new object[] { name });
                            return;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Anons ses düzeyini ayarlar (0-100).
        public static void SetVolume(int v)
        {
            volume = Math.Max(0, Math.Min(100, v));
            ApplyVolume();
        }

        static void ApplyVolume()
        {
            object sy = synth;
            if (sy == null) return;
            try
            {
                PropertyInfo pi = sy.GetType().GetProperty("Volume");
                if (pi != null) pi.SetValue(sy, volume, null);
            }
            catch { }
        }

        public static void Speak(string text)
        {
            if (!Available) return;
            try
            {
                if (miCancelAll != null) miCancelAll.Invoke(synth, null);
                if (miSpeakAsync != null) miSpeakAsync.Invoke(synth, new object[] { text });
            }
            catch { }
        }

        // Konuşma bitene kadar bekler (arka plan iş parçacığından çağrılır).
        public static void SpeakSync(string text)
        {
            if (!Available) return;
            try
            {
                if (miCancelAll != null) miCancelAll.Invoke(synth, null);
                if (miSpeakSync != null) miSpeakSync.Invoke(synth, new object[] { text });
            }
            catch { }
        }

        public static void Shutdown()
        {
            if (synth == null) return;
            try { if (miDispose != null) miDispose.Invoke(synth, null); } catch { }
            synth = null;
        }
    }

    // =====================================================================
    //  Bildirim sesleri: kısa ton (program kendisi üretir) ya da seçilen .wav
    //  dosyası; ikisi de ayarlanan ses düzeyinde çalınır.
    // =====================================================================
    static class Sounds
    {
        // file: .wav dosyası (boş/yoksa kısa ton çalar); muted: kapanma (true) / açılma (false) tonu
        // volume: 0-100; wait: çalma bitene kadar bekle (arka plan iş parçacığından çağrılırken)
        public static void Play(string file, bool muted, int volume, bool wait)
        {
            if (wait) PlayCore(file, muted, volume);
            else ThreadPool.QueueUserWorkItem(delegate { PlayCore(file, muted, volume); });
        }

        static void PlayCore(string file, bool muted, int volume)
        {
            try
            {
                if (volume <= 0) return;
                byte[] wav;
                if (!string.IsNullOrEmpty(file) && File.Exists(file)) wav = ScalePcm16(File.ReadAllBytes(file), volume);
                else wav = MakeTones(muted, volume);
                using (var ms = new MemoryStream(wav))
                using (var sp = new System.Media.SoundPlayer(ms)) sp.PlaySync();
            }
            catch { }
        }

        // Kulağa doğal gelsin diye kaydırıcı değeri karesel ölçeklenir (%50 ≈ yarı yüksek duyulur).
        static double Gain(int volume)
        {
            double v = Math.Max(0, Math.Min(100, volume)) / 100.0;
            return v * v;
        }

        // Eskiden Console.Beep ile çalan iki notalı "tıt" sesinin aynısı, ses düzeyi ayarlanabilir.
        static byte[] MakeTones(bool muted, int volume)
        {
            const int rate = 44100;
            int[] freqs = muted ? new[] { 800, 480 } : new[] { 480, 900 };
            int[] lens = { 70, 110 }; // ms
            double amp = 0.55 * 32767 * Gain(volume);
            int total = 0;
            foreach (int l in lens) total += rate * l / 1000;
            byte[] data = new byte[total * 2];
            int o = 0;
            for (int n = 0; n < 2; n++)
            {
                int count = rate * lens[n] / 1000;
                int fade = rate * 5 / 1000; // 5 ms yumuşak giriş/çıkış (tık sesi olmasın)
                for (int i = 0; i < count; i++)
                {
                    double env = 1.0;
                    if (i < fade) env = (double)i / fade;
                    else if (i > count - fade) env = (double)(count - i) / fade;
                    short v = (short)(Math.Sin(2 * Math.PI * freqs[n] * i / rate) * amp * env);
                    data[o++] = (byte)v; data[o++] = (byte)(v >> 8);
                }
            }
            return WavBytes(data, rate);
        }

        static byte[] WavBytes(byte[] pcm, int rate)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(Encoding.ASCII.GetBytes("RIFF"));
            w.Write(36 + pcm.Length);
            w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("fmt "));
            w.Write(16);
            w.Write((short)1);          // PCM
            w.Write((short)1);          // mono
            w.Write(rate);
            w.Write(rate * 2);
            w.Write((short)2);
            w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data"));
            w.Write(pcm.Length);
            w.Write(pcm);
            w.Flush();
            return ms.ToArray();
        }

        // 16-bit PCM .wav dosyasının seslerini düzeye göre kısar. Başka biçimdeyse olduğu gibi çalınır.
        static byte[] ScalePcm16(byte[] raw, int volume)
        {
            if (volume >= 100 || raw.Length < 12) return raw;
            if (Encoding.ASCII.GetString(raw, 0, 4) != "RIFF" || Encoding.ASCII.GetString(raw, 8, 4) != "WAVE") return raw;
            double gain = Gain(volume);
            int fmt = 0, bits = 0;
            int pos = 12;
            while (pos + 8 <= raw.Length)
            {
                string id = Encoding.ASCII.GetString(raw, pos, 4);
                int size = BitConverter.ToInt32(raw, pos + 4);
                int body = pos + 8;
                if (size < 0) break;
                if (id == "fmt " && size >= 16 && body + 16 <= raw.Length)
                {
                    fmt = BitConverter.ToUInt16(raw, body);
                    bits = BitConverter.ToUInt16(raw, body + 14);
                }
                else if (id == "data")
                {
                    if (bits != 16 || (fmt != 1 && fmt != 0xFFFE)) return raw;
                    byte[] o = (byte[])raw.Clone();
                    int end = (int)Math.Min((long)raw.Length, (long)body + size);
                    for (int i = body; i + 1 < end; i += 2)
                    {
                        int v = (short)(o[i] | (o[i + 1] << 8));
                        v = (int)(v * gain);
                        o[i] = (byte)v; o[i + 1] = (byte)(v >> 8);
                    }
                    return o;
                }
                pos = body + size + (size & 1);
            }
            return raw;
        }
    }

    static class Audio
    {
        const int DEVICE_STATE_ACTIVE = 1;
        const int CLSCTX_ALL = 23;

        static readonly Dictionary<string, float> savedVolume = new Dictionary<string, float>();
        public static void RememberVolume(string id, float level) { savedVolume[id] = level; }
        public static float RecallVolume(string id) { float v; return savedVolume.TryGetValue(id, out v) ? v : 0f; }

        // all = false -> sadece varsayılan (aktif) mikrofon(lar)
        // all = true  -> sistemdeki tüm etkin mikrofonlar
        public static List<Mic> GetMics(bool all)
        {
            var list = new List<Mic>();
            IMMDeviceEnumerator en;
            try { en = (IMMDeviceEnumerator)(new MMDeviceEnumeratorCom()); }
            catch { return list; }

            // Varsayılan cihazların kimlikleri (normal + iletişim varsayılanı)
            var defaultIds = new List<string>();
            foreach (ERole role in new[] { ERole.eConsole, ERole.eCommunications })
            {
                IMMDevice d;
                if (en.GetDefaultAudioEndpoint(EDataFlow.eCapture, role, out d) == 0 && d != null)
                {
                    string id;
                    if (d.GetId(out id) == 0 && !defaultIds.Contains(id)) defaultIds.Add(id);
                    if (!all) Add(list, d, true);
                }
            }

            if (all)
            {
                IMMDeviceCollection col;
                if (en.EnumAudioEndpoints(EDataFlow.eCapture, DEVICE_STATE_ACTIVE, out col) == 0 && col != null)
                {
                    int n;
                    col.GetCount(out n);
                    for (int i = 0; i < n; i++)
                    {
                        IMMDevice d;
                        if (col.Item(i, out d) == 0 && d != null) Add(list, d, false);
                    }
                }
                foreach (var m in list) m.IsDefault = defaultIds.Contains(m.Id);
            }
            return list;
        }

        static void Add(List<Mic> list, IMMDevice d, bool isDefault)
        {
            try
            {
                string id;
                if (d.GetId(out id) != 0) return;
                foreach (var m in list) if (m.Id == id) return;

                Guid iid = typeof(IAudioEndpointVolume).GUID;
                object o;
                if (d.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o) != 0 || o == null) return;

                IAudioMeterInformation meter = null;
                try
                {
                    Guid meterIid = typeof(IAudioMeterInformation).GUID;
                    object mo;
                    if (d.Activate(ref meterIid, CLSCTX_ALL, IntPtr.Zero, out mo) == 0 && mo != null)
                        meter = (IAudioMeterInformation)mo;
                }
                catch { }

                list.Add(new Mic { Id = id, Name = GetName(d), IsDefault = isDefault, Vol = (IAudioEndpointVolume)o, Dev = d, Meter = meter });
            }
            catch { }
        }

        // Sağırlaştırma (deafen) özelliği için: varsayılan çıkış (hoparlör/kulaklık)
        // cihazını mikrofonla aynı Mic sınıfını kullanarak döndürür (yalnızca
        // mute/seviye kontrolü amacıyla; seviye ölçer gerekmiyor).
        public static Mic GetDefaultRenderDevice()
        {
            IMMDeviceEnumerator en;
            try { en = (IMMDeviceEnumerator)(new MMDeviceEnumeratorCom()); }
            catch { return null; }
            try
            {
                IMMDevice d;
                if (en.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out d) != 0 || d == null) return null;
                string id;
                if (d.GetId(out id) != 0) return null;
                Guid iid = typeof(IAudioEndpointVolume).GUID;
                object o;
                if (d.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o) != 0 || o == null) return null;
                return new Mic { Id = id, Name = GetName(d), IsDefault = true, Vol = (IAudioEndpointVolume)o, Dev = d, Meter = null };
            }
            catch { return null; }
        }

        // Discord gibi uygulamaların kendi ses oturumunu (audio session) doğrudan susturur.
        // Cihaz seviyesindeki "mute" bazı uygulamalarda/sürücülerde tam etkili olmayabiliyor;
        // bu, Windows'un "Uygulama ses ayarları" sayfasındaki per-uygulama mikrofon kontrolüyle
        // aynı mekanizmayı kullanarak ek bir güvence sağlar.
        public static void MuteCaptureSessions(IMMDevice device, bool mute)
        {
            if (device == null) return;
            IAudioSessionManager2 mgr = null;
            IAudioSessionEnumerator en = null;
            try
            {
                Guid iid = typeof(IAudioSessionManager2).GUID;
                object o;
                if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o) != 0 || o == null) return;
                mgr = (IAudioSessionManager2)o;

                if (mgr.GetSessionEnumerator(out en) != 0 || en == null) return;
                int count;
                if (en.GetCount(out count) != 0) return;

                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl2 ctl = null;
                    try
                    {
                        if (en.GetSession(i, out ctl) != 0 || ctl == null) continue;
                        var vol = ctl as ISimpleAudioVolume;
                        if (vol != null)
                        {
                            Guid ctx = Guid.Empty;
                            // Sadece "mute" bayrağı değil, oturumun sesini de 0'a çekiyoruz;
                            // bayrağı yok sayan uygulamalarda bile bu daha güvenilir çalışır.
                            vol.SetMasterVolume(mute ? 0f : 1f, ref ctx);
                            vol.SetMute(mute, ref ctx);
                        }
                    }
                    catch { }
                    finally { try { if (ctl != null) Marshal.ReleaseComObject(ctl); } catch { } }
                }
            }
            catch { }
            finally
            {
                try { if (en != null) Marshal.ReleaseComObject(en); } catch { }
                try { if (mgr != null) Marshal.ReleaseComObject(mgr); } catch { }
            }
        }

        static string GetName(IMMDevice d)
        {
            try
            {
                IPropertyStore ps;
                if (d.OpenPropertyStore(0, out ps) != 0 || ps == null) return "Mikrofon";
                var key = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
                PROPVARIANT pv;
                if (ps.GetValue(ref key, out pv) != 0) return "Mikrofon";
                string s = (pv.vt == 31 && pv.p != IntPtr.Zero) ? Marshal.PtrToStringUni(pv.p) : "Mikrofon";
                NativeMethods.PropVariantClear(ref pv);
                return s;
            }
            catch { return "Mikrofon"; }
        }

        public static void Release(List<Mic> list)
        {
            foreach (var m in list) Release(m);
        }

        public static void Release(Mic m)
        {
            if (m == null) return;
            try { if (m.Vol != null) Marshal.ReleaseComObject(m.Vol); } catch { }
            try { if (m.Meter != null) Marshal.ReleaseComObject(m.Meter); } catch { }
            try { if (m.Dev != null) Marshal.ReleaseComObject(m.Dev); } catch { }
        }
    }

    // =====================================================================
    //  Ayarlar (%APPDATA%\MicMuter\settings.ini)
    // =====================================================================
    class Settings
    {
        public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8;
        public const uint DefaultMods = MOD_CONTROL | MOD_ALT;
        public const Keys DefaultKey = Keys.M;

        public uint Mods = DefaultMods;
        public int Key = (int)DefaultKey;
        public bool AllMics = false;
        public bool Sound = true;
        public string SoundOnFile = "";
        public string SoundOffFile = "";
        // Sağırlaştırma / sağırlaştırmadan çıkış için ayrı ses dosyaları (boşsa mikrofon sesleri kullanılır)
        public string DeafenSoundFile = "";
        public string UndeafenSoundFile = "";
        public int SoundVolume = 70;   // ses efekti (ton / .wav) düzeyi, 0-100
        public int VoiceVolume = 100;  // sesli anons düzeyi, 0-100
        public bool Voice = true;
        public bool Osd = true;

        public bool OverlayEnabled = true;
        public int OverlaySize = 72;
        public int OverlayX = int.MinValue;   // int.MinValue = henüz konum belirlenmedi
        public int OverlayY = int.MinValue;

        // Bas-Konuş (push-to-talk): tek bir tuşa basılı tutunca mikrofon açılır,
        // bırakınca tekrar kapanır. Ana aç/kapa kısayolundan bağımsız çalışır.
        public bool PttEnabled = false;
        public int PttKey = (int)Keys.None;
        public bool PttIconEnabled = true;
        // Konuşma simgesinin konumu: 0 = Sol üst (sabit), 1 = Sağ üst (sabit), 2 = Serbest (sürükleyerek ayarlanan yer).
        public int PttIconCorner = 0;
        public int PttIconX = int.MinValue;
        public int PttIconY = int.MinValue;

        // Mikrofon uzun süre kapalı kalırsa hatırlatma.
        public bool MuteReminder = false;
        public int MuteReminderMinutes = 10;

        // İsteğe bağlı ayrı "sustur" / "aç" kısayolları (toggle kısayoluna ek olarak).
        public bool SecondaryEnabled = false;
        public uint MuteMods = MOD_CONTROL | MOD_ALT | MOD_SHIFT;
        public int MuteKey = (int)Keys.M;
        public uint UnmuteMods = MOD_CONTROL | MOD_ALT | MOD_SHIFT;
        public int UnmuteKey = (int)Keys.N;

        // Sağırlaştırma (deafen): tek bir kısayolla hem mikrofonu hem de
        // hoparlör/kulaklık çıkışını birlikte susturur/açar.
        public bool DeafenEnabled = false;
        public uint DeafenMods = MOD_CONTROL | MOD_ALT | MOD_SHIFT;
        public int DeafenKey = (int)Keys.D;

        static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicMuter"); }
        }
        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (File.Exists(FilePath))
                {
                    foreach (var line in File.ReadAllLines(FilePath))
                    {
                        int i = line.IndexOf('=');
                        if (i < 0) continue;
                        string k = line.Substring(0, i).Trim();
                        string v = line.Substring(i + 1).Trim();
                        switch (k)
                        {
                            case "Mods": uint.TryParse(v, out s.Mods); break;
                            case "Key": int.TryParse(v, out s.Key); break;
                            case "AllMics": s.AllMics = v == "1"; break;
                            case "Sound": s.Sound = v == "1"; break;
                            case "SoundOnFile": s.SoundOnFile = v; break;
                            case "SoundOffFile": s.SoundOffFile = v; break;
                            case "DeafenSoundFile": s.DeafenSoundFile = v; break;
                            case "UndeafenSoundFile": s.UndeafenSoundFile = v; break;
                            case "SoundVolume": int.TryParse(v, out s.SoundVolume); break;
                            case "VoiceVolume": int.TryParse(v, out s.VoiceVolume); break;
                            case "Voice": s.Voice = v == "1"; break;
                            case "Osd": s.Osd = v == "1"; break;
                            case "OverlayEnabled": s.OverlayEnabled = v == "1"; break;
                            case "OverlaySize": int.TryParse(v, out s.OverlaySize); break;
                            case "OverlayX": int.TryParse(v, out s.OverlayX); break;
                            case "OverlayY": int.TryParse(v, out s.OverlayY); break;
                            case "PttEnabled": s.PttEnabled = v == "1"; break;
                            case "PttKey": int.TryParse(v, out s.PttKey); break;
                            case "PttIconEnabled": s.PttIconEnabled = v == "1"; break;
                            case "PttIconCorner": int.TryParse(v, out s.PttIconCorner); break;
                            case "PttIconX": int.TryParse(v, out s.PttIconX); break;
                            case "PttIconY": int.TryParse(v, out s.PttIconY); break;
                            case "MuteReminder": s.MuteReminder = v == "1"; break;
                            case "MuteReminderMinutes": int.TryParse(v, out s.MuteReminderMinutes); break;
                            case "SecondaryEnabled": s.SecondaryEnabled = v == "1"; break;
                            case "MuteMods": uint.TryParse(v, out s.MuteMods); break;
                            case "MuteKey": int.TryParse(v, out s.MuteKey); break;
                            case "UnmuteMods": uint.TryParse(v, out s.UnmuteMods); break;
                            case "UnmuteKey": int.TryParse(v, out s.UnmuteKey); break;
                            case "DeafenEnabled": s.DeafenEnabled = v == "1"; break;
                            case "DeafenMods": uint.TryParse(v, out s.DeafenMods); break;
                            case "DeafenKey": int.TryParse(v, out s.DeafenKey); break;
                        }
                    }
                }
            }
            catch { }
            if (s.Key == 0) { s.Mods = DefaultMods; s.Key = (int)DefaultKey; }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllLines(FilePath, new[]
                {
                    "Mods=" + Mods,
                    "Key=" + Key,
                    "AllMics=" + (AllMics ? "1" : "0"),
                    "Sound=" + (Sound ? "1" : "0"),
                    "SoundOnFile=" + SoundOnFile,
                    "SoundOffFile=" + SoundOffFile,
                    "DeafenSoundFile=" + DeafenSoundFile,
                    "UndeafenSoundFile=" + UndeafenSoundFile,
                    "SoundVolume=" + SoundVolume,
                    "VoiceVolume=" + VoiceVolume,
                    "Voice=" + (Voice ? "1" : "0"),
                    "Osd=" + (Osd ? "1" : "0"),
                    "OverlayEnabled=" + (OverlayEnabled ? "1" : "0"),
                    "OverlaySize=" + OverlaySize,
                    "OverlayX=" + OverlayX,
                    "OverlayY=" + OverlayY,
                    "PttEnabled=" + (PttEnabled ? "1" : "0"),
                    "PttKey=" + PttKey,
                    "PttIconEnabled=" + (PttIconEnabled ? "1" : "0"),
                    "PttIconCorner=" + PttIconCorner,
                    "PttIconX=" + PttIconX,
                    "PttIconY=" + PttIconY,
                    "MuteReminder=" + (MuteReminder ? "1" : "0"),
                    "MuteReminderMinutes=" + MuteReminderMinutes,
                    "SecondaryEnabled=" + (SecondaryEnabled ? "1" : "0"),
                    "MuteMods=" + MuteMods,
                    "MuteKey=" + MuteKey,
                    "UnmuteMods=" + UnmuteMods,
                    "UnmuteKey=" + UnmuteKey,
                    "DeafenEnabled=" + (DeafenEnabled ? "1" : "0"),
                    "DeafenMods=" + DeafenMods,
                    "DeafenKey=" + DeafenKey
                });
            }
            catch { }
        }
    }

    // =====================================================================
    //  Kısayol tuşu yazısı
    // =====================================================================
    static class HotkeyText
    {
        public static string Format(uint mods, Keys key)
        {
            var parts = new List<string>();
            if ((mods & Settings.MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((mods & Settings.MOD_ALT) != 0) parts.Add("Alt");
            if ((mods & Settings.MOD_SHIFT) != 0) parts.Add("Shift");
            if ((mods & Settings.MOD_WIN) != 0) parts.Add("Win");
            if (key != Keys.None) parts.Add(KeyName(key));
            return string.Join(" + ", parts.ToArray());
        }

        public static string KeyName(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return ((int)(k - Keys.D0)).ToString();
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return "Num " + (int)(k - Keys.NumPad0);
            switch (k)
            {
                case Keys.Space: return "Boşluk";
                case Keys.Return: return "Enter";
                case Keys.Back: return "Backspace";
                case Keys.Scroll: return "Scroll Lock";
                case Keys.Pause: return "Pause";
                case Keys.Insert: return "Insert";
                case Keys.Delete: return "Delete";
                case Keys.PageUp: return "Page Up";
                case Keys.PageDown: return "Page Down";
                case Keys.Multiply: return "Num *";
                case Keys.Add: return "Num +";
                case Keys.Subtract: return "Num -";
                case Keys.Divide: return "Num /";
                case Keys.Decimal: return "Num ,";
                case Keys.Capital: return "Caps Lock";
                case Keys.ControlKey: return "Ctrl";
                case Keys.LControlKey: return "Sol Ctrl";
                case Keys.RControlKey: return "Sağ Ctrl";
                case Keys.ShiftKey: return "Shift";
                case Keys.LShiftKey: return "Sol Shift";
                case Keys.RShiftKey: return "Sağ Shift";
                case Keys.Menu: return "Alt";
                case Keys.LMenu: return "Sol Alt";
                case Keys.RMenu: return "Sağ Alt";
                case Keys.LWin: return "Sol Win";
                case Keys.RWin: return "Sağ Win";
                case Keys.Apps: return "Menü tuşu";
            }
            string s = k.ToString();
            if (s.StartsWith("Oem"))
            {
                // Klavye düzenine göre gerçek tuş adını al (TR klavyede Ö, Ç, Ş vb.)
                uint sc = NativeMethods.MapVirtualKey((uint)k, 0);
                var sb = new StringBuilder(64);
                if (sc != 0 && NativeMethods.GetKeyNameText((int)(sc << 16), sb, 64) > 0) return sb.ToString();
            }
            return s;
        }
    }

    // =====================================================================
    //  Global kısayol (RegisterHotKey) - oyun odaktayken de çalışır
    // =====================================================================
    // Birden fazla global kısayolu (toggle + isteğe bağlı ayrı "sustur"/"aç") aynı anda yönetir.
    class HotkeyWindow : NativeWindow
    {
        const int WM_HOTKEY = 0x0312;
        const uint MOD_NOREPEAT = 0x4000;
        readonly Dictionary<int, EventHandler> handlers = new Dictionary<int, EventHandler>();
        readonly HashSet<int> registeredIds = new HashSet<int>();

        public HotkeyWindow() { CreateHandle(new CreateParams()); }

        public bool Register(int id, uint mods, uint vk, EventHandler onPress)
        {
            Unregister(id);
            bool ok = NativeMethods.RegisterHotKey(Handle, id, mods | MOD_NOREPEAT, vk);
            if (ok) { registeredIds.Add(id); handlers[id] = onPress; }
            return ok;
        }

        public void Unregister(int id)
        {
            if (registeredIds.Contains(id)) { NativeMethods.UnregisterHotKey(Handle, id); registeredIds.Remove(id); }
            handlers.Remove(id);
        }

        public void UnregisterAll()
        {
            foreach (var id in new List<int>(registeredIds)) Unregister(id);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                EventHandler h;
                if (handlers.TryGetValue(m.WParam.ToInt32(), out h) && h != null) h(this, EventArgs.Empty);
            }
            base.WndProc(ref m);
        }
    }

    // =====================================================================
    //  Ekran bildirimi (odağı çalmaz, tıklamayı engellemez)
    // =====================================================================
    class OsdForm : Form
    {
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;

        Label lbl;
        System.Windows.Forms.Timer hideTimer;

        public OsdForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(28, 28, 28);
            Opacity = 0.92;
            Size = new Size(280, 52);

            lbl = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 13f, FontStyle.Bold)
            };
            Controls.Add(lbl);

            hideTimer = new System.Windows.Forms.Timer { Interval = 1300 };
            hideTimer.Tick += delegate { hideTimer.Stop(); Hide(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // NOACTIVATE | TOOLWINDOW | TOPMOST | TRANSPARENT
                cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008 | 0x00000020;
                return cp;
            }
        }

        public void ShowMessage(string text, Color color)
        {
            lbl.Text = text;
            lbl.ForeColor = color;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            // Uzun yazılar sığsın diye kutu genişler
            int need = TextRenderer.MeasureText(text, lbl.Font).Width + 40;
            Width = Math.Max(280, Math.Min(wa.Width - 40, need));
            Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + 40);
            if (!Visible) Show();
            NativeMethods.SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            hideTimer.Stop();
            hideTimer.Start();
        }
    }

    // =====================================================================
    //  Mikrofon kapalıyken tüm pencerelerin üstünde kalan simge.
    //  Normalde tıklamaları yok sayar (oyunu/diğer pencereleri etkilemez);
    //  "taşıma modu" sırasında fareyle sürüklenebilir.
    // =====================================================================
    class MuteOverlayForm : Form
    {
        static readonly Color KeyColor = Color.FromArgb(255, 1, 253, 3); // ekranda neredeyse hiç rastlanmayan bir yeşil

        public bool Interactive;
        bool dragging;
        Point dragOffset;
        readonly Color circleColor;
        readonly bool slash;
        readonly bool speaker;

        public MuteOverlayForm() : this(Color.FromArgb(225, 60, 60), true) { }

        public MuteOverlayForm(Color color, bool slash) : this(color, slash, false) { }

        // color: simgenin daire rengi (kırmızı=kapalı, yeşil=konuşuyor gibi).
        // slash: üzerinde çapraz çizgi olsun mu (kapalı mikrofon için true, açık/konuşma için false).
        // speaker: mikrofon yerine hoparlör çiz (sağırlaştırma simgesi).
        public MuteOverlayForm(Color color, bool slash, bool speaker)
        {
            circleColor = color;
            this.slash = slash;
            this.speaker = speaker;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = KeyColor;
            TransparencyKey = KeyColor;
            DoubleBuffered = true;
            Size = new Size(72, 72);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                if (!Interactive) cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT: tıklamayı yok say
                return cp;
            }
        }

        public void SetInteractive(bool on)
        {
            if (Interactive == on) return;
            Interactive = on;
            if (IsHandleCreated) RecreateHandle();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(KeyColor);
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w < 8 || h < 8) return;
            float s = Math.Min(w, h) / 32f;

            using (var bg = new SolidBrush(circleColor))
                g.FillEllipse(bg, 1, 1, w - 3, h - 3);

            using (var white = new SolidBrush(Color.White))
            using (var pen = new Pen(Color.White, Math.Max(1.5f, 2.2f * s)))
            {
                if (speaker)
                {
                    // Hoparlör: gövde + koni + ses dalgaları
                    PointF[] body = {
                        new PointF(6 * s, 12.5f * s), new PointF(11 * s, 12.5f * s), new PointF(17 * s, 7 * s),
                        new PointF(17 * s, 25 * s), new PointF(11 * s, 19.5f * s), new PointF(6 * s, 19.5f * s) };
                    g.FillPolygon(white, body);
                    g.DrawArc(pen, 15 * s, 11 * s, 7 * s, 10 * s, -60, 120);
                    g.DrawArc(pen, 15 * s, 7.5f * s, 11 * s, 17 * s, -60, 120);
                }
                else
                {
                    using (var path = RoundRectF(12 * s, 5 * s, 8 * s, 14 * s, 4 * s)) g.FillPath(white, path);
                    g.DrawArc(pen, 8 * s, 8 * s, 16 * s, 15 * s, 0, 180);
                    g.DrawLine(pen, 16 * s, 23 * s, 16 * s, 27 * s);
                    g.DrawLine(pen, 11 * s, 27 * s, 21 * s, 27 * s);
                }
            }
            if (slash)
            {
                using (var underPen = new Pen(circleColor, Math.Max(3f, 6f * s)))
                    g.DrawLine(underPen, 7 * s, 7 * s, 25 * s, 25 * s);
                using (var slashPen = new Pen(Color.White, Math.Max(1.5f, 2.5f * s)))
                    g.DrawLine(slashPen, 7 * s, 7 * s, 25 * s, 25 * s);
            }

            if (Interactive)
            {
                using (var pen = new Pen(Color.Yellow, 2f)) g.DrawRectangle(pen, 0, 0, w - 1, h - 1);
                string t = w + "px";
                using (var f = new Font("Segoe UI", 8f, FontStyle.Bold))
                {
                    var sz = g.MeasureString(t, f);
                    using (var sh = new SolidBrush(Color.Black)) g.DrawString(t, f, sh, w - sz.Width - 3, h - sz.Height - 1);
                    using (var fg = new SolidBrush(Color.Yellow)) g.DrawString(t, f, fg, w - sz.Width - 4, h - sz.Height - 2);
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!Interactive) return;
            dragging = true;
            dragOffset = e.Location;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!Interactive || !dragging) return;
            Point p = PointToScreen(e.Location);
            Location = new Point(p.X - dragOffset.X, p.Y - dragOffset.Y);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragging = false;
        }

        static GraphicsPath RoundRectF(float x, float y, float w, float h, float r)
        {
            var gp = new GraphicsPath();
            float d = r * 2;
            gp.AddArc(x, y, d, d, 180, 90);
            gp.AddArc(x + w - d, y, d, d, 270, 90);
            gp.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            gp.AddArc(x, y + h - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }
    }

    // =====================================================================
    //  Kısayol yakalayan kutu
    // =====================================================================
    class HotkeyBox : TextBox
    {
        public uint Mods;
        public Keys Key;
        public event EventHandler Changed;

        public HotkeyBox()
        {
            TabStop = false; // pencere açılınca odak buraya düşüp kısayolları askıya almasın
            ReadOnly = true;
            BackColor = SystemColors.Window;
            ShortcutsEnabled = false;
            TextAlign = HorizontalAlignment.Center;
            Cursor = Cursors.Hand;
        }

        public void SetHotkey(uint mods, Keys key)
        {
            Mods = mods;
            Key = key;
            Text = HotkeyText.Format(mods, key);
            var h = Changed;
            if (h != null) h(this, EventArgs.Empty);
        }

        static bool WinDown()
        {
            return (NativeMethods.GetAsyncKeyState(0x5B) & 0x8000) != 0 ||
                   (NativeMethods.GetAsyncKeyState(0x5C) & 0x8000) != 0;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            Keys mod = keyData & Keys.Modifiers;

            // Esc ve Tab tek başına: normal davranış (pencereyi kapat / sonraki alan)
            if (mod == Keys.None && (key == Keys.Escape || key == Keys.Tab))
                return base.ProcessCmdKey(ref msg, keyData);

            uint m = 0;
            if ((mod & Keys.Control) != 0) m |= Settings.MOD_CONTROL;
            if ((mod & Keys.Alt) != 0) m |= Settings.MOD_ALT;
            if ((mod & Keys.Shift) != 0) m |= Settings.MOD_SHIFT;
            if (WinDown()) m |= Settings.MOD_WIN;

            if (key == Keys.ControlKey || key == Keys.ShiftKey || key == Keys.Menu ||
                key == Keys.LControlKey || key == Keys.RControlKey ||
                key == Keys.LShiftKey || key == Keys.RShiftKey ||
                key == Keys.LMenu || key == Keys.RMenu ||
                key == Keys.LWin || key == Keys.RWin)
            {
                Text = HotkeyText.Format(m, Keys.None) + " + ...";
                return true;
            }

            SetHotkey(m, key);
            return true;
        }

        protected override void OnLeave(EventArgs e)
        {
            Text = HotkeyText.Format(Mods, Key);
            base.OnLeave(e);
        }
    }

    // =====================================================================
    //  Tek bir tuş yakalayan kutu (Bas-Konuş için; Ctrl/Alt/Shift kombinasyonu
    //  değil, doğrudan tek bir tuş - ör. Caps Lock, F13-F24, Sağ Ctrl - atanır).
    // =====================================================================
    class SingleKeyBox : TextBox
    {
        public Keys Key;
        public event EventHandler Changed;

        public SingleKeyBox()
        {
            TabStop = false;
            ReadOnly = true;
            BackColor = SystemColors.Window;
            ShortcutsEnabled = false;
            TextAlign = HorizontalAlignment.Center;
            Cursor = Cursors.Hand;
        }

        public void SetKey(Keys key)
        {
            Key = key;
            Text = key == Keys.None ? "(tuş seçilmedi)" : HotkeyText.Format(0, key);
            var h = Changed;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            // Esc ve Tab tek başına: normal davranış (pencereyi kapat / sonraki alan)
            if (key == Keys.Escape || key == Keys.Tab) return base.ProcessCmdKey(ref msg, keyData);
            SetKey(key);
            return true;
        }
    }

    // =====================================================================
    //  Mikrofon ayarları paneli - Ses Merkezi penceresindeki "Mikrofon"
    //  sekmesinin içinde durur (eskiden ayrı bir ayarlar penceresiydi).
    //  Değişiklikler "Kaydet"e basınca uygulanır.
    // =====================================================================
    class MicSettingsPanel : Panel
    {
        HotkeyBox hkBox, hkMuteBox, hkUnmuteBox, hkDeafenBox;
        SingleKeyBox skPtt;
        RadioButton rbDefault, rbAll;
        RadioButton rbPttLeft, rbPttRight, rbPttFree;
        CheckBox cbSound, cbVoice, cbOsd, cbOverlay, cbSecondary, cbReminder, cbPttEnabled, cbPttIcon, cbDeafen;
        TextBox txtSoundOn, txtSoundOff, txtDeafenSound, txtUndeafenSound;
        TrackBar tbSoundVol, tbVoiceVol;
        Label lblSoundVol, lblVoiceVol;
        NumericUpDown numOverlaySize, numReminderMinutes;
        Label lblWarn, lblSaved;
        bool overlayResetRequested;
        TabControl tabs;
        TabPage tabMics;

        List<Mic> liveMics = new List<Mic>();
        Panel micPanel;
        readonly List<Label> meterLabels = new List<Label>();
        readonly List<ProgressBar> meterBars = new List<ProgressBar>();
        System.Windows.Forms.Timer meterTimer;
        bool outerActive, metersOn;

        // Kısayol kutusuna girilince/çıkılınca: global kısayollar geçici olarak kapatılsın diye.
        public event EventHandler CaptureStarted;
        public event EventHandler CaptureEnded;
        // "Kaydet" düğmesine basılınca.
        public event EventHandler SaveRequested;
        // Ses Köprüsü kısayollarıyla çakışma denetimi: çakışan kısayolun adını ya da null döner.
        public Func<uint, Keys, string> ConflictCheck;

        public MicSettingsPanel(Settings s)
        {
            tabs = new TabControl { Location = new Point(4, 4), Size = new Size(444, 420) };
            var tabGeneral = new TabPage("Kısayol") { AutoScroll = true };
            var tabPtt = new TabPage("Bas-Konuş") { AutoScroll = true };
            var tabNotify = new TabPage("Bildirim") { AutoScroll = true };
            tabMics = new TabPage("Mikrofonlar");
            tabs.TabPages.Add(tabGeneral);
            tabs.TabPages.Add(tabPtt);
            tabs.TabPages.Add(tabNotify);
            tabs.TabPages.Add(tabMics);
            Controls.Add(tabs);

            BuildGeneralTab(tabGeneral);
            BuildPttTab(tabPtt);
            BuildNotifyTab(tabNotify);
            BuildMicsTab(tabMics);

            lblSaved = new Label { Location = new Point(8, 436), Size = new Size(250, 20), ForeColor = Color.ForestGreen };
            Controls.Add(lblSaved);
            var btnRevert = new Button { Text = "Geri Al", Location = new Point(268, 430), Size = new Size(85, 28) };
            var btnSave = new Button { Text = "Kaydet", Location = new Point(362, 430), Size = new Size(85, 28) };
            btnRevert.Click += delegate
            {
                if (lastLoaded != null) { LoadFrom(lastLoaded); Speech.SetVolume(lastLoaded.VoiceVolume); }
                lblSaved.Text = "Değişiklikler geri alındı.";
            };
            btnSave.Click += delegate { var h = SaveRequested; if (h != null) h(this, EventArgs.Empty); };
            Controls.Add(btnRevert);
            Controls.Add(btnSave);

            meterTimer = new System.Windows.Forms.Timer { Interval = 150 };
            meterTimer.Tick += delegate { RefreshMeters(); };
            tabs.SelectedIndexChanged += delegate { UpdateMeterState(); };

            foreach (Control c in new Control[] { hkBox, hkMuteBox, hkUnmuteBox, hkDeafenBox, skPtt })
            {
                c.Enter += delegate { var h = CaptureStarted; if (h != null) h(this, EventArgs.Empty); };
                c.Leave += delegate { var h = CaptureEnded; if (h != null) h(this, EventArgs.Empty); };
            }

            LoadFrom(s);
        }

        Settings lastLoaded;

        // Panelin tüm kutularını verilen ayarlara göre doldurur.
        public void LoadFrom(Settings s)
        {
            lastLoaded = s;
            overlayResetRequested = false;

            hkBox.SetHotkey(s.Mods, (Keys)s.Key);
            rbDefault.Checked = !s.AllMics;
            rbAll.Checked = s.AllMics;
            hkMuteBox.SetHotkey(s.MuteMods, (Keys)s.MuteKey);
            hkUnmuteBox.SetHotkey(s.UnmuteMods, (Keys)s.UnmuteKey);
            cbSecondary.Checked = s.SecondaryEnabled;
            hkDeafenBox.SetHotkey(s.DeafenMods, (Keys)s.DeafenKey);
            cbDeafen.Checked = s.DeafenEnabled;

            cbPttEnabled.Checked = s.PttEnabled;
            skPtt.SetKey((Keys)s.PttKey);
            cbPttIcon.Checked = s.PttIconEnabled;
            SetPttCorner(s.PttIconCorner);

            cbVoice.Checked = s.Voice;
            cbSound.Checked = s.Sound;
            txtSoundOn.Text = s.SoundOnFile;
            txtSoundOff.Text = s.SoundOffFile;
            txtDeafenSound.Text = s.DeafenSoundFile;
            txtUndeafenSound.Text = s.UndeafenSoundFile;
            tbSoundVol.Value = Math.Max(0, Math.Min(100, s.SoundVolume));
            lblSoundVol.Text = "%" + tbSoundVol.Value;
            tbVoiceVol.Value = Math.Max(0, Math.Min(100, s.VoiceVolume));
            lblVoiceVol.Text = "%" + tbVoiceVol.Value;
            cbOsd.Checked = s.Osd;
            cbReminder.Checked = s.MuteReminder;
            numReminderMinutes.Value = Math.Max(1, Math.Min(120, s.MuteReminderMinutes));
            cbOverlay.Checked = s.OverlayEnabled;
            numOverlaySize.Value = Math.Max(24, Math.Min(300, s.OverlaySize));

            UpdateWarning();
            UpdateSecondaryEnabled();
            UpdateDeafenEnabled();
            UpdatePttEnabled();
            UpdateReminderEnabled();
        }

        // Konuşma simgesi sürüklenerek taşınınca "Serbest" seçeneği işaretlensin
        // (paneldeki kaydedilmemiş diğer değişikliklere dokunmadan).
        public void SetPttCorner(int corner)
        {
            rbPttLeft.Checked = corner != 1 && corner != 2;
            rbPttRight.Checked = corner == 1;
            rbPttFree.Checked = corner == 2;
        }

        public void MarkSaved()
        {
            overlayResetRequested = false;
            lblSaved.Text = "✓ Kaydedildi.";
        }

        void BuildGeneralTab(TabPage p)
        {
            int y = 12;
            p.Controls.Add(new Label
            {
                Text = "Aç/Kapa kısayolu (kutuya tıklayın, sonra yeni tuş kombinasyonuna basın):",
                Location = new Point(10, y), Size = new Size(400, 20)
            });
            y += 22;

            hkBox = new HotkeyBox { Location = new Point(10, y), Width = 270 };
            hkBox.Changed += delegate { UpdateWarning(); };
            p.Controls.Add(hkBox);

            var btnReset = new Button { Text = "Varsayılan", Location = new Point(288, y - 1), Size = new Size(90, 25) };
            btnReset.Click += delegate { hkBox.SetHotkey(Settings.DefaultMods, Settings.DefaultKey); };
            p.Controls.Add(btnReset);
            y += 30;

            lblWarn = new Label { Location = new Point(10, y), Size = new Size(410, 34), ForeColor = Color.DarkRed };
            p.Controls.Add(lblWarn);
            y += 36;

            var grp = new GroupBox { Text = "Hangi mikrofon susturulsun?", Location = new Point(10, y), Size = new Size(410, 76) };
            rbDefault = new RadioButton { Text = "Varsayılan (aktif) mikrofon", Location = new Point(12, 22), AutoSize = true };
            rbAll = new RadioButton { Text = "Tüm mikrofonlar", Location = new Point(12, 46), AutoSize = true };
            grp.Controls.Add(rbDefault);
            grp.Controls.Add(rbAll);
            p.Controls.Add(grp);
            y += 86;

            hkMuteBox = new HotkeyBox { Location = new Point(80, y + 30), Width = 180 };
            hkUnmuteBox = new HotkeyBox { Location = new Point(80, y + 60), Width = 180 };

            cbSecondary = new CheckBox { Text = "Ayrı \"sustur\" / \"aç\" kısayolları da kullan", Location = new Point(10, y), AutoSize = true };
            cbSecondary.CheckedChanged += delegate { UpdateSecondaryEnabled(); };
            p.Controls.Add(cbSecondary);
            p.Controls.Add(new Label { Text = "Sustur:", Location = new Point(28, y + 33), AutoSize = true });
            p.Controls.Add(hkMuteBox);
            p.Controls.Add(new Label { Text = "Aç:", Location = new Point(28, y + 63), AutoSize = true });
            p.Controls.Add(hkUnmuteBox);
            y += 94;

            cbDeafen = new CheckBox { Text = "Sağırlaştırma kısayolunu etkinleştir", Location = new Point(10, y), AutoSize = true };
            cbDeafen.CheckedChanged += delegate { UpdateDeafenEnabled(); };
            p.Controls.Add(cbDeafen);
            y += 20;
            p.Controls.Add(new Label
            {
                Text = "(Mikrofon ve hoparlör/kulaklık sesini birlikte tek tuşla kapatıp açar - \"deafen\")",
                Location = new Point(28, y), Size = new Size(390, 30), ForeColor = Color.DimGray, Font = new Font("Segoe UI", 8f)
            });
            y += 24;

            p.Controls.Add(new Label { Text = "Tuş:", Location = new Point(28, y + 3), AutoSize = true });
            hkDeafenBox = new HotkeyBox { Location = new Point(80, y), Width = 180 };
            p.Controls.Add(hkDeafenBox);
        }

        void BuildPttTab(TabPage p)
        {
            int y = 12;
            p.Controls.Add(new Label
            {
                Text = "Bas-Konuş (push-to-talk): atadığınız tek tuşa basılı tutunca mikrofon\r\naçılır, bıraktığınızda tekrar kapanır. Ana aç/kapa kısayolundan\r\nbağımsız çalışır ve onunla birlikte de kullanılabilir.",
                Location = new Point(10, y), Size = new Size(410, 48)
            });
            y += 54;

            cbPttEnabled = new CheckBox { Text = "Bas-Konuş modunu etkinleştir", Location = new Point(10, y), AutoSize = true };
            cbPttEnabled.CheckedChanged += delegate { UpdatePttEnabled(); };
            p.Controls.Add(cbPttEnabled);
            y += 28;

            p.Controls.Add(new Label { Text = "Tuş:", Location = new Point(28, y + 3), AutoSize = true });
            skPtt = new SingleKeyBox { Location = new Point(70, y), Width = 180 };
            p.Controls.Add(skPtt);
            var btnPttClear = new Button { Text = "Temizle", Location = new Point(258, y - 1), Size = new Size(80, 25) };
            btnPttClear.Click += delegate { skPtt.SetKey(Keys.None); };
            p.Controls.Add(btnPttClear);
            y += 32;

            p.Controls.Add(new Label
            {
                Text = "İpucu: Caps Lock, Sağ Ctrl, Pause veya F13-F24 gibi normal yazarken\r\nkullanılmayan bir tuş seçmek en rahatıdır. Kutuya tıklayıp istediğiniz\r\ntuşa basmanız yeterli.",
                Location = new Point(28, y), Size = new Size(400, 44), ForeColor = Color.DimGray, Font = new Font("Segoe UI", 8f)
            });
            y += 50;

            cbPttIcon = new CheckBox { Text = "Mikrofon açıkken (konuşurken) ekranın üstünde yeşil simge göster", Location = new Point(10, y), AutoSize = true };
            p.Controls.Add(cbPttIcon);
            y += 28;

            var grpPttPos = new GroupBox { Text = "Konuşma simgesinin konumu", Location = new Point(10, y), Size = new Size(410, 100) };
            rbPttLeft = new RadioButton { Text = "Sol üst (sabit)", Location = new Point(12, 22), AutoSize = true };
            rbPttRight = new RadioButton { Text = "Sağ üst (sabit)", Location = new Point(12, 46), AutoSize = true };
            rbPttFree = new RadioButton { Text = "Serbest (sürükleyerek ayarladığım yer)", Location = new Point(12, 70), AutoSize = true };
            grpPttPos.Controls.Add(rbPttLeft);
            grpPttPos.Controls.Add(rbPttRight);
            grpPttPos.Controls.Add(rbPttFree);
            p.Controls.Add(grpPttPos);
            y += 110;

            p.Controls.Add(new Label
            {
                Text = "\"Serbest\" seçiliyken konumu değiştirmek için: tepsideki Ses Merkezi simgesine\r\nsağ tıklayıp \"Konuşma Simgesini Taşı (Sürükle)\" seçeneğini kullanın - simgeyi\r\nsürükleyip bıraktığınız yer kaydedilir ve otomatik olarak \"Serbest\" seçilir.\r\nSimgenin boyutu, Bildirim sekmesindeki kapalı-mikrofon simgesiyle aynı\r\nboyut ayarını kullanır.",
                Location = new Point(10, y), Size = new Size(410, 70), ForeColor = Color.DimGray, Font = new Font("Segoe UI", 8f)
            });
        }

        void UpdatePttEnabled()
        {
            bool on = cbPttEnabled.Checked;
            skPtt.Enabled = on;
            cbPttIcon.Enabled = on;
            rbPttLeft.Enabled = on;
            rbPttRight.Enabled = on;
            rbPttFree.Enabled = on;
        }

        void BuildNotifyTab(TabPage p)
        {
            int y = 12;
            cbVoice = new CheckBox { Text = "Türkçe sesli anons (\"Mikrofon kapalı / açık\" diye söyle)", Location = new Point(10, y), AutoSize = true };
            p.Controls.Add(cbVoice); y += 26;
            cbSound = new CheckBox { Text = "Ses efekti çal (aşağıda dosya seçilmemişse kısa ton çalar)", Location = new Point(10, y), AutoSize = true };
            p.Controls.Add(cbSound); y += 24;

            txtSoundOn = AddSoundRow(p, "Açılma sesi:", ref y);
            txtSoundOff = AddSoundRow(p, "Kapanma sesi:", ref y);
            txtDeafenSound = AddSoundRow(p, "Sağırlaştırma:", ref y);
            txtUndeafenSound = AddSoundRow(p, "Sağırlaştırma bitince:", ref y);
            y -= 4;
            p.Controls.Add(new Label
            {
                Text = "(Yalnızca .wav dosyaları çalınabilir. Sağırlaştırma sesleri seçilmezse\r\nmikrofon kapanma/açılma sesleri çalınır.)",
                Location = new Point(28, y), Size = new Size(390, 30), ForeColor = Color.Gray, Font = new Font("Segoe UI", 8f)
            });
            y += 34;

            p.Controls.Add(new Label { Text = "Ses efekti düzeyi:", Location = new Point(28, y + 6), AutoSize = true });
            tbSoundVol = new TrackBar { AutoSize = false, Location = new Point(150, y), Size = new Size(170, 30), Minimum = 0, Maximum = 100, TickFrequency = 10, SmallChange = 5, LargeChange = 10 };
            lblSoundVol = new Label { Location = new Point(322, y + 6), Size = new Size(40, 18) };
            tbSoundVol.ValueChanged += delegate { lblSoundVol.Text = "%" + tbSoundVol.Value; };
            var btnTrySound = new Button { Text = "Dene", Location = new Point(362, y + 2), Size = new Size(48, 24) };
            btnTrySound.Click += delegate { Sounds.Play(txtSoundOff.Text, true, tbSoundVol.Value, false); };
            p.Controls.Add(tbSoundVol); p.Controls.Add(lblSoundVol); p.Controls.Add(btnTrySound);
            y += 34;

            p.Controls.Add(new Label { Text = "Anons düzeyi:", Location = new Point(28, y + 6), AutoSize = true });
            tbVoiceVol = new TrackBar { AutoSize = false, Location = new Point(150, y), Size = new Size(170, 30), Minimum = 0, Maximum = 100, TickFrequency = 10, SmallChange = 5, LargeChange = 10 };
            lblVoiceVol = new Label { Location = new Point(322, y + 6), Size = new Size(40, 18) };
            tbVoiceVol.ValueChanged += delegate { lblVoiceVol.Text = "%" + tbVoiceVol.Value; };
            var btnTryVoice = new Button { Text = "Dene", Location = new Point(362, y + 2), Size = new Size(48, 24) };
            btnTryVoice.Click += delegate { Speech.SetVolume(tbVoiceVol.Value); Speech.Speak("Mikrofon kapalı"); };
            p.Controls.Add(tbVoiceVol); p.Controls.Add(lblVoiceVol); p.Controls.Add(btnTryVoice);
            y += 38;

            cbOsd = new CheckBox { Text = "Ekranın üstünde kısa bildirim yazısı göster", Location = new Point(10, y), AutoSize = true };
            p.Controls.Add(cbOsd); y += 30;

            cbReminder = new CheckBox { Text = "Mikrofon uzun süre kapalı kalırsa hatırlat", Location = new Point(10, y), AutoSize = true };
            cbReminder.CheckedChanged += delegate { UpdateReminderEnabled(); };
            p.Controls.Add(cbReminder);
            y += 24;

            p.Controls.Add(new Label { Text = "Hatırlatma aralığı:", Location = new Point(28, y + 3), AutoSize = true });
            numReminderMinutes = new NumericUpDown { Location = new Point(150, y), Width = 55, Minimum = 1, Maximum = 120, Value = 10 };
            p.Controls.Add(numReminderMinutes);
            p.Controls.Add(new Label { Text = "dakika", Location = new Point(210, y + 3), AutoSize = true });
            y += 32;

            var grpOverlay = new GroupBox { Text = "Mikrofon kapalıyken ekranda kalan simge", Location = new Point(10, y), Size = new Size(410, 90) };
            cbOverlay = new CheckBox { Text = "Mikrofon kapalıyken tüm pencerelerin üstünde simge göster", Location = new Point(12, 22), AutoSize = true };
            grpOverlay.Controls.Add(cbOverlay);
            grpOverlay.Controls.Add(new Label { Text = "Boyut:", Location = new Point(12, 50), AutoSize = true });
            numOverlaySize = new NumericUpDown { Location = new Point(60, 47), Width = 60, Minimum = 24, Maximum = 300, Value = 72 };
            grpOverlay.Controls.Add(numOverlaySize);
            grpOverlay.Controls.Add(new Label { Text = "px", Location = new Point(124, 50), AutoSize = true });
            var btnResetPos = new Button { Text = "Konumu sıfırla (sağ üst köşe)", Location = new Point(165, 46), Size = new Size(185, 24) };
            btnResetPos.Click += delegate { overlayResetRequested = true; MessageBox.Show(FindForm(), "Kaydedince simge sağ üst köşeye dönecek.", "Ses Merkezi", MessageBoxButtons.OK, MessageBoxIcon.Information); };
            grpOverlay.Controls.Add(btnResetPos);
            p.Controls.Add(grpOverlay);
            y += 98;

            p.Controls.Add(new Label
            {
                Text = "Simgeyi taşımak için: tepsideki Ses Merkezi simgesine sağ tıklayıp \"Simgeyi Taşı (Sürükle)\" seçeneğini kullanın.\r\n" +
                       "Sağırlaştırınca, mikrofon simgesinin hemen yanında kırmızı hoparlör simgesi de çıkar (onunla birlikte taşınır).",
                Location = new Point(10, y), Size = new Size(410, 46), ForeColor = Color.DimGray, Font = new Font("Segoe UI", 8f)
            });
        }

        // Etiket + dosya yolu kutusu + Gözat + X düğmelerinden oluşan bir ses dosyası satırı.
        TextBox AddSoundRow(TabPage p, string label, ref int y)
        {
            p.Controls.Add(new Label { Text = label, Location = new Point(28, y + 3), AutoSize = true });
            var txt = new TextBox { Location = new Point(172, y), Width = 138, ReadOnly = true };
            p.Controls.Add(txt);
            var btnBrowse = new Button { Text = "Gözat...", Location = new Point(314, y - 1), Size = new Size(60, 23) };
            btnBrowse.Click += delegate { BrowseSound(txt); };
            p.Controls.Add(btnBrowse);
            var btnClear = new Button { Text = "X", Location = new Point(377, y - 1), Size = new Size(26, 23) };
            btnClear.Click += delegate { txt.Text = ""; };
            p.Controls.Add(btnClear);
            y += 26;
            return txt;
        }

        void BuildMicsTab(TabPage p)
        {
            p.Controls.Add(new Label { Text = "Algılanan mikrofonlar (canlı seviye göstergesi):", Location = new Point(10, 10), AutoSize = true });
            micPanel = new Panel { Location = new Point(10, 34), Size = new Size(410, 340), AutoScroll = true, BorderStyle = BorderStyle.FixedSingle };
            p.Controls.Add(micPanel);
        }

        void BrowseSound(TextBox target)
        {
            using (var ofd = new OpenFileDialog { Filter = "WAV ses dosyası (*.wav)|*.wav|Tüm dosyalar (*.*)|*.*", Title = "Ses dosyası seçin" })
            {
                if (!string.IsNullOrEmpty(target.Text) && File.Exists(target.Text))
                    ofd.InitialDirectory = Path.GetDirectoryName(target.Text);
                if (ofd.ShowDialog(FindForm()) == DialogResult.OK)
                {
                    if (!ofd.FileName.ToLowerInvariant().EndsWith(".wav"))
                        MessageBox.Show(FindForm(), "Bu dosya .wav değil; çalınamayabilir. Yine de .wav formatına dönüştürülmüş bir dosya seçmenizi öneririz.", "Ses Merkezi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    target.Text = ofd.FileName;
                }
            }
        }

        // Ses Merkezi penceresi görünür ve "Mikrofon" sekmesi seçiliyse true verilir.
        // Seviye göstergesi yalnızca gerçekten ekrandayken çalışır (boşuna işlemci harcamasın).
        public void SetActive(bool active)
        {
            if (outerActive == active) return;
            outerActive = active;
            if (!active) lblSaved.Text = "";
            UpdateMeterState();
        }

        void UpdateMeterState()
        {
            bool on = outerActive && tabs.SelectedTab == tabMics;
            if (on == metersOn) return;
            metersOn = on;
            if (on)
            {
                FillMics();
                meterTimer.Start();
            }
            else
            {
                meterTimer.Stop();
                Audio.Release(liveMics);
                liveMics = new List<Mic>();
            }
        }

        public void Shutdown()
        {
            try { meterTimer.Stop(); } catch { }
            Audio.Release(liveMics);
            liveMics = new List<Mic>();
        }

        void FillMics()
        {
            Audio.Release(liveMics);
            liveMics = Audio.GetMics(true);
            micPanel.Controls.Clear();
            meterLabels.Clear();
            meterBars.Clear();

            int yy = 6;
            if (liveMics.Count == 0)
            {
                micPanel.Controls.Add(new Label { Text = "(Etkin mikrofon bulunamadı)", Location = new Point(6, yy), AutoSize = true });
                return;
            }
            foreach (var m in liveMics)
            {
                var lbl = new Label { Location = new Point(6, yy + 3), Size = new Size(230, 16), AutoEllipsis = true, Text = MicLabel(m) };
                var bar = new ProgressBar { Location = new Point(242, yy), Size = new Size(145, 16), Minimum = 0, Maximum = 100 };
                micPanel.Controls.Add(lbl);
                micPanel.Controls.Add(bar);
                meterLabels.Add(lbl);
                meterBars.Add(bar);
                yy += 24;
            }
        }

        static string MicLabel(Mic m)
        {
            return m.Name + (m.IsDefault ? "  (varsayılan)" : "") + (m.Muted ? "  [KAPALI]" : "  [AÇIK]");
        }

        void RefreshMeters()
        {
            for (int i = 0; i < liveMics.Count && i < meterBars.Count; i++)
            {
                float peak = 0f;
                try { if (liveMics[i].Meter != null) liveMics[i].Meter.GetPeakValue(out peak); } catch { }
                int val = (int)(Math.Min(1f, Math.Max(0f, peak)) * 100);
                try { meterBars[i].Value = val; } catch { }
                try { meterLabels[i].Text = MicLabel(liveMics[i]); } catch { }
            }
        }

        void UpdateSecondaryEnabled()
        {
            bool on = cbSecondary.Checked;
            hkMuteBox.Enabled = on;
            hkUnmuteBox.Enabled = on;
        }

        void UpdateDeafenEnabled()
        {
            hkDeafenBox.Enabled = cbDeafen.Checked;
        }

        void UpdateReminderEnabled()
        {
            numReminderMinutes.Enabled = cbReminder.Checked;
        }

        void UpdateWarning()
        {
            Keys k = hkBox.Key;
            bool plain = hkBox.Mods == 0 &&
                ((k >= Keys.A && k <= Keys.Z) || (k >= Keys.D0 && k <= Keys.D9) ||
                 k == Keys.Space || k == Keys.Return || k == Keys.Back || k.ToString().StartsWith("Oem"));
            lblWarn.Text = plain
                ? "Uyarı: Ctrl/Alt/Shift olmadan bu tuş her yerde (oyunda, sohbette) normal çalışmaz hale gelir. F13-F24, Pause veya Scroll Lock gibi tuşlar daha uygundur."
                : "";
        }

        void Warn(string text)
        {
            MessageBox.Show(FindForm(), text, "Ses Merkezi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // Kısayol Ses Köprüsü'nün bir kısayoluyla aynıysa uyarır ve true döner.
        bool Conflicts(uint mods, Keys key, string what)
        {
            if (ConflictCheck == null || key == Keys.None) return false;
            string other = ConflictCheck(mods, key);
            if (other == null) return false;
            Warn("\"" + what + "\" kısayolu (" + HotkeyText.Format(mods, key) + "), Ses Köprüsü'nün \"" + other +
                 "\" kısayoluyla aynı. Lütfen farklı bir kombinasyon seçin (ya da Ayarlar sekmesinden diğerini değiştirin).");
            return true;
        }

        // Paneldeki değerlerden yeni ayarları üretir. Bir sorun varsa kullanıcıyı uyarıp null döner.
        // Simge konumları (sürükleyerek ayarlananlar) güncel ayarlardan alınır.
        public Settings BuildResult(Settings current)
        {
            if (hkBox.Key == Keys.None)
            {
                Warn("Lütfen bir aç/kapa kısayol tuşu seçin.");
                return null;
            }
            if (cbPttEnabled.Checked && skPtt.Key == Keys.None)
            {
                Warn("Bas-Konuş etkinse lütfen bir tuş atayın (ya da Bas-Konuş'u kapatın).");
                return null;
            }
            if (cbDeafen.Checked && hkDeafenBox.Key == Keys.None)
            {
                Warn("Sağırlaştırma kısayolu etkinse lütfen bir tuş kombinasyonu seçin (ya da bu özelliği kapatın).");
                return null;
            }
            if (Conflicts(hkBox.Mods, hkBox.Key, "Aç/Kapa")) return null;
            if (cbSecondary.Checked && Conflicts(hkMuteBox.Mods, hkMuteBox.Key, "Sustur")) return null;
            if (cbSecondary.Checked && Conflicts(hkUnmuteBox.Mods, hkUnmuteBox.Key, "Aç")) return null;
            if (cbDeafen.Checked && Conflicts(hkDeafenBox.Mods, hkDeafenBox.Key, "Sağırlaştırma")) return null;

            return new Settings
            {
                Mods = hkBox.Mods,
                Key = (int)hkBox.Key,
                AllMics = rbAll.Checked,
                Sound = cbSound.Checked,
                SoundOnFile = txtSoundOn.Text,
                SoundOffFile = txtSoundOff.Text,
                DeafenSoundFile = txtDeafenSound.Text,
                UndeafenSoundFile = txtUndeafenSound.Text,
                SoundVolume = tbSoundVol.Value,
                VoiceVolume = tbVoiceVol.Value,
                Voice = cbVoice.Checked,
                Osd = cbOsd.Checked,
                OverlayEnabled = cbOverlay.Checked,
                OverlaySize = (int)numOverlaySize.Value,
                OverlayX = overlayResetRequested ? int.MinValue : current.OverlayX,
                OverlayY = overlayResetRequested ? int.MinValue : current.OverlayY,
                PttEnabled = cbPttEnabled.Checked,
                PttKey = (int)skPtt.Key,
                PttIconEnabled = cbPttIcon.Checked,
                PttIconCorner = rbPttRight.Checked ? 1 : (rbPttFree.Checked ? 2 : 0),
                PttIconX = current.PttIconX,
                PttIconY = current.PttIconY,
                MuteReminder = cbReminder.Checked,
                MuteReminderMinutes = (int)numReminderMinutes.Value,
                SecondaryEnabled = cbSecondary.Checked,
                MuteMods = hkMuteBox.Mods,
                MuteKey = (int)hkMuteBox.Key,
                UnmuteMods = hkUnmuteBox.Mods,
                UnmuteKey = (int)hkUnmuteBox.Key,
                DeafenEnabled = cbDeafen.Checked,
                DeafenMods = hkDeafenBox.Mods,
                DeafenKey = (int)hkDeafenBox.Key
            };
        }
    }

    // Mikrofon cihazlarında tak/çıkar veya varsayılan cihaz değişikliği olduğunda
    // anında haber verir (1 saniyelik taramayı beklemeden).
    class MicChangeNotifier : IMMNotificationClient
    {
        readonly Action onChanged;
        public MicChangeNotifier(Action onChanged) { this.onChanged = onChanged; }

        public int OnDeviceStateChanged(string deviceId, int newState) { Raise(); return 0; }
        public int OnDeviceAdded(string deviceId) { Raise(); return 0; }
        public int OnDeviceRemoved(string deviceId) { Raise(); return 0; }
        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string defaultDeviceId) { Raise(); return 0; }
        public int OnPropertyValueChanged(string deviceId, PROPERTYKEY key) { return 0; }

        void Raise() { try { if (onChanged != null) onChanged(); } catch { } }
    }

    // =====================================================================
    //  Mikrofon motoru + Ses Merkezi'nin tek tepsi simgesi.
    //  (Eskiden MicMuter'ın kendi tepsi uygulamasıydı; artık Ses Merkezi'nin
    //  bir parçası. Tepsi simgesi hem mikrofon durumunu hem de köşedeki
    //  küçük noktayla Ses Köprüsü durumunu gösterir.)
    // =====================================================================
    class MicEngine
    {
        const int ID_TOGGLE = 1, ID_MUTE = 2, ID_UNMUTE = 3, ID_DEAFEN = 4;

        NotifyIcon tray;
        ContextMenuStrip menu;
        HotkeyWindow hotkey;
        Settings cfg;
        OsdForm osd;
        MuteOverlayForm overlay;       // kırmızı: mikrofon manuel/toggle ile kapalı
        MuteOverlayForm talkOverlay;   // yeşil: Bas-Konuş ile şu an konuşuluyor
        MuteOverlayForm deafOverlay;   // kırmızı hoparlör: sağırlaştırılmış (hoparlör/kulaklık da kapalı)
        System.Windows.Forms.Timer poll;
        System.Windows.Forms.Timer pttPoll;
        readonly Dictionary<int, Icon> iconCache = new Dictionary<int, Icon>();
        ToolStripMenuItem miOpen, miToggle, miInfo, miOverlayMove, miTalkOverlayMove, miDeafen, miExit;
        ToolStripSeparator sepBridge, sepTop, sepAfterBridge;
        bool micEnabled;        // false: "sadece Ses Köprüsü" modu (mikrofon bölümü tamamen durur)
        readonly Icon bridgeBaseIcon;
        int lastState = -2;     // -1: mikrofon yok, 0: açık, 1: kapalı
        int bridgeStatus;       // Ses Köprüsü: 0 kapalı, 1 bekliyor, 2 ses akıyor, 3 sesi kapatılmış
        string bridgeText;
        bool overlayEditing;
        bool talkOverlayEditing;
        bool pttActive;
        bool deafened;
        DateTime mutedSince = DateTime.MinValue;
        DateTime lastReminder = DateTime.MinValue;
        IMMDeviceEnumerator notifyEnumerator;
        MicChangeNotifier notifier;
        SynchronizationContext uiContext;
        int deafenSeq;          // her sağırlaştırma basışında artar (gecikmeli işlem eskiyse uygulanmasın)
        bool deafenPending;     // sağırlaştırma sesi çalıyor, hoparlör birazdan kapanacak

        // Ses Merkezi penceresini açma ve programdan çıkma isteği (ana program bağlar).
        public Action OpenWindow;
        public Action ExitRequested;
        // Tepsi menüsü açılmadan hemen önce (Ses Köprüsü kendi menü yazılarını günceller).
        public event Action MenuOpening;
        // Simge sürüklenerek taşındığında ayarlar değişir (ayar paneli yenilensin diye).
        public event Action ConfigChanged;

        public NotifyIcon Tray { get { return tray; } }
        public Settings Config { get { return cfg; } }

        public bool MicEnabled { get { return micEnabled; } }

        // micEnabled: mikrofon özellikleri açık mı; bridgeIcon: "sadece köprü" modundaki tepsi simgesi
        public MicEngine(bool announceStart, bool micEnabled, Icon bridgeIcon)
        {
            this.micEnabled = micEnabled;
            bridgeBaseIcon = bridgeIcon;
            cfg = Settings.Load();
            Speech.SetVolume(cfg.VoiceVolume);
            if (micEnabled) ThreadPool.QueueUserWorkItem(delegate { Speech.Init(); }); // ilk çağrıyı arka planda hazırla

            menu = new ContextMenuStrip();
            miOpen = new ToolStripMenuItem("Ses Merkezi'ni Aç", null, delegate { if (OpenWindow != null) OpenWindow(); });
            miOpen.Font = new Font(miOpen.Font, FontStyle.Bold);
            miToggle = new ToolStripMenuItem("Mikrofonu sustur", null, delegate { Toggle(); });
            miInfo = new ToolStripMenuItem("") { Enabled = false };
            miOverlayMove = new ToolStripMenuItem("Simgeyi Taşı (Sürükle)", null, delegate { ToggleOverlayEdit(); });
            miTalkOverlayMove = new ToolStripMenuItem("Konuşma Simgesini Taşı (Sürükle)", null, delegate { ToggleTalkOverlayEdit(); });
            miDeafen = new ToolStripMenuItem("Sağırlaştır", null, delegate { ToggleDeafen(); });
            miExit = new ToolStripMenuItem("Çıkış", null, delegate { if (ExitRequested != null) ExitRequested(); });
            sepBridge = new ToolStripSeparator();
            sepTop = new ToolStripSeparator();
            menu.Items.Add(miOpen);
            menu.Items.Add(sepTop);
            menu.Items.Add(miToggle);
            menu.Items.Add(miDeafen);
            menu.Items.Add(miInfo);
            menu.Items.Add(sepBridge);          // Ses Köprüsü komutları bunun altına eklenir
            menu.Items.Add(miOverlayMove);
            menu.Items.Add(miTalkOverlayMove);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miExit);
            menu.Opening += delegate { var h = MenuOpening; if (h != null) h(); };
            uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            // ContextMenuStrip'i NotifyIcon'a doğrudan bağlamıyoruz: Windows'ta bu menünün
            // fare biraz kıpırdayınca kendiliğinden kapanması bilinen bir sorundur. Bunun yerine
            // menüyü sağ tıklamada elle, pencereyi önce ön plana alarak gösteriyoruz.
            tray = new NotifyIcon { Icon = GetTrayIcon(-1, 0), Text = "Ses Merkezi", Visible = true };
            tray.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right)
                {
                    NativeMethods.SetForegroundWindow(hotkey.Handle);
                    menu.Show(Cursor.Position);
                }
            };
            tray.DoubleClick += delegate { if (OpenWindow != null) OpenWindow(); };

            osd = new OsdForm();
            overlay = new MuteOverlayForm(Color.FromArgb(225, 60, 60), true);
            talkOverlay = new MuteOverlayForm(Color.FromArgb(50, 170, 90), false);
            deafOverlay = new MuteOverlayForm(Color.FromArgb(225, 60, 60), true, true);

            // Bas-Konuş tuşunun fiziksel olarak basılı olup olmadığını sürekli kontrol eder
            // (RegisterHotKey kullanmaz, bu yüzden her tuş türünde güvenilir çalışır).
            // UpdatePttWatcher() çağrılmadıkça (yani Bas-Konuş kapalıyken) durdurulmuş kalır.
            pttPoll = new System.Windows.Forms.Timer { Interval = 40 };
            pttPoll.Tick += delegate
            {
                bool down = (NativeMethods.GetAsyncKeyState(cfg.PttKey) & 0x8000) != 0;
                if (down && !pttActive)
                {
                    pttActive = true;
                    ApplyMicStateSilent(false); // mikrofonu aç (konuş)
                    ShowTalkOverlay(true);
                }
                else if (!down && pttActive)
                {
                    pttActive = false;
                    ApplyMicStateSilent(true); // mikrofonu kapat
                    ShowTalkOverlay(false);
                }
            };

            hotkey = new HotkeyWindow();
            if (micEnabled) ApplyHotkey(announceStart, true);
            TryRegisterDeviceNotifications();

            poll = new System.Windows.Forms.Timer { Interval = 1000 };
            int tickCount = 0;
            poll.Tick += delegate
            {
                RefreshState(false);
                tickCount++;
                // Bazı oyunlar simgeyi kendi üstlerine alabiliyor; bunu seyrek ve
                // odak/etkinliği (foreground) hiç değiştirmeyen bir şekilde düzeltiyoruz.
                // (TopMost'u kapatıp açmak -diğer pencerelerin, ör. sağ-tık menüsünün-
                // odağını çalabildiği için KULLANILMAZ.)
                if (!overlayEditing && overlay.Visible && tickCount % 5 == 0)
                {
                    NativeMethods.SetWindowPos(overlay.Handle, HwndTopmost, 0, 0, 0, 0,
                        SwpNoMove | SwpNoSize | SwpNoActivate);
                }
                if (!talkOverlayEditing && talkOverlay.Visible && tickCount % 5 == 0)
                {
                    NativeMethods.SetWindowPos(talkOverlay.Handle, HwndTopmost, 0, 0, 0, 0,
                        SwpNoMove | SwpNoSize | SwpNoActivate);
                }
                if (deafOverlay.Visible && tickCount % 5 == 0)
                {
                    NativeMethods.SetWindowPos(deafOverlay.Handle, HwndTopmost, 0, 0, 0, 0,
                        SwpNoMove | SwpNoSize | SwpNoActivate);
                }
                // Sağırlaştırılmışken hoparlör sesi başka yoldan (Windows ses ayarı, klavye tuşu,
                // yeni kulaklık takılması) açıldıysa hoparlör simgesini kaldır.
                if (deafened && !deafenPending && tickCount % 2 == 0) CheckDeafenStillActive();
                // Mikrofon kapalıyken, sonradan açılan/yeniden bağlanan uygulamaların
                // (ör. Discord'un ağ kopup yeniden bağlanması) ses oturumunu da sustur.
                if (lastState == 1 && tickCount % 5 == 0) ReapplySessionMute();

                // Mikrofon uzun süredir kapalıysa hatırlat.
                if (cfg.MuteReminder && lastState == 1 && mutedSince != DateTime.MinValue)
                {
                    var now = DateTime.Now;
                    double sinceMuted = (now - mutedSince).TotalMinutes;
                    double sinceReminder = lastReminder == DateTime.MinValue
                        ? sinceMuted
                        : (now - lastReminder).TotalMinutes;
                    if (sinceMuted >= cfg.MuteReminderMinutes && sinceReminder >= cfg.MuteReminderMinutes)
                    {
                        lastReminder = now;
                        if (cfg.Voice) Speech.Speak("Mikrofon hâlâ kapalı");
                        if (cfg.Osd) osd.ShowMessage("Mikrofon hâlâ KAPALI", Color.OrangeRed);
                    }
                }
            };
            if (micEnabled)
            {
                poll.Start();
                RefreshState(true);
            }
            else
            {
                ApplyMicMenu();
                UpdateTrayVisual();
                if (announceStart)
                    tray.ShowBalloonTip(3000, "Ses Merkezi çalışıyor", "Sadece Ses Köprüsü modunda (mikrofon özellikleri kapalı).", ToolTipIcon.Info);
            }
        }

        // Mikrofon özelliklerini çalışırken açıp kapatır (Ayarlar sekmesindeki kutucuk).
        public void SetMicEnabled(bool on)
        {
            if (micEnabled == on) return;
            if (!on)
            {
                FinishOverlayEditing();
                if (deafened) ToggleDeafen(); // hoparlör/kulaklık kapalı kalmasın
                micEnabled = false;
                hotkey.UnregisterAll();
                pttPoll.Stop();
                pttActive = false;
                poll.Stop();
                if (overlay.Visible) overlay.Hide();
                if (talkOverlay.Visible) talkOverlay.Hide();
                if (deafOverlay.Visible) deafOverlay.Hide();
                if (osd.Visible) osd.Hide();
                lastState = -2;
                mutedSince = DateTime.MinValue;
                lastReminder = DateTime.MinValue;
            }
            else
            {
                micEnabled = true;
                ApplyHotkey(false, true);
                poll.Start();
                RefreshState(true);
            }
            ApplyMicMenu();
            UpdateTrayVisual();
        }

        // Mikrofon kapalıyken mikrofon menü öğeleri ve gereksiz ayırıcılar gizlenir.
        void ApplyMicMenu()
        {
            bool on = micEnabled;
            miToggle.Available = on;
            miDeafen.Available = on;
            miInfo.Available = on;
            miOverlayMove.Available = on;
            miTalkOverlayMove.Available = on;
            sepTop.Available = on;
            if (sepAfterBridge != null) sepAfterBridge.Available = on;
        }

        void TryRegisterDeviceNotifications()
        {
            try
            {
                notifyEnumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                notifier = new MicChangeNotifier(delegate
                {
                    try { osd.BeginInvoke((Action)delegate { RefreshState(true); }); }
                    catch { }
                });
                notifyEnumerator.RegisterEndpointNotificationCallback(notifier);
            }
            catch
            {
                // Bazı sistemlerde bildirim kaydı başarısız olabilir; bu durumda
                // 1 saniyelik normal tarama (poll) zaten yedek olarak çalışmaya devam eder.
                notifyEnumerator = null;
                notifier = null;
            }
        }

        void ReapplySessionMute()
        {
            var mics = Audio.GetMics(cfg.AllMics);
            try { foreach (var m in mics) Audio.MuteCaptureSessions(m.Dev, true); }
            finally { Audio.Release(mics); }
        }

        static readonly IntPtr HwndTopmost = new IntPtr(-1);
        const uint SwpNoMove = 0x2, SwpNoSize = 0x1, SwpNoActivate = 0x10;

        string HotkeyString { get { return HotkeyText.Format(cfg.Mods, (Keys)cfg.Key); } }

        void ApplyHotkey(bool startup, bool announcePtt)
        {
            hotkey.UnregisterAll();
            if (!micEnabled) { pttPoll.Stop(); return; }
            bool ok = hotkey.Register(ID_TOGGLE, cfg.Mods, (uint)cfg.Key, delegate { Toggle(); });
            miInfo.Text = "Kısayol: " + HotkeyString + (ok ? "" : " (KULLANILAMIYOR)");

            bool okMute = true, okUnmute = true;
            if (cfg.SecondaryEnabled && cfg.MuteKey != (int)Keys.None)
                okMute = hotkey.Register(ID_MUTE, cfg.MuteMods, (uint)cfg.MuteKey, delegate { ApplyMicState(true); });
            if (cfg.SecondaryEnabled && cfg.UnmuteKey != (int)Keys.None)
                okUnmute = hotkey.Register(ID_UNMUTE, cfg.UnmuteMods, (uint)cfg.UnmuteKey, delegate { ApplyMicState(false); });

            bool okDeafen = true;
            if (cfg.DeafenEnabled && cfg.DeafenKey != (int)Keys.None)
                okDeafen = hotkey.Register(ID_DEAFEN, cfg.DeafenMods, (uint)cfg.DeafenKey, delegate { ToggleDeafen(); });

            UpdatePttWatcher(announcePtt);

            if (!ok)
            {
                tray.ShowBalloonTip(5000, "Ses Merkezi",
                    "Kısayol (" + HotkeyString + ") kaydedilemedi; başka bir program kullanıyor olabilir. " +
                    "Tepsideki simgeye çift tıklayıp farklı bir tuş seçin.", ToolTipIcon.Warning);
            }
            else if (startup)
            {
                tray.ShowBalloonTip(3000, "Ses Merkezi çalışıyor",
                    "Mikrofonu susturmak/açmak için: " + HotkeyString + "\nAyarlar için simgeye çift tıklayın.", ToolTipIcon.Info);
            }
            if (cfg.SecondaryEnabled && (!okMute || !okUnmute))
            {
                tray.ShowBalloonTip(5000, "Ses Merkezi",
                    "Ayrı sustur/aç kısayollarından biri kaydedilemedi; başka bir program kullanıyor olabilir.",
                    ToolTipIcon.Warning);
            }
            if (cfg.DeafenEnabled && !okDeafen)
            {
                tray.ShowBalloonTip(5000, "Ses Merkezi",
                    "Sağırlaştırma kısayolu kaydedilemedi; başka bir program kullanıyor olabilir.",
                    ToolTipIcon.Warning);
            }
        }

        // Bas-Konuş: RegisterHotKey (sistem kısayol API'si) kullanmak yerine, atanan
        // tuşun fiziksel olarak basılı olup olmadığını doğrudan ve sürekli kontrol eder.
        // Bu sayede Caps Lock, Pause, Sağ Ctrl gibi RegisterHotKey ile her zaman güvenilir
        // çalışmayabilen tuş türleri de dâhil, HER TUŞ TÜRÜ için garanti çalışır.
        void UpdatePttWatcher(bool announce)
        {
            bool should = cfg.PttEnabled && cfg.PttKey != (int)Keys.None;
            if (should)
            {
                if (!pttPoll.Enabled)
                {
                    if (announce) tray.ShowBalloonTip(3000, "Ses Merkezi",
                        "Bas-Konuş etkin: " + HotkeyText.Format(0, (Keys)cfg.PttKey) + " tuşuna basılı tutunca mikrofon açılır.",
                        ToolTipIcon.Info);
                    pttPoll.Start();
                }
            }
            else
            {
                pttPoll.Stop();
                if (pttActive)
                {
                    pttActive = false;
                    ApplyMicStateSilent(true);
                    ShowTalkOverlay(false);
                }
            }
        }

        void Toggle()
        {
            var mics = Audio.GetMics(cfg.AllMics);
            bool target;
            try
            {
                if (mics.Count == 0)
                {
                    if (cfg.Osd) osd.ShowMessage("Mikrofon bulunamadı", Color.Orange);
                    return;
                }
                bool allMuted = true;
                foreach (var m in mics) if (!m.Muted) { allMuted = false; break; }
                target = !allMuted;
            }
            finally { Audio.Release(mics); }
            ApplyMicState(target);
        }

        // Sağırlaştırma (deafen): tek tuşla hem mikrofon(lar)ı hem de varsayılan
        // hoparlör/kulaklık çıkışını birlikte susturur/açar - Discord'daki "sağırlaştır"
        // düğmesine benzer şekilde. Ana aç/kapa kısayolundan bağımsız bir anahtardır.
        void ToggleDeafen()
        {
            deafened = !deafened;
            bool target = deafened;
            int seq = ++deafenSeq;

            var mics = Audio.GetMics(cfg.AllMics);
            try
            {
                foreach (var m in mics)
                {
                    TrySetMute(m, target);
                    Audio.MuteCaptureSessions(m.Dev, target);
                }
            }
            finally { Audio.Release(mics); }

            if (target)
            {
                // Önce bildirim sesi ve anons çalınır, SONRA hoparlör kapanır;
                // yoksa hoparlör kapalı olduğu için ses duyulmaz.
                bool sound = cfg.Sound, voice = cfg.Voice;
                int vol = cfg.SoundVolume;
                string file = FileOr(cfg.DeafenSoundFile, cfg.SoundOffFile);
                if (sound || voice)
                {
                    deafenPending = true;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        if (sound) Sounds.Play(file, true, vol, true);
                        if (voice) Speech.SpeakSync("Sağırlaştırıldı");
                        uiContext.Post(delegate
                        {
                            if (seq != deafenSeq) return; // bu arada tekrar basıldı
                            deafenPending = false;
                            if (deafened) MuteOutput(true);
                        }, null);
                    });
                }
                else
                {
                    deafenPending = false;
                    MuteOutput(true);
                }
            }
            else
            {
                deafenPending = false;
                MuteOutput(false);
                if (cfg.Sound)
                {
                    string file = FileOr(cfg.UndeafenSoundFile, cfg.SoundOnFile);
                    Sounds.Play(file, false, cfg.SoundVolume, false);
                }
                if (cfg.Voice) Speech.Speak("Sağırlaştırma kaldırıldı");
            }

            if (cfg.Osd)
            {
                if (target) osd.ShowMessage("SAĞIRLAŞTIRILDI (mikrofon + ses kapalı)", Color.FromArgb(255, 90, 90));
                else osd.ShowMessage("SAĞIRLAŞTIRMA KALDIRILDI", Color.FromArgb(90, 220, 120));
            }
            UpdateOverlay(target);
            UpdateDeafOverlay();

            RefreshState(true);
        }

        void MuteOutput(bool mute)
        {
            var outDev = Audio.GetDefaultRenderDevice();
            if (outDev == null) return;
            try { TrySetMute(outDev, mute); } finally { Audio.Release(outDev); }
        }

        // Seçilen dosya varsa onu, yoksa yedek dosyayı döner.
        static string FileOr(string preferred, string fallback)
        {
            if (!string.IsNullOrEmpty(preferred) && File.Exists(preferred)) return preferred;
            return fallback;
        }

        // Sağırlaştırılmışken mikrofon simgesinin yanında kırmızı hoparlör simgesi.
        void UpdateDeafOverlay()
        {
            bool show = deafened && micEnabled && cfg.OverlayEnabled && !overlayEditing;
            if (show)
            {
                deafOverlay.Size = new Size(cfg.OverlaySize, cfg.OverlaySize);
                PositionDeafOverlay();
                if (!deafOverlay.Visible) deafOverlay.Show();
            }
            else if (deafOverlay.Visible) deafOverlay.Hide();
        }

        // Mikrofon simgesinin hemen yanına (ekranın sağ yarısındaysa soluna, sol yarısındaysa sağına).
        void PositionDeafOverlay()
        {
            Rectangle b = Screen.PrimaryScreen.Bounds;
            int sz = cfg.OverlaySize;
            int mx = cfg.OverlayX == int.MinValue ? b.Right - sz - 24 : cfg.OverlayX;
            int my = cfg.OverlayY == int.MinValue ? b.Top + 24 : cfg.OverlayY;
            int gap = Math.Max(6, sz / 8);
            int x = (mx + sz / 2 > b.Left + b.Width / 2) ? mx - sz - gap : mx + sz + gap;
            deafOverlay.Location = new Point(x, my);
        }

        void CheckDeafenStillActive()
        {
            var outDev = Audio.GetDefaultRenderDevice();
            if (outDev == null) return;
            bool muted;
            try { muted = outDev.Muted; }
            catch { return; }
            finally { Audio.Release(outDev); }
            if (!muted)
            {
                deafened = false;
                miDeafen.Text = "Sağırlaştır";
                UpdateDeafOverlay();
                UpdateTrayVisual();
            }
        }

        // Bas-Konuş için: sessizce (ses/anons/kırmızı simge olmadan) mikrofon durumunu
        // uygular - yalnızca cihaz+oturum susturma/açma, görsel/sesli geri bildirim yok.
        void ApplyMicStateSilent(bool target)
        {
            var mics = Audio.GetMics(cfg.AllMics);
            try
            {
                foreach (var m in mics)
                {
                    TrySetMute(m, target);
                    Audio.MuteCaptureSessions(m.Dev, target);
                }
            }
            finally { Audio.Release(mics); }
            RefreshState(true);
        }

        // Tüm mikrofonlara belirtilen durumu uygular (hem toggle, hem ayrı sustur/aç
        // kısayolları tarafından paylaşılan, geri bildirimli/görünür ortak mantık).
        void ApplyMicState(bool target)
        {
            var mics = Audio.GetMics(cfg.AllMics);
            try
            {
                if (mics.Count == 0)
                {
                    if (cfg.Osd) osd.ShowMessage("Mikrofon bulunamadı", Color.Orange);
                    return;
                }
                var failed = new List<string>();
                foreach (var m in mics)
                {
                    if (!TrySetMute(m, target)) failed.Add(m.Name);
                    // Cihaz seviyesi mute'a ek olarak, Discord gibi uygulamaların kendi ses
                    // oturumunu da sustur - bazı uygulamalar sadece cihaz mute'unu dikkate almıyor.
                    Audio.MuteCaptureSessions(m.Dev, target);
                }
                Feedback(target);

                if (failed.Count > 0)
                {
                    tray.ShowBalloonTip(6000, "Ses Merkezi - Uyarı",
                        (target ? "Şu mikrofon(lar) susturulamadı: " : "Şu mikrofon(lar) açılamadı: ") +
                        string.Join(", ", failed.ToArray()) +
                        "\nBaşka bir uygulama bu cihazı özel (exclusive) modda kullanıyor olabilir. " +
                        "Ses Ayarları > Ses Denetim Masası'nda cihazın \"Gelişmiş\" sekmesinden " +
                        "\"Uygulamaların bu aygıtın özel denetimini almasına izin ver\" kutusunu kapatmayı deneyin.",
                        ToolTipIcon.Warning);
                }
            }
            finally { Audio.Release(mics); }
            RefreshState(true);
        }

        // Susturma komutunu uygular ve gerçekten etkili olup olmadığını doğrular;
        // bazı sürücüler/uygulamalar (örn. cihazı özel modda tutan bir program)
        // komutu sessizce yok sayabiliyor, bu yüzden tek seferlik "başarılı" varsaymıyoruz.
        static bool TrySetMute(Mic m, bool target)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try { m.ApplyMute(target); } catch { }
                try { if (m.Muted == target) return true; } catch { }
                Thread.Sleep(30);
            }
            return false;
        }

        void Feedback(bool muted)
        {
            if (cfg.Sound) PlaySoundFeedback(muted);
            if (cfg.Voice)
            {
                Speech.Speak(muted ? "Mikrofon kapalı" : "Mikrofon açık");
            }
            if (cfg.Osd)
            {
                if (muted) osd.ShowMessage("Mikrofon KAPALI", Color.FromArgb(255, 90, 90));
                else osd.ShowMessage("Mikrofon AÇIK", Color.FromArgb(90, 220, 120));
            }
            UpdateOverlay(muted);
        }

        void PlaySoundFeedback(bool muted)
        {
            Sounds.Play(muted ? cfg.SoundOffFile : cfg.SoundOnFile, muted, cfg.SoundVolume, false);
        }

        void UpdateOverlay(bool muted)
        {
            if (overlayEditing) return;
            if (muted && cfg.OverlayEnabled)
            {
                overlay.Size = new Size(cfg.OverlaySize, cfg.OverlaySize);
                PositionOverlay();
                if (!overlay.Visible) overlay.Show();
            }
            else
            {
                if (overlay.Visible) overlay.Hide();
            }
        }

        void PositionOverlay()
        {
            Rectangle b = Screen.PrimaryScreen.Bounds;
            int x = cfg.OverlayX == int.MinValue ? b.Right - cfg.OverlaySize - 24 : cfg.OverlayX;
            int y = cfg.OverlayY == int.MinValue ? b.Top + 24 : cfg.OverlayY;
            overlay.Location = new Point(x, y);
        }

        void ToggleOverlayEdit()
        {
            overlayEditing = !overlayEditing;
            if (overlayEditing)
            {
                overlay.Size = new Size(Math.Max(cfg.OverlaySize, 48), Math.Max(cfg.OverlaySize, 48));
                PositionOverlay();
                overlay.SetInteractive(true);
                if (!overlay.Visible) overlay.Show();
                miOverlayMove.Text = "Konumu Kaydet (Taşımayı Bitir)";
                tray.ShowBalloonTip(4000, "Ses Merkezi",
                    "Simgeyi fare ile sürükleyip istediğiniz yere taşıyın. Bitirince tepsi menüsünden \"Konumu Kaydet\" seçin.",
                    ToolTipIcon.Info);
            }
            else
            {
                cfg.OverlayX = overlay.Location.X;
                cfg.OverlayY = overlay.Location.Y;
                cfg.Save();
                overlay.SetInteractive(false);
                miOverlayMove.Text = "Simgeyi Taşı (Sürükle)";
                RefreshState(true);
                var h = ConfigChanged; if (h != null) h();
            }
        }

        // Bas-Konuş aktifken ekranda yeşil "konuşuyor" simgesini gösterir/gizler.
        void ShowTalkOverlay(bool show)
        {
            if (talkOverlayEditing) return;
            if (show && cfg.PttIconEnabled)
            {
                talkOverlay.Size = new Size(cfg.OverlaySize, cfg.OverlaySize);
                PositionTalkOverlay();
                if (!talkOverlay.Visible) talkOverlay.Show();
            }
            else
            {
                if (talkOverlay.Visible) talkOverlay.Hide();
            }
        }

        void PositionTalkOverlay()
        {
            Rectangle b = Screen.PrimaryScreen.Bounds;
            int x, y;
            if (cfg.PttIconCorner == 1) // sağ üst (sabit)
            {
                x = b.Right - cfg.OverlaySize - 24;
                y = b.Top + 24;
            }
            else if (cfg.PttIconCorner == 2) // serbest
            {
                x = cfg.PttIconX == int.MinValue ? b.Left + 24 : cfg.PttIconX;
                y = cfg.PttIconY == int.MinValue ? b.Top + 24 : cfg.PttIconY;
            }
            else // 0: sol üst (sabit, varsayılan)
            {
                x = b.Left + 24;
                y = b.Top + 24;
            }
            talkOverlay.Location = new Point(x, y);
        }

        void ToggleTalkOverlayEdit()
        {
            talkOverlayEditing = !talkOverlayEditing;
            if (talkOverlayEditing)
            {
                talkOverlay.Size = new Size(Math.Max(cfg.OverlaySize, 48), Math.Max(cfg.OverlaySize, 48));
                PositionTalkOverlay();
                talkOverlay.SetInteractive(true);
                if (!talkOverlay.Visible) talkOverlay.Show();
                miTalkOverlayMove.Text = "Konumu Kaydet (Taşımayı Bitir)";
                tray.ShowBalloonTip(4000, "Ses Merkezi",
                    "Yeşil simgeyi fare ile sürükleyip istediğiniz yere taşıyın. Bitirince tepsi menüsünden \"Konumu Kaydet\" seçin.",
                    ToolTipIcon.Info);
            }
            else
            {
                cfg.PttIconX = talkOverlay.Location.X;
                cfg.PttIconY = talkOverlay.Location.Y;
                cfg.PttIconCorner = 2; // sürüklenince otomatik olarak "Serbest" konuma geçer
                cfg.Save();
                talkOverlay.SetInteractive(false);
                miTalkOverlayMove.Text = "Konuşma Simgesini Taşı (Sürükle)";
                if (!pttActive) talkOverlay.Hide();
                var h = ConfigChanged; if (h != null) h();
            }
        }

        void RefreshState(bool force)
        {
            if (!micEnabled) return;
            int state;
            var mics = Audio.GetMics(cfg.AllMics);
            try
            {
                if (mics.Count == 0) state = -1;
                else
                {
                    state = 1;
                    foreach (var m in mics) if (!m.Muted) { state = 0; break; }
                }
            }
            finally { Audio.Release(mics); }

            if (!force && state == lastState) return;
            int prevState = lastState;
            lastState = state;

            if (state == 1 && prevState != 1)
            {
                mutedSince = DateTime.Now;
                lastReminder = DateTime.MinValue;
            }
            else if (state != 1)
            {
                mutedSince = DateTime.MinValue;
                lastReminder = DateTime.MinValue;
            }

            UpdateTrayVisual();
            miToggle.Text = state == 1 ? "Mikrofonu aç" : "Mikrofonu sustur";
            miDeafen.Text = deafened ? "Sağırlaştırmayı Kaldır" : "Sağırlaştır";
            UpdateOverlay(state == 1);
            UpdateDeafOverlay();
        }

        // ------------------------------------------------------------ Ses Merkezi bağlantıları

        // Ayar panelinde bir kısayol kutusuna yazılırken mevcut kısayollar araya girmesin.
        public void SuspendHotkeys()
        {
            hotkey.UnregisterAll();
            pttPoll.Stop();           // Bas-Konuş tuşuna yazarken yanlışlıkla tetiklenmesin
            if (pttActive)
            {
                pttActive = false;
                ApplyMicStateSilent(true);
                ShowTalkOverlay(false);
            }
        }

        public void ResumeHotkeys()
        {
            ApplyHotkey(false, false);
        }

        // Simge taşıma modu açıksa bitirir (konumu kaydeder).
        public void FinishOverlayEditing()
        {
            if (overlayEditing) ToggleOverlayEdit();
            if (talkOverlayEditing) ToggleTalkOverlayEdit();
        }

        // Ekranın üstünde kısa bilgi yazısı (Ses Köprüsü / klavye-fare bildirimleri için).
        public void ShowOsdMessage(string text, Color color)
        {
            try { osd.ShowMessage(text, color); } catch { }
        }

        // Ayar panelinde "Kaydet"e basılınca.
        public void ApplySettings(Settings s)
        {
            bool wasPtt = cfg.PttEnabled && cfg.PttKey != (int)Keys.None;
            cfg = s;
            cfg.Save();
            Speech.SetVolume(cfg.VoiceVolume);
            ApplyHotkey(false, true);
            bool isPtt = cfg.PttEnabled && cfg.PttKey != (int)Keys.None;
            // Bas-Konuş yeni açıldıysa mikrofon kapanır (tuşa basınca açılacak);
            // Bas-Konuş kapatıldıysa mikrofon açılır (kapalı konumda kalmasın).
            if (micEnabled && isPtt && !wasPtt) ApplyMicState(true);
            else if (micEnabled && !isPtt && wasPtt) ApplyMicState(false);
            RefreshState(true);
        }

        // Verilen kombinasyon mikrofon kısayollarından birine aitse adını döner (yoksa null).
        public string ComboName(uint mods, int vk)
        {
            if (vk == 0 || !micEnabled) return null;
            if (cfg.Mods == mods && cfg.Key == vk) return "Mikrofon aç/kapa";
            if (cfg.SecondaryEnabled && cfg.MuteMods == mods && cfg.MuteKey == vk) return "Mikrofon sustur";
            if (cfg.SecondaryEnabled && cfg.UnmuteMods == mods && cfg.UnmuteKey == vk) return "Mikrofon aç";
            if (cfg.DeafenEnabled && cfg.DeafenMods == mods && cfg.DeafenKey == vk) return "Sağırlaştırma";
            return null;
        }

        // Ses Köprüsü komutlarını tepsi menüsüne (mikrofon komutlarının altına) ekler.
        public void InsertMenuItems(ToolStripItem[] items)
        {
            int idx = menu.Items.IndexOf(sepBridge) + 1;
            foreach (ToolStripItem it in items) menu.Items.Insert(idx++, it);
            sepAfterBridge = new ToolStripSeparator();
            sepAfterBridge.Available = micEnabled;
            menu.Items.Insert(idx, sepAfterBridge);
        }

        // Ses Köprüsü durumu (tepsi simgesinin köşesindeki nokta ve ipucu yazısı için).
        public void SetBridgeStatus(int status, string text)
        {
            if (status == bridgeStatus && text == bridgeText) return;
            bridgeStatus = status;
            bridgeText = text;
            UpdateTrayVisual();
        }

        void UpdateTrayVisual()
        {
            if (!micEnabled)
            {
                string bt = "Ses Merkezi - " + (string.IsNullOrEmpty(bridgeText) ? "Köprü kapalı" : bridgeText);
                if (bt.Length > 63) bt = bt.Substring(0, 63);
                if (tray.Text != bt) tray.Text = bt;
                Icon bic = GetBridgeOnlyIcon(bridgeStatus);
                if (tray.Icon != bic) tray.Icon = bic;
                return;
            }
            int st = lastState == 0 || lastState == 1 ? lastState : -1;
            string mic = st == -1 ? "Mikrofon yok" : (st == 1 ? "Mikrofon KAPALI" : "Mikrofon AÇIK");
            if (deafened) mic = "SAĞIRLAŞTIRILDI";
            string t = string.IsNullOrEmpty(bridgeText) ? "Ses Merkezi - " + mic : mic + " | " + bridgeText;
            if (t.Length > 63) t = t.Substring(0, 63); // Windows sınırı
            if (tray.Text != t) tray.Text = t;
            Icon ic = GetTrayIcon(st, bridgeStatus);
            if (tray.Icon != ic) tray.Icon = ic;
        }

        static Color BridgeDotColor(int bridge)
        {
            if (bridge == 1) return Color.FromArgb(255, 190, 40);   // köprü açık, ses bekleniyor
            if (bridge == 2) return Color.FromArgb(60, 150, 255);   // köprüden ses akıyor
            if (bridge == 3) return Color.FromArgb(70, 70, 70);     // köprü sesi kapatılmış
            return Color.Empty;
        }

        // "Sadece köprü" modunda: Ses Köprüsü simgesi + durum noktası
        Icon GetBridgeOnlyIcon(int bridge)
        {
            int key = 1000 + bridge;
            Icon ic;
            if (iconCache.TryGetValue(key, out ic)) return ic;
            if (bridgeBaseIcon == null) ic = MakeIcon(Color.SteelBlue, false, BridgeDotColor(bridge));
            else
            {
                using (var bmp = new Bitmap(32, 32))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.Clear(Color.Transparent);
                        g.DrawIcon(bridgeBaseIcon, new Rectangle(0, 0, 32, 32));
                        Color dot = BridgeDotColor(bridge);
                        if (dot != Color.Empty)
                        {
                            using (var db = new SolidBrush(dot)) g.FillEllipse(db, 17, 17, 14, 14);
                            using (var dp = new Pen(Color.White, 2f)) g.DrawEllipse(dp, 17, 17, 14, 14);
                        }
                    }
                    IntPtr h = bmp.GetHicon();
                    Icon tmp = Icon.FromHandle(h);
                    ic = (Icon)tmp.Clone();
                    tmp.Dispose();
                    NativeMethods.DestroyIcon(h);
                }
            }
            iconCache[key] = ic;
            return ic;
        }

        Icon GetTrayIcon(int micState, int bridge)
        {
            int key = (micState + 1) * 10 + bridge;
            Icon ic;
            if (iconCache.TryGetValue(key, out ic)) return ic;
            Color bg = micState == 1 ? Color.FromArgb(215, 50, 50) : (micState == 0 ? Color.FromArgb(40, 160, 70) : Color.Gray);
            ic = MakeIcon(bg, micState == 1, BridgeDotColor(bridge));
            iconCache[key] = ic;
            return ic;
        }

        public void Shutdown()
        {
            poll.Stop();
            try { pttPoll.Stop(); pttPoll.Dispose(); } catch { }
            hotkey.UnregisterAll();
            hotkey.DestroyHandle();
            if (notifyEnumerator != null)
            {
                try
                {
                    if (notifier != null) notifyEnumerator.UnregisterEndpointNotificationCallback(notifier);
                    Marshal.ReleaseComObject(notifyEnumerator);
                }
                catch { }
            }
            tray.Visible = false;
            tray.Dispose();
            try { menu.Dispose(); } catch { }
            osd.Dispose();
            overlay.Dispose();
            talkOverlay.Dispose();
            deafOverlay.Dispose();
            Speech.Shutdown();
            foreach (var ic in iconCache.Values) { try { ic.Dispose(); } catch { } }
            iconCache.Clear();
        }

        static Icon MakeIcon(Color bg, bool slash, Color dot)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var b = new SolidBrush(bg)) g.FillEllipse(b, 0, 0, 31, 31);
                    using (var w = new SolidBrush(Color.White))
                    using (var p = new Pen(Color.White, 2.5f))
                    {
                        using (var path = RoundRect(12, 5, 8, 14, 4)) g.FillPath(w, path);
                        g.DrawArc(p, 8, 8, 16, 15, 0, 180);
                        g.DrawLine(p, 16, 23, 16, 27);
                        g.DrawLine(p, 11, 27, 21, 27);
                    }
                    if (slash)
                    {
                        using (var under = new Pen(bg, 6f)) g.DrawLine(under, 7, 7, 25, 25);
                        using (var sp = new Pen(Color.White, 2.5f)) g.DrawLine(sp, 7, 7, 25, 25);
                    }
                    if (dot != Color.Empty)
                    {
                        // Sağ alt köşede Ses Köprüsü durum noktası
                        using (var db = new SolidBrush(dot)) g.FillEllipse(db, 17, 17, 14, 14);
                        using (var dp = new Pen(Color.White, 2f)) g.DrawEllipse(dp, 17, 17, 14, 14);
                    }
                }
                IntPtr h = bmp.GetHicon();
                Icon tmp = Icon.FromHandle(h);
                Icon copy = (Icon)tmp.Clone();
                tmp.Dispose();
                NativeMethods.DestroyIcon(h);
                return copy;
            }
        }

        static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            var gp = new GraphicsPath();
            float d = r * 2;
            gp.AddArc(x, y, d, d, 180, 90);
            gp.AddArc(x + w - d, y, d, d, 270, 90);
            gp.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            gp.AddArc(x, y + h - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }
    }
}
