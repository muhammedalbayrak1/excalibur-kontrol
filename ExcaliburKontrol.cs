// Excalibur Kontrol - Casper Excalibur G770 (NLAK 001) için küçük bir kontrol uygulaması.
// Casper ile resmi bağlantısı yoktur. Donanım protokolü şu MIT lisanslı projelerden alınmıştır:
//   github.com/Skavces/linuxcalibur-control-center   (Copyright (c) 2026 Skavces)
//   github.com/qazryo/excalibur-control-center-rust  (Copyright (c) 2026 Excalibur Control Center contributors)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Excalibur Kontrol")]
[assembly: AssemblyVersion("2.3.0.0")]

enum Mode { Performans = 0, Oyun = 1, Ofis = 2 }

struct FanStatus { public int CpuC, GpuC, CpuRpm, GpuRpm; }

// 32 baytlık komut paketi. Ürün yazılımına yalnızca buradaki dört istek gönderilir.
static class Protocol
{
    public const int Length = 32;
    static byte[] Make(byte cmd, byte sub, byte group, uint arg)
    {
        byte[] f = new byte[Length];
        f[0] = 0x00; f[1] = cmd; f[2] = sub; f[3] = group;
        f[4] = (byte)arg; f[5] = (byte)(arg >> 8); f[6] = (byte)(arg >> 16); f[7] = (byte)(arg >> 24);
        return f;
    }
    public static byte[] StatusRequest() { return Make(0xFA, 0, 2, 0); }
    public static byte[] BiosRequest() { return Make(0xFA, 1, 2, 0); }
    // Mod OKUNMAZ: bazı BIOS'larda okuma modu sıfırlayabiliyor. Yalnızca yazılır.
    public static byte[] ModeRequest(Mode m) { return Make(0xFB, 0, 3, (uint)m); }

    // Klavye bölgeleri: sol=5, orta=4, sağ=3. Renk: efekt(4 bit) parlaklık(4 bit) R G B.
    public static readonly uint[] ZoneIds = { 5, 4, 3, 6 };
    public static byte[] LedRequest(int zone, Color c, int effect, int level)
    {
        byte[] f = Make(0xFB, 0, 1, ZoneIds[zone]);
        f[8] = c.B; f[9] = c.G; f[10] = c.R; f[11] = (byte)((effect << 4) | level);
        return f;
    }

    public static bool TryStatus(byte[] f, out FanStatus s)
    {
        s = new FanStatus();
        if (f == null || f.Length < Length || f[0] != 0 || f[1] != 0xFA || f[2] != 0 || f[3] != 2) return false;
        s.CpuC = BitConverter.ToInt32(f, 4); s.GpuC = BitConverter.ToInt32(f, 8);
        s.CpuRpm = BitConverter.ToInt32(f, 12); s.GpuRpm = BitConverter.ToInt32(f, 16);
        return s.CpuC > 0 && s.CpuC < 125 && s.CpuRpm >= 0 && s.CpuRpm < 20000 && s.GpuRpm >= 0 && s.GpuRpm < 20000;
    }
    public static bool TryBios(byte[] f, out int version)
    {
        version = 0;
        if (f == null || f.Length < Length || f[2] != 1 || f[3] != 2) return false;
        version = f[0] | (f[1] << 8);
        return version != 0xFA00; // istek geri yansıdıysa yanıt değildir
    }
}

interface IHardware
{
    string Error { get; }
    bool ReadStatus(out FanStatus s);
    string SetMode(Mode m); // null = başarılı
    string SetLeds(Color[] c, int effect, int level);
}

class WmiHardware : IHardware
{
    readonly object gate = new object();
    string error;
    public string Error { get { return error; } }

    public WmiHardware()
    {
        try
        {
            string model = First("SELECT Manufacturer, Model FROM Win32_ComputerSystem", "Manufacturer") + " " +
                           First("SELECT Manufacturer, Model FROM Win32_ComputerSystem", "Model");
            string board = First("SELECT Product FROM Win32_BaseBoard", "Product").Trim();
            string up = model.ToUpperInvariant();
            if (!up.Contains("CASPER") || !up.Contains("EXCALIBUR G770") || board != "NLAK 001")
            { error = "Bu bilgisayar desteklenmiyor (" + model.Trim() + ", " + board + "). Komut gönderilmeyecek."; return; }
            using (ManagementObject o = Instance())
            {
                byte[] b = o["BufferBytes"] as byte[];
                if (b == null || b.Length != Protocol.Length)
                    error = "Donanım arayüzü beklenen biçimde değil. Komut gönderilmeyecek.";
            }
        }
        catch (Exception e) { error = "Donanım arayüzüne ulaşılamadı: " + e.Message; }
    }

    static string First(string query, string prop)
    {
        using (ManagementObjectSearcher s = new ManagementObjectSearcher(query))
            foreach (ManagementObject o in s.Get()) using (o) return Convert.ToString(o[prop]);
        return "";
    }
    static ManagementObject Instance()
    {
        using (ManagementObjectSearcher s = new ManagementObjectSearcher("root\\WMI", "SELECT * FROM RW_GMWMI"))
            foreach (ManagementObject o in s.Get()) return o;
        throw new InvalidOperationException("RW_GMWMI bulunamadı");
    }
    static void Send(byte[] frame)
    {
        using (ManagementObject o = Instance()) { o["BufferBytes"] = frame; o.Put(); }
    }
    static byte[] Query(byte[] frame)
    {
        Send(frame);
        using (ManagementObject o = Instance()) return o["BufferBytes"] as byte[];
    }

    public bool ReadStatus(out FanStatus s)
    {
        s = new FanStatus();
        if (error != null) return false;
        lock (gate)
        {
            try { return Protocol.TryStatus(Query(Protocol.StatusRequest()), out s); }
            catch (Exception) { return false; }
        }
    }
    public string SetMode(Mode m)
    {
        if (error != null) return error;
        lock (gate)
        {
            try
            {
                int v = 0; bool ok = false;
                // Casper'ın uygulaması aynı tamponu kullanıyor olabilir; birkaç kez dene.
                for (int i = 0; i < 4 && !ok; i++)
                { ok = Protocol.TryBios(Query(Protocol.BiosRequest()), out v); if (!ok) Thread.Sleep(150); }
                if (!ok) return "BIOS sürümü doğrulanamadı, mod yazılmadı.";
                if (v < 0x104) return "Bu BIOS sürümünde mod değiştirme desteklenmiyor.";
                Send(Protocol.ModeRequest(m));
                return null;
            }
            catch (Exception e) { return "Mod yazılamadı: " + e.Message; }
        }
    }
    public string SetLeds(Color[] c, int effect, int level)
    {
        if (error != null) return error;
        lock (gate)
        {
            try
            {
                using (ManagementObject o = Instance())
                {
                    // Üç bölge aynı renkteyse tek komut yeter (bölge 6 = bütün klavye).
                    if (c[0].ToArgb() == c[1].ToArgb() && c[1].ToArgb() == c[2].ToArgb()) { o["BufferBytes"] = Protocol.LedRequest(3, c[0], effect, level); o.Put(); return null; }
                    for (int i = 0; i < 3; i++) { if (i > 0) Thread.Sleep(20); o["BufferBytes"] = Protocol.LedRequest(i, c[i], effect, level); o.Put(); }
                }
                return null;
            }
            catch (Exception e) { return "Klavye ışığı değişmedi: " + e.Message; }
        }
    }
}

class DemoHardware : IHardware
{
    int n;
    public string Error { get { return null; } }
    public bool ReadStatus(out FanStatus s)
    { n++; s = new FanStatus(); s.CpuC = 71 + n % 5; s.CpuRpm = 4000 + n * 7 % 90; s.GpuRpm = 4200; return true; }
    public string SetMode(Mode m) { return null; }
    public string SetLeds(Color[] c, int effect, int level) { return null; }
}

static class Win
{
    public static string Run(string exe, string args, int timeoutMs)
    {
        ProcessStartInfo i = new ProcessStartInfo(exe, args);
        i.UseShellExecute = false; i.CreateNoWindow = true; i.RedirectStandardOutput = true;
        using (Process p = Process.Start(i))
        {
            StringBuilder sb = new StringBuilder();
            p.OutputDataReceived += delegate(object o, DataReceivedEventArgs e) { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.BeginOutputReadLine();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch (Exception) { } throw new TimeoutException(exe); }
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException(Path.GetFileName(exe) + " hata kodu " + p.ExitCode);
            lock (sb) return sb.ToString();
        }
    }
    static string Sys(string f) { return Path.Combine(Environment.SystemDirectory, f); }
    public static string PowerCfg(string args) { return Run(Sys("powercfg.exe"), args, 8000); }

    public static string FindPlan(string list, string name)
    {
        foreach (Match m in Regex.Matches(list, @"([0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})\s+\((.*)\)"))
            if (string.Equals(m.Groups[2].Value.Trim(), name, StringComparison.OrdinalIgnoreCase)) return m.Groups[1].Value;
        return null;
    }
    public static string PlanName(Mode m) { return m == Mode.Performans ? "High performance" : m == Mode.Oyun ? "Gaming" : "Office"; }
    // Modların Windows tarafındaki gerçek farkı. Sıra: prizde, pilde (-1 = dokunma).
    // PERFBOOSTMODE: 0 turbo kapalı, 2 tam turbo. PERFEPP: 0 hız, 100 tasarruf. Sonu 1 olanlar hızlı çekirdekler içindir.
    public struct Tune { public string Name; public int Ac, Dc; public Tune(string n, int a, int d) { Name = n; Ac = a; Dc = d; } }
    public static Tune[] Tunes(Mode m)
    {
        int boost = m == Mode.Ofis ? 0 : 2, epp = m == Mode.Ofis ? 80 : m == Mode.Oyun ? 20 : 0; int dc = m == Mode.Ofis ? 0 : -1, dcEpp = m == Mode.Ofis ? 80 : -1;
        return new Tune[] { new Tune("PERFBOOSTMODE", boost, dc), new Tune("PERFEPP", epp, dcEpp), new Tune("PERFEPP1", epp, dcEpp), new Tune("CPMINCORES", m == Mode.Ofis ? 10 : 100, -1), new Tune("CPMINCORES1", m == Mode.Ofis ? 10 : 100, -1) };
    }
    const string Backup = @"Software\ExcaliburKontrol\PlanYedek";
    static void SaveOriginal(string plan, string name)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Backup))
        {
            string key = plan + "|" + name; if (k.GetValue(key) != null) return;
            MatchCollection v = Regex.Matches(PowerCfg("/qh " + plan + " SUB_PROCESSOR " + name), @"0x([0-9a-fA-F]{8})");
            if (v.Count < 2) throw new InvalidOperationException("okunamadı");
            k.SetValue(key, int.Parse(v[v.Count - 2].Groups[1].Value, NumberStyles.HexNumber) + ";" + int.Parse(v[v.Count - 1].Groups[1].Value, NumberStyles.HexNumber));
        }
    }
    public static string ActivatePlan(Mode m)
    {
        try
        {
            string id = FindPlan(PowerCfg("/list"), PlanName(m));
            if (id == null) return "\"" + PlanName(m) + "\" güç planı yok, yalnızca donanım modu değişti.";
            int bad = 0;
            foreach (Tune t in Tunes(m))
                try
                {
                    SaveOriginal(id, t.Name); // özgün değer saklanmadan hiçbir şey yazılmaz
                    PowerCfg("/setacvalueindex " + id + " SUB_PROCESSOR " + t.Name + " " + t.Ac);
                    if (t.Dc >= 0) PowerCfg("/setdcvalueindex " + id + " SUB_PROCESSOR " + t.Name + " " + t.Dc);
                }
                catch (Exception) { bad++; }
            PowerCfg("/setactive " + id);
            return bad == 0 ? null : bad + " işlemci ayarı uygulanamadı.";
        }
        catch (Exception e) { return "Güç planı değişmedi: " + e.Message; }
    }
    public static void RestorePlans()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Backup))
        {
            if (k == null) return;
            foreach (string key in k.GetValueNames())
                try
                {
                    string[] p = key.Split('|'), v = Convert.ToString(k.GetValue(key)).Split(';');
                    PowerCfg("/setacvalueindex " + p[0] + " SUB_PROCESSOR " + p[1] + " " + v[0]); PowerCfg("/setdcvalueindex " + p[0] + " SUB_PROCESSOR " + p[1] + " " + v[1]);
                }
                catch (Exception) { }
        }
        try { PowerCfg("/setactive SCHEME_CURRENT"); } catch (Exception) { }
    }
    public static string RamModules()
    {
        try
        {
            List<string> l = new List<string>();
            using (ManagementObjectSearcher s = new ManagementObjectSearcher("SELECT Capacity, ConfiguredClockSpeed FROM Win32_PhysicalMemory"))
                foreach (ManagementObject o in s.Get()) using (o) l.Add(Convert.ToInt64(o["Capacity"]) / 1073741824 + " GB " + Convert.ToString(o["ConfiguredClockSpeed"]) + " MHz");
            return RamText(l);
        }
        catch (Exception) { return ""; }
    }
    public static string RamText(List<string> l)
    {
        if (l.Count == 0) return "";
        return "RAM: " + l.Count + " modül (" + string.Join(" + ", l.ToArray()) + ")" + (l.Count == 1 ? ". Tek modül: ikinci bir modül oyunlarda FPS'i artırabilir." : ".");
    }
    // powercfg çıktısının sonunda sırayla prizde ve pilde geçerli değerler vardır.
    public static int AcValue(string output)
    {
        MatchCollection m = Regex.Matches(output, @"0x([0-9a-fA-F]{8})");
        if (m.Count < 2) return -1;
        return int.Parse(m[m.Count - 2].Groups[1].Value, NumberStyles.HexNumber);
    }
    public static int MaxState() { try { return AcValue(PowerCfg("/qh SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX")); } catch (Exception) { return -1; } }
    public static int Boost() { try { return AcValue(PowerCfg("/qh SCHEME_CURRENT SUB_PROCESSOR PERFBOOSTMODE")); } catch (Exception) { return -1; } }
    public static void FixLimits(bool max, bool boost)
    {
        if (max) PowerCfg("/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX 100");
        if (boost) PowerCfg("/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PERFBOOSTMODE 2");
        PowerCfg("/setactive SCHEME_CURRENT");
    }

    // Çekirdeklerin GERÇEK hızı (turbo dahil), MHz.
    public static bool CpuSpeed(out int maxMhz, out int avgMhz, out int load)
    {
        maxMhz = avgMhz = load = 0; long sum = 0; int n = 0;
        try
        {
            using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                "SELECT Name, PercentProcessorPerformance, ProcessorFrequency, PercentProcessorTime FROM Win32_PerfFormattedData_Counters_ProcessorInformation"))
                foreach (ManagementObject o in s.Get()) using (o)
                {
                    string name = Convert.ToString(o["Name"]);
                    if (name == "_Total") { load = Convert.ToInt32(o["PercentProcessorTime"]); continue; }
                    if (name.EndsWith("_Total")) continue;
                    int mhz = (int)(Convert.ToInt64(o["ProcessorFrequency"]) * Convert.ToInt64(o["PercentProcessorPerformance"]) / 100);
                    sum += mhz; n++; if (mhz > maxMhz) maxMhz = mhz;
                }
        }
        catch (Exception) { return false; }
        if (n == 0) return false;
        avgMhz = (int)(sum / n);
        return true;
    }
    public static string Gpu()
    {
        try
        {
            string r = Run(Sys("nvidia-smi.exe"), "--query-gpu=temperature.gpu,clocks.gr,utilization.gpu --format=csv,noheader,nounits", 4000).Trim();
            string[] p = r.Split(','); return p.Length == 3 ? p[0].Trim() + ";" + p[1].Trim() + ";" + p[2].Trim() : ";;";
        }
        catch (Exception) { return ";;"; }
    }
    public static bool Running(string name)
    {
        Process[] ps = Process.GetProcessesByName(name);
        foreach (Process p in ps) p.Dispose();
        return ps.Length > 0;
    }

    public static string Ram()
    {
        try
        {
            using (ManagementObjectSearcher s = new ManagementObjectSearcher("SELECT FreePhysicalMemory, TotalVisibleMemorySize FROM Win32_OperatingSystem"))
                foreach (ManagementObject o in s.Get()) using (o)
                { double t = Convert.ToDouble(o["TotalVisibleMemorySize"]), f = Convert.ToDouble(o["FreePhysicalMemory"]); return "%" + (int)Math.Round((t - f) * 100 / t); }
        }
        catch (Exception) { }
        return "-";
    }
    public static string Disk()
    {
        double t = 0, f = 0;
        foreach (DriveInfo d in DriveInfo.GetDrives()) try { if (d.DriveType == DriveType.Fixed && d.IsReady) { t += d.TotalSize; f += d.TotalFreeSpace; } } catch (IOException) { }
        return t > 0 ? "%" + (int)Math.Round((t - f) * 100 / t) : "-";
    }

    const string Task = "ExcaliburKontrol";
    public static bool AutoStart() { try { Run(Sys("schtasks.exe"), "/query /tn " + Task, 5000); return true; } catch (Exception) { return false; } }
    public static void SetAutoStart(bool on)
    {
        if (!on) { Run(Sys("schtasks.exe"), "/delete /f /tn " + Task, 8000); return; }
        string user = System.Security.SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
        string exe = System.Security.SecurityElement.Escape(Application.ExecutablePath);
        string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
            "<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + user + "</UserId><Delay>PT15S</Delay></LogonTrigger></Triggers>" +
            "<Principals><Principal id=\"Author\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
            "<Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>" +
            "<Actions Context=\"Author\"><Exec><Command>\"" + exe + "\"</Command><Arguments>--tray</Arguments></Exec></Actions></Task>";
        string f = Path.GetTempFileName();
        try { File.WriteAllText(f, xml, Encoding.Unicode); Run(Sys("schtasks.exe"), "/create /f /tn " + Task + " /xml \"" + f + "\"", 8000); }
        finally { File.Delete(f); }
    }
}

// Ölçümleri CSV'ye yazar ve sonunda özet çıkarır.
class Recorder
{
    StreamWriter w; int rows, tempRows; long sumMhz; int minMhz, maxC;
    public bool Active { get { return w != null; } }
    public static string Folder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ExcaliburKontrol"); } }
    public void Start()
    {
        Directory.CreateDirectory(Folder);
        w = new StreamWriter(Path.Combine(Folder, "kayit-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".csv"), false, new UTF8Encoding(true));
        w.AutoFlush = true;
        w.WriteLine("saat;mod;prizde;cpu_en_hizli_mhz;cpu_ortalama_mhz;cpu_yuk;cpu_c;cpu_fan;gpu_fan;gpu_c;gpu_mhz;gpu_yuk");
        rows = tempRows = maxC = 0; sumMhz = 0; minMhz = int.MaxValue;
    }
    public void Add(string mode, bool ac, int max, int avg, int load, bool hasFan, FanStatus s, string gpu)
    {
        rows++; sumMhz += max; if (max < minMhz) minMhz = max;
        if (hasFan) { tempRows++; if (s.CpuC > maxC) maxC = s.CpuC; }
        w.WriteLine(string.Join(";", new string[] { DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), mode, ac ? "evet" : "hayir", max.ToString(), avg.ToString(), load.ToString(),
            hasFan ? s.CpuC.ToString() : "", hasFan ? s.CpuRpm.ToString() : "", hasFan ? s.GpuRpm.ToString() : "", gpu }));
    }
    public string Stop()
    {
        w.Dispose(); w = null;
        if (rows == 0) return "Kayıt boş.";
        return "Son kayıt: CPU ortalama " + Ghz((int)(sumMhz / rows)) + ", en düşük " + Ghz(minMhz) + (tempRows > 0 ? ", en yüksek sıcaklık " + maxC + " °C." : ", sıcaklık okunamadı.");
    }
    public static string Ghz(int mhz) { return (mhz / 1000.0).ToString("0.00", new CultureInfo("tr-TR")) + " GHz"; }
}

// Ofis ve Yüksek Performans'ı olduğu gibi (donanım modu + güç planı) uygulayıp tam yükte karşılaştırır.
class ModeTest
{
    public struct Result { public int Mhz, Fan, MaxC; public bool Hot, Ok; }
    readonly IHardware hw; readonly Action<string> say; volatile bool load; public volatile bool Cancel;
    public ModeTest(IHardware h, Action<string> s) { hw = h; say = s; }
    void Burn() { double x = 1.1; while (load) { for (int i = 0; i < 20000; i++) x = Math.Sqrt(x * 1.0000001 + i); } GC.KeepAlive(x); }
    bool Rest(int seconds, string text) { for (int i = seconds; i > 0; i--) { if (Cancel) return false; say(text + " (" + i + " sn)"); Thread.Sleep(1000); } return !Cancel; }
    Result Measure(Mode m, string name)
    {
        Result r = new Result(); string e = hw.SetMode(m); if (e != null) throw new InvalidOperationException(e); Win.ActivatePlan(m);
        if (!Rest(20, name + ": mod oturuyor")) return r;
        load = true; Thread[] ts = new Thread[Environment.ProcessorCount];
        for (int i = 0; i < ts.Length; i++) { ts[i] = new Thread(Burn); ts[i].IsBackground = true; ts[i].Priority = ThreadPriority.BelowNormal; ts[i].Start(); }
        try
        {
            long mhz = 0, fan = 0; int n = 0, nf = 0; DateTime start = DateTime.UtcNow;
            while (true)
            {
                double t = (DateTime.UtcNow - start).TotalSeconds; if (t >= 60 || Cancel) break;
                say(name + ": işlemci tam yükte ölçülüyor (" + (int)(60 - t) + " sn)");
                int a, b, c; FanStatus s;
                if (Win.CpuSpeed(out a, out b, out c) && t > 30) { mhz += b; n++; }
                if (hw.ReadStatus(out s)) { if (s.CpuC > r.MaxC) r.MaxC = s.CpuC; if (t > 30) { fan += s.CpuRpm; nf++; } if (s.CpuC >= 100) { r.Hot = true; break; } }
                Thread.Sleep(2000);
            }
            if (n > 0) r.Mhz = (int)(mhz / n); if (nf > 0) r.Fan = (int)(fan / nf);
            r.Ok = n > 0 && nf > 0 && !Cancel;
        }
        finally { load = false; foreach (Thread t in ts) t.Join(2000); }
        return r;
    }
    public static string Verdict(Result o, Result p)
    {
        string v = "Ofis: " + Recorder.Ghz(o.Mhz) + ", fan " + o.Fan + ", en çok " + o.MaxC + " °C  |  Yüksek Performans: " + Recorder.Ghz(p.Mhz) + ", fan " + p.Fan + ", en çok " + p.MaxC + " °C. ";
        bool diff = Math.Abs(p.Mhz - o.Mhz) * 20 >= Math.Max(o.Mhz, 1) || Math.Abs(p.Fan - o.Fan) * 10 >= Math.Max(o.Fan, 1);
        if (!diff) return v + (Math.Min(o.MaxC, p.MaxC) >= 93 ? "Fark görünmüyor: iki mod da sıcaklık sınırında." : "Belirgin fark yok.");
        return v + "Modlar fark yaratıyor." + (p.MaxC >= 93 ? " Yüksek Performans'ı sıcaklık sınırlıyor." : "");
    }
    public string Run()
    {
        Result o = Measure(Mode.Ofis, "1/2 Ofis"); if (o.Hot) return "Ofis testinde CPU 100 °C'ye ulaştı, test durduruldu. Önce soğutma: toz temizliği ve termal macun."; if (!o.Ok) return Cancel ? "Test iptal edildi." : "Ofis ölçümü alınamadı.";
        if (!Rest(45, "Soğuma bekleniyor")) return "Test iptal edildi.";
        Result p = Measure(Mode.Performans, "2/2 Yüksek Performans"); if (p.Hot) return "Yüksek Performans testinde CPU 100 °C'ye ulaştı, test durduruldu. Önce soğutma: toz temizliği ve termal macun."; if (!p.Ok) return Cancel ? "Test iptal edildi." : "Yüksek Performans ölçümü alınamadı.";
        return Verdict(o, p);
    }
}

static class Hot
{
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    // null = geçerli. AltGr = Ctrl+Alt olduğu için Ctrl+Alt+harf/rakam Türkçe klavyede karakter yazmayı bozar.
    public static string Check(Keys k)
    {
        Keys c = k & Keys.KeyCode; bool ctrl = (k & Keys.Control) != 0, alt = (k & Keys.Alt) != 0, shift = (k & Keys.Shift) != 0;
        if (c == Keys.None || c == Keys.ControlKey || c == Keys.ShiftKey || c == Keys.Menu || c == Keys.LWin || c == Keys.RWin) return "";
        if ((ctrl ? 1 : 0) + (alt ? 1 : 0) + (shift ? 1 : 0) < 2) return "Ctrl, Alt ve Shift'ten en az ikisini birlikte kullan.";
        bool f = c >= Keys.F1 && c <= Keys.F12;
        if (ctrl && alt && !f) return "Ctrl+Alt ile yalnızca F1-F12 kullanılabilir; diğerleri AltGr ile çakışır.";
        return null;
    }
    public static uint Mods(Keys k) { return ((k & Keys.Alt) != 0 ? 1u : 0) | ((k & Keys.Control) != 0 ? 2u : 0) | ((k & Keys.Shift) != 0 ? 4u : 0) | 0x4000u; }
    public static string Name(Keys k)
    {
        if (k == Keys.None) return "Atanmadı"; string s = "";
        if ((k & Keys.Control) != 0) s += "Ctrl + "; if ((k & Keys.Alt) != 0) s += "Alt + "; if ((k & Keys.Shift) != 0) s += "Shift + ";
        Keys c = k & Keys.KeyCode; string n = c.ToString(); if (c >= Keys.D0 && c <= Keys.D9) n = n.Substring(1); return s + n;
    }
}
class HotBox : TextBox
{
    public Keys Value; public Action<HotBox, Keys> Picked;
    public HotBox() { ReadOnly = true; TextAlign = HorizontalAlignment.Center; BorderStyle = BorderStyle.FixedSingle; }
    protected override bool ProcessCmdKey(ref Message m, Keys k)
    {
        if (k == Keys.Tab || k == (Keys.Shift | Keys.Tab)) return base.ProcessCmdKey(ref m, k);
        if (Picked != null) Picked(this, k == Keys.Delete || k == Keys.Back ? Keys.None : k); return true;
    }
}

// Mod değişince ekranda kısa süre görünen, odağı almayan bildirim.
class Osd : Form
{
    readonly Label l = new Label(); readonly System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
    public Osd()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; BackColor = Color.FromArgb(32, 34, 39); Size = new Size(360, 70);
        l.Dock = DockStyle.Fill; l.TextAlign = ContentAlignment.MiddleCenter; l.ForeColor = Color.White; l.Font = new Font("Segoe UI Semibold", 14F); Controls.Add(l);
        t.Interval = 1500; t.Tick += delegate { t.Stop(); Hide(); };
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams { get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x20 | 0x80 | 0x8; return p; } }
    public void Say(string s) { l.Text = s; Rectangle a = Screen.PrimaryScreen.WorkingArea; Location = new Point(a.Left + (a.Width - Width) / 2, a.Bottom - Height - 60); if (!Visible) Show(); t.Stop(); t.Start(); }
}

// Yazılımla üretilen klavye efektleri: verilen an için üç bölgenin rengini hesaplar.
// Işığa duyarlılık için hiçbir bölge saniyede 3'ten fazla yanıp sönmez; --test bunu bütün efektlerde ölçer.
static class Fx
{
    // Sıra kayıtlı ayarlarda kullanılır: yeni efektler yalnızca sona eklenir.
    public static readonly string[] Names = {
        "Gökkuşağı dalgası", "Turbo RGB", "Polis", "Ateş", "Kalp atışı", "Kara şimşek", "Sıcaklık", "Moda göre",
        "Okyanus", "Kuzey ışıkları", "Lav", "Gün batımı", "Buz", "Zehir", "Galaksi", "Orman", "Şekerleme", "Siberpunk",
        "Matrix", "Yıldırım", "Havai fişek", "Yağmur", "Disko", "Pinpon", "Dolum çubuğu", "Kovalamaca", "Nefesli gökkuşağı", "Deniz feneri",
        "Mum ışığı", "Neon tabela", "Radar", "Alarm", "Trafik ışığı", "Al bayrak", "Sarı-kırmızı", "Sarı-lacivert", "Siyah-beyaz", "Bordo-mavi", "Altın", "CPU yükü" };
    public const int Temp = 6, ByMode = 7, Load = 39;
    public static bool Slow(int fx) { return fx == Temp || fx == ByMode || fx == Load; }
    static double Fr(double x) { return x - Math.Floor(x); }
    static double Clamp(double x) { return x < 0 ? 0 : x > 1 ? 1 : x; }
    static double Wave(double x) { return 0.5 - 0.5 * Math.Cos(x * 2 * Math.PI); }
    static double Hash(int n) { unchecked { uint h = (uint)n * 2654435761u; h ^= h >> 15; h *= 2246822519u; h ^= h >> 13; h *= 3266489917u; h ^= h >> 16; return h / 4294967296.0; } }
    // Yumuşak rastgelelik: saniyede en çok x'in artışı kadar yön değiştirir.
    static double Noise(int seed, double x) { int i = (int)Math.Floor(x); double f = x - i; f = f * f * (3 - 2 * f); return Hash(i * 31 + seed * 7919) * (1 - f) + Hash((i + 1) * 31 + seed * 7919) * f; }
    static Color C(int rgb) { return Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }
    static Color Dimmed(Color c, double v) { v = Clamp(v); return Color.FromArgb((int)(c.R * v), (int)(c.G * v), (int)(c.B * v)); }
    static Color Mix(Color a, Color b, double f) { f = Clamp(f); return Color.FromArgb((int)(a.R + (b.R - a.R) * f), (int)(a.G + (b.G - a.G) * f), (int)(a.B + (b.B - a.B) * f)); }
    static Color Pal(double x, params int[] p) { x = Fr(x) * p.Length; int i = (int)x % p.Length; return Mix(C(p[i]), C(p[(i + 1) % p.Length]), x - Math.Floor(x)); }
    public static Color Hsv(double h, double v) { return Dimmed(Pal(h, 0xFF0000, 0xFFFF00, 0x00FF00, 0x00FFFF, 0x0000FF, 0xFF00FF), v); }
    static Color[] Flow(double x, double step, params int[] p) { return new Color[] { Pal(x, p), Pal(x - step, p), Pal(x - 2 * step, p) }; }
    static Color[] All(Color c) { return new Color[] { c, c, c }; }

    // speed: 0 yavaş, 1 orta, 2 hızlı. t: saniye.
    public static Color[] Frame(int fx, double t, int speed, int cpuC, Mode? mode, int load)
    {
        double k = speed == 0 ? 0.4 : speed == 1 ? 1 : 2, x = t * k; Color[] c = new Color[3];
        switch (fx)
        {
            case 0: for (int i = 0; i < 3; i++) c[i] = Hsv(x * 0.35 - i / 6.0, 1); return c;
            case 1: for (int i = 0; i < 3; i++) c[i] = Hsv(x * 0.9 - i / 3.0, 1); return c;
            case 2: { bool a = Fr(x) < 0.5; c[0] = a ? C(0xFF0000) : Color.Black; c[1] = C(0x141414); c[2] = a ? Color.Black : C(0x0000FF); return c; }
            case 3: for (int i = 0; i < 3; i++) c[i] = Dimmed(Mix(C(0xFF2000), C(0xFF7000), Noise(i + 5, x * 1.2)), 0.5 + 0.5 * Noise(i, x * 1.4)); return c;
            case 4: { double b = Fr(x * 0.8), v = Math.Max(0.12, Math.Max(1 - Math.Abs(b - 0.1) * 9, 0.75 - Math.Abs(b - 0.35) * 7)); return All(Dimmed(C(0xFF001E), v)); }
            case 5: { double at = 1 - Math.Cos(x * 0.6 * 2 * Math.PI); for (int i = 0; i < 3; i++) c[i] = Dimmed(C(0xFF0000), Math.Max(0.08, 1 - Math.Abs(at - i))); return c; }
            case Temp: return All(cpuC <= 0 ? C(0x282828) : Hsv((1 - Clamp((cpuC - 50) / 45.0)) / 3, 1));
            case ByMode: return All(mode == Mode.Performans ? C(0xFF0000) : mode == Mode.Oyun ? C(0x0050FF) : C(0x595959));
            case 8: return Flow(x * 0.25, 0.2, 0x0010A0, 0x0060FF, 0x00E0FF, 0x0060FF);
            case 9: for (int i = 0; i < 3; i++) c[i] = Dimmed(Pal(x * 0.08 + i * 0.22, 0x00FF70, 0x00FFC0, 0x6020FF, 0xC000FF, 0x00FFA0), 0.35 + 0.65 * Noise(i + 9, x * 0.5)); return c;
            case 10: for (int i = 0; i < 3; i++) c[i] = Pal(Noise(i + 14, x * 0.4) * 0.8, 0x600000, 0xFF1000, 0xFF5000, 0xFF9000, 0xC01000); return c;
            case 11: return Flow(x * 0.12, 0.22, 0xFF6000, 0xFF2040, 0xFF0080, 0x7000C0, 0xFF0080, 0xFF2040);
            case 12: for (int i = 0; i < 3; i++) c[i] = Mix(C(0x0060C0), C(0xE0FFFF), Noise(i + 20, x * 0.9)); return c;
            case 13: for (int i = 0; i < 3; i++) c[i] = Dimmed(Mix(C(0x20FF00), C(0xA0FF00), Noise(i + 23, x)), 0.25 + 0.75 * Wave(x * 0.5 - i * 0.12)); return c;
            case 14: for (int i = 0; i < 3; i++) { double s = Noise(i + 26, x * 1.1); c[i] = Mix(Pal(x * 0.06 + i * 0.2, 0x200060, 0x5000C0, 0x0020A0), C(0xE0D0FF), Math.Pow(s, 6)); } return c;
            case 15: for (int i = 0; i < 3; i++) c[i] = Pal(Noise(i + 29, x * 0.4) * 0.75, 0x003000, 0x008010, 0x40C000, 0xA0B000); return c;
            case 16: return Flow(x * 0.2, 0.25, 0xFF60A0, 0x60FFC0, 0x60B0FF, 0xFFD060);
            case 17: return Flow(x * 0.4, 0.33, 0xFF0090, 0x00F0FF, 0x8000FF);
            case 18: for (int i = 0; i < 3; i++) { double p = Fr(x * 0.7 + Hash(i + 50)); c[i] = Dimmed(C(0x00FF30), Math.Max(0.06, 1 - p * 1.3)); } return c;
            case 19: { int n = (int)Math.Floor(x / 3); double p = x - n * 3 - 0.5 - Hash(n + 70) * 1.5; int z = (int)(Hash(n + 90) * 3); double f = p < 0 || p > 0.6 ? 0 : 1 - p / 0.6; for (int i = 0; i < 3; i++) c[i] = Mix(C(0x05051E), C(0xD0E0FF), i == z ? f : f * 0.35); return c; }
            case 20: for (int i = 0; i < 3; i++) { double q = x * 0.6 + i * 0.37; int n = (int)Math.Floor(q); c[i] = Dimmed(Hsv(Hash(n * 3 + i), 1), Math.Pow(1 - Fr(q), 1.6)); } return c;
            case 21: for (int i = 0; i < 3; i++) { double q = x * 0.9 + Hash(i + 40); c[i] = Mix(C(0x000830), C(0x40A0FF), Hash((int)Math.Floor(q) * 3 + i) > 0.35 ? 1 - Fr(q) : 0); } return c;
            case 22: { double q = x * 1.1; int n = (int)Math.Floor(q); double f = Clamp(Fr(q) * 5); for (int i = 0; i < 3; i++) c[i] = Mix(Hsv(Hash(n * 3 - 3 + i), 1), Hsv(Hash(n * 3 + i), 1), f); return c; }
            case 23: { double at = 2 * Math.Abs(2 * Fr(x * 0.6) - 1); for (int i = 0; i < 3; i++) c[i] = Mix(C(0x001060), Color.White, 1 - Math.Abs(at - i) * 1.2); return c; }
            case 24: { double p = Fr(x * 0.3) * 4; for (int i = 0; i < 3; i++) c[i] = Mix(C(0x101010), C(0x00FF60), p > 3.6 ? (4 - p) / 0.4 : p - i); return c; }
            case 25: { double at = Fr(x * 0.6) * 3; int n = (int)Math.Floor(x * 0.6); for (int i = 0; i < 3; i++) { double d = at - i; c[i] = Mix(Hsv(n * 0.17 - 0.17, 0.5), Hsv(n * 0.17, 1), d); } return c; }
            case 26: return All(Hsv(Math.Floor(x * 0.4) * 0.14, 0.05 + 0.95 * Wave(x * 0.4)));
            case 27: { double at = Fr(x * 0.45) * 5 - 1; for (int i = 0; i < 3; i++) c[i] = Mix(C(0x000818), C(0xFFE8A0), 1 - Math.Abs(at - i)); return c; }
            case 28: for (int i = 0; i < 3; i++) c[i] = Dimmed(C(0xFF7A18), 0.55 + 0.45 * Noise(i / 2 + 33, x * 0.9)); return c;
            case 29: { int n = (int)Math.Floor(x * 0.7); double f = Hash(n + 120) > 0.65 ? 0.25 + 0.75 * Math.Abs(2 * Fr(x * 0.7) - 1) : 1; c[0] = C(0xFF0070); c[1] = Dimmed(C(0x00E5FF), f); c[2] = C(0xFF0070); return c; }
            case 30: { double at = Fr(x * 0.5) * 3; for (int i = 0; i < 3; i++) c[i] = Dimmed(C(0x00FF40), Math.Max(0.08, 1 - Fr((at - i) / 3 + 1) * 1.6)); return c; }
            case 31: return All(Dimmed(C(0xFF0000), 0.1 + 0.9 * Wave(x * 0.7)));
            case 32: { double p = Fr(x * 0.15); c[0] = C(p < 0.45 ? 0xFF0000 : 0x1E0000); c[1] = C((p >= 0.4 && p < 0.5) || p >= 0.92 ? 0xFFB000 : 0x1E1400); c[2] = C(p >= 0.5 && p < 0.92 ? 0x00FF20 : 0x001E04); return c; }
            case 33: return Flow(x * 0.25, 0.25, 0xE30A17, 0xE30A17, 0xE30A17, 0xFFFFFF);
            case 34: return Flow(x * 0.3, 0.33, 0xFFB000, 0xE00000);
            case 35: return Flow(x * 0.3, 0.33, 0xFFD800, 0x001A80);
            case 36: return Flow(x * 0.3, 0.33, 0xFFFFFF, 0x080808);
            case 37: return Flow(x * 0.3, 0.33, 0x800018, 0x30A0FF);
            case 38: for (int i = 0; i < 3; i++) c[i] = Mix(C(0xB06000), C(0xFFE070), Math.Pow(Wave(x * 0.35 - i * 0.15), 4)); return c;
            default: { double p = Clamp(load / 100.0) * 3; int[] z = { 0x00FF30, 0xFFB000, 0xFF0000 }; for (int i = 0; i < 3; i++) c[i] = Mix(C(0x101010), C(z[i]), i == 0 ? Math.Max(0.3, p) : p - i); return c; }
        }
    }
    static double Lum(Color c) { return 0.2126 * Math.Pow(c.R / 255.0, 2.2) + 0.7152 * Math.Pow(c.G / 255.0, 2.2) + 0.0722 * Math.Pow(c.B / 255.0, 2.2); }
    // Bir bölgenin herhangi bir 1 saniyedeki en çok yanıp sönme sayısı (parlaklıkta karşıt yönlü iki %10'luk değişim = 1).
    public static double MaxFlashes(int fx, int speed)
    {
        double worst = 0;
        for (int z = 0; z < 3; z++)
        {
            List<double> turns = new List<double>(); double lo = 1, hi = 0; int dir = 0;
            for (int n = 0; n < 6000; n++)
            {
                double t = n * 0.01, l = Lum(Frame(fx, t, speed, 70, Mode.Oyun, 50)[z]); if (l < lo) lo = l; if (l > hi) hi = l;
                if (dir <= 0 && l - lo >= 0.1) { if (dir < 0) turns.Add(t); dir = 1; hi = l; lo = l; } else if (dir >= 0 && hi - l >= 0.1) { if (dir > 0) turns.Add(t); dir = -1; lo = l; hi = l; }
            }
            for (int a = 0; a < turns.Count; a++) { int b = a; while (b < turns.Count && turns[b] < turns[a] + 1) b++; worst = Math.Max(worst, (b - a) / 2.0); }
        }
        return worst;
    }
    public static bool Same(Color[] a, Color[] b) { return a != null && b != null && a[0].ToArgb() == b[0].ToArgb() && a[1].ToArgb() == b[1].ToArgb() && a[2].ToArgb() == b[2].ToArgb(); }
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    public static bool FullscreenGame() { try { int q; return SHQueryUserNotificationState(out q) == 0 && q == 3; } catch (Exception) { return false; } }
}

class KeyboardView : Control
{
    static readonly int[][] Rows = {
        new int[] { 4,4,4,4,4,4,4,4,4,4,4,4,4,4,4,4,4,4 }, new int[] { 4,4,4,4,4,4,4,4,4,4,4,4,4,8,4,4,4 }, new int[] { 6,4,4,4,4,4,4,4,4,4,4,4,4,6,4,4,4 },
        new int[] { 7,4,4,4,4,4,4,4,4,4,4,4,4,5,4,4,4 }, new int[] { 5,4,4,4,4,4,4,4,4,4,4,4,7,4,4,4,4 }, new int[] { 5,4,4,5,24,5,4,4,5,4,4,4,4 } };
    public Color[] Colors = new Color[3], Live; public int Selected; public bool On = true; public int Level = 2; public Action<int> Picked;
    public KeyboardView() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); Cursor = Cursors.Hand; }
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics; g.Clear(Color.FromArgb(20, 21, 24)); float rh = (Height - 6) / 6f;
        for (int r = 0; r < 6; r++)
        {
            float total = 0; foreach (int w in Rows[r]) total += w; float x = 3, u = (Width - 6) / total;
            foreach (int w in Rows[r])
            {
                float kw = w * u; int z = Math.Min(2, (int)((x + kw / 2) * 3 / Width)); double d = !On || Level == 0 ? 0.12 : Level == 1 ? 0.6 : 1; Color c = Live != null ? Live[z] : Colors[z];
                using (SolidBrush b = new SolidBrush(Color.FromArgb((int)(c.R * d) / 2 + 26, (int)(c.G * d) / 2 + 26, (int)(c.B * d) / 2 + 26))) g.FillRectangle(b, x + 1.5f, 3 + r * rh + 1.5f, kw - 3, rh - 3);
                using (Pen p = new Pen(z == Selected ? Color.White : Color.FromArgb(60, 63, 72))) g.DrawRectangle(p, x + 1.5f, 3 + r * rh + 1.5f, kw - 3, rh - 3);
                x += kw;
            }
        }
    }
    protected override void OnMouseDown(MouseEventArgs e) { if (Picked != null) Picked(Math.Max(0, Math.Min(2, e.X * 3 / Math.Max(1, Width)))); }
}

class MainForm : Form
{
    static readonly Color Bg = Color.FromArgb(20, 21, 24), Card = Color.FromArgb(32, 34, 39), Ink = Color.FromArgb(236, 237, 240), Dim = Color.FromArgb(160, 164, 173), Accent = Color.FromArgb(255, 122, 26);
    static readonly string[] Zones = { "Sol", "Orta", "Sağ" }, Effects = { "Sabit", "Nefes", "Renk döngüsü", "Dinamik", "Kapalı" };
    static readonly int[] EffectCodes = { 1, 3, 6, 7, 0 };
    static readonly string[] HotNames = { "Ofis modu", "Oyun modu", "Yüksek Performans modu", "Sıradaki mod", "Klavye ışığını aç / kapat", "Sıradaki egzotik efekt" };
    readonly IHardware hw; readonly bool demo; bool startHidden, exiting, told, busy, loading = true; volatile bool visible = true, wantRecord;
    readonly Panel[] pages = new Panel[4]; readonly Button[] nav = new Button[4]; Control target;
    readonly Dictionary<Mode, Button> modeButtons = new Dictionary<Mode, Button>();
    readonly Label state, limit, last, ramInfo, ledState, hotState; readonly Label[] v = new Label[10]; readonly Button fix, killCasper, record, test, open; readonly CheckBox auto, keep;
    readonly KeyboardView kb = new KeyboardView(); readonly Button[] zoneButtons = new Button[4], effectButtons = new Button[5], levelButtons = new Button[2]; int zone, effect = 0, level = 2; bool ledOn = true, ledSaved;
    readonly Button[] fxButtons = new Button[Fx.Names.Length], speedButtons = new Button[3]; readonly object ledGate = new object(); readonly AutoResetEvent fxWake = new AutoResetEvent(false); volatile int fx = -1, fxSpeed = 1; volatile bool fxOn = true, fxForce, fxMix; readonly KeyboardView kb2 = new KeyboardView(); readonly CheckBox mix; readonly Button fxStop; readonly Label fxState;
    readonly HotBox[] boxes = new HotBox[6]; readonly NotifyIcon tray; readonly Osd osd = new Osd(); readonly Recorder recorder = new Recorder(); readonly AutoResetEvent wake = new AutoResetEvent(false);
    Mode? mode; PowerLineStatus line; ModeTest running; int maxState = -1, boost = -1;

    public MainForm(IHardware hardware, bool isDemo, bool hidden, int page)
    {
        hw = hardware; demo = isDemo; startHidden = hidden; visible = !hidden;
        SuspendLayout(); AutoScaleDimensions = new SizeF(96F, 96F); AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Excalibur Kontrol" + (demo ? " (DEMO - sahte veriler)" : ""); ClientSize = new Size(880, 540); BackColor = Bg; ForeColor = Ink; Font = new Font("Segoe UI", 10F);
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen; Icon = SystemIcons.Application;
        string[] titles = { "Sistem", "Klavye ışığı", "Egzotik", "Kısayollar" };
        for (int i = 0; i < 4; i++)
        {
            int n = i; target = this; nav[i] = MakeButton(titles[i], 12, 16 + i * 52, 136, 44); nav[i].FlatAppearance.BorderSize = 0; nav[i].Click += delegate { Go(n); };
            pages[i] = new Panel(); pages[i].SetBounds(160, 0, 720, 540); pages[i].BackColor = Bg; pages[i].Visible = false; Controls.Add(pages[i]);
        }
        // Sistem
        target = pages[0];
        AddMode(Mode.Ofis, "Ofis", 16); AddMode(Mode.Oyun, "Oyun", 248); AddMode(Mode.Performans, "Yüksek Performans", 480);
        state = Add("", 16, 74, 688, 40, 9.5F, Dim);
        string[] cards = { "CPU gerçek hızı", "CPU sıcaklığı", "CPU yükü", "CPU fanı", "RAM", "GPU hızı", "GPU sıcaklığı", "GPU yükü", "GPU fanı", "Diskler" };
        for (int i = 0; i < 10; i++) v[i] = AddCard(cards[i], 16 + i % 5 * 139, 120 + i / 5 * 86);
        limit = Add("İşlemci sınırı denetleniyor...", 16, 302, 520, 24, 9.5F, Dim); fix = MakeButton("Sınırı kaldır", 564, 296, 140, 34); fix.Visible = false; fix.Click += delegate { FixLimits(); };
        auto = Check("Windows açılınca başlat", 16, 334); keep = Check("Uyku ve priz değişiminden sonra ayarları yeniden uygula", 16, 362);
        killCasper = MakeButton("Casper uygulamasını kapat", 504, 346, 200, 34); killCasper.Visible = false; killCasper.Click += delegate { CloseCasper(); };
        test = MakeButton("Modları test et (yaklaşık 4 dk)", 16, 402, 256, 38); test.Click += delegate { Test(); };
        record = MakeButton("Kaydı başlat", 284, 402, 200, 38); record.Click += delegate { wantRecord = !wantRecord; record.Text = wantRecord ? "Kaydı durdur" : "Kaydı başlat"; wake.Set(); };
        open = MakeButton("Kayıt klasörünü aç", 504, 402, 200, 38); open.Click += delegate { OpenFolder(); };
        last = Add("Test, işlemciyi iki modda tam yükte çalıştırıp hız ve fanı karşılaştırır. Prizde ve başka program açık değilken yap.", 16, 446, 688, 48, 9.5F, Dim); ramInfo = Add("", 16, 500, 688, 30, 9.5F, Dim);
        // Klavye
        target = pages[1];
        kb.SetBounds(16, 16, 688, 200); kb.Picked = SelectZone; pages[1].Controls.Add(kb);
        for (int i = 0; i < 4; i++) { int n = i; zoneButtons[i] = MakeButton(i < 3 ? Zones[i] : "Hepsi", 16 + i * 174, 228, 166, 36); zoneButtons[i].Click += delegate { SelectZone(n); }; }
        Add("Renk", 16, 282, 90, 24, 10F, Dim);
        int[] sw = { 0xFF0000, 0xFF6A00, 0xFFD000, 0x00FF00, 0x00FFD0, 0x0060FF, 0x8000FF, 0xFF00A0, 0xFFFFFF };
        for (int i = 0; i < sw.Length; i++) { Color c = Color.FromArgb(255, Color.FromArgb(sw[i])); Button b = MakeButton("", 110 + i * 46, 276, 38, 34); b.BackColor = c; b.AccessibleName = "#" + sw[i].ToString("X6"); b.Click += delegate { SetColor(c); }; }
        Button more = MakeButton("Başka renk...", 564, 276, 140, 34); more.Click += delegate { using (ColorDialog d = new ColorDialog()) { d.FullOpen = true; d.Color = kb.Colors[Math.Min(zone, 2)]; if (d.ShowDialog(this) == DialogResult.OK) SetColor(d.Color); } };
        Add("Efekt", 16, 330, 90, 24, 10F, Dim);
        for (int i = 0; i < 5; i++) { int n = i; effectButtons[i] = MakeButton(Effects[i], 110 + i * 120, 324, 112, 34); effectButtons[i].Click += delegate { if (EffectCodes[n] == 0) ledOn = false; else { effect = n; ledOn = true; } SendLed(); }; }
        Add("Parlaklık", 16, 374, 90, 24, 10F, Dim);
        for (int i = 0; i < 2; i++) { int n = i; levelButtons[i] = MakeButton(i == 0 ? "Düşük" : "Yüksek", 110 + i * 120, 368, 112, 34); levelButtons[i].Click += delegate { level = n + 1; ledOn = true; if (fx >= 0) { Save("parlaklik", level); fxOn = true; fxForce = true; PaintLed(); fxWake.Set(); } else SendLed(); }; }
        Button exo = MakeButton("Egzotik efektler (" + Fx.Names.Length + " tane)", 110, 414, 232, 38); exo.Click += delegate { Go(2); };
        ledState = Add("Klavyen üç bölgeli: sol, orta, sağ. Donanım tek tek tuş rengini desteklemiyor.", 16, 470, 688, 40, 9.5F, Dim);
        // Egzotik
        target = pages[2];
        kb2.SetBounds(16, 12, 688, 112); kb2.Colors = kb.Colors; kb2.Selected = -1; kb2.Cursor = Cursors.Default; pages[2].Controls.Add(kb2);
        Add("Hız", 16, 142, 40, 24, 10F, Dim); string[] sp = { "Yavaş", "Orta", "Hızlı" };
        for (int i = 0; i < 3; i++) { int n = i; speedButtons[i] = MakeButton(sp[i], 60 + i * 84, 136, 78, 32); speedButtons[i].Click += delegate { fxSpeed = n; Save("fxhiz", n); PaintLed(); }; }
        mix = Check("Karışık: 30 saniyede bir değiştir", 336, 139); mix.Width = 250;
        fxStop = MakeButton("Durdur", 604, 136, 100, 32); fxStop.Click += delegate { SendLed(); fxState.Text = "Sabit renge dönüldü."; };
        for (int i = 0; i < Fx.Names.Length; i++) { int n = i; Button b = fxButtons[i] = MakeButton(Fx.Names[i], 16 + i % 5 * 139, 178 + i / 5 * 38, 132, 33); b.Font = new Font("Segoe UI", 9F); b.Click += delegate { StartFx(n); }; }
        fxState = Add("Hareketli efektler tam ekran oyunda kendiliğinden durur.", 16, 488, 688, 40, 9.5F, Dim);
        // Kısayollar
        target = pages[3];
        Add("Kutuya tıkla ve yeni tuş birleşimine bas. Silmek için Delete.", 16, 18, 688, 24, 9.5F, Dim);
        for (int i = 0; i < 6; i++)
        {
            Add(HotNames[i], 16, 64 + i * 48, 260, 26, 10.5F, Ink); int n = i; HotBox b = new HotBox(); boxes[i] = b; b.SetBounds(290, 60 + i * 48, 260, 30); b.BackColor = Card; b.ForeColor = Ink; b.Font = new Font("Segoe UI", 11F);
            b.Picked = PickHot; b.Enter += delegate { Unhook(); b.BackColor = Color.FromArgb(56, 60, 70); }; b.Leave += delegate { b.BackColor = Card; Hook(); }; pages[3].Controls.Add(b);
        }
        hotState = Add("", 16, 358, 688, 60, 9.5F, Dim);

        ContextMenuStrip menu = new ContextMenuStrip(); menu.Items.Add("Aç", null, delegate { ShowMe(); });
        foreach (Mode m in new Mode[] { Mode.Ofis, Mode.Oyun, Mode.Performans }) { Mode x = m; menu.Items.Add(Nice(m), null, delegate { Apply(x, true); }); }
        menu.Items.Add("Klavye ışığını aç / kapat", null, delegate { ToggleLed(); }); menu.Items.Add("Çıkış", null, delegate { exiting = true; Close(); });
        tray = new NotifyIcon(); tray.Icon = SystemIcons.Application; tray.Text = "Excalibur Kontrol"; tray.ContextMenuStrip = menu; tray.Visible = true; tray.DoubleClick += delegate { ShowMe(); };
        ResumeLayout(false);

        keep.Checked = Setting("keep", 1) == 1; auto.Checked = !demo && Win.AutoStart();
        auto.CheckedChanged += delegate { if (loading) return; try { Win.SetAutoStart(auto.Checked); } catch (Exception e) { state.Text = "Açılış ayarı değişmedi: " + e.Message; loading = true; auto.Checked = !auto.Checked; loading = false; } };
        keep.CheckedChanged += delegate { Save("keep", keep.Checked ? 1 : 0); };
        int[] def = { 0xFF0000, 0x00FF00, 0x0000FF }; for (int i = 0; i < 3; i++) kb.Colors[i] = Color.FromArgb(255, Color.FromArgb(Setting("renk" + i, def[i]) & 0xFFFFFF));
        effect = Math.Max(0, Math.Min(3, Setting("efekt", 0))); level = Math.Max(1, Math.Min(2, Setting("parlaklik", 2))); ledOn = Setting("isik", 1) == 1; ledSaved = Setting("led", 0) == 1;
        int[] hk = { (int)Keys.F1, (int)Keys.F2, (int)Keys.F3, (int)Keys.F6, (int)Keys.F4, (int)Keys.F7 };
        for (int i = 0; i < 6; i++) { Keys k = (Keys)Setting("tus" + i, hk[i] | (int)(Keys.Control | Keys.Shift)); boxes[i].Value = k == Keys.None || Hot.Check(k) == null ? k : Keys.None; boxes[i].Text = Hot.Name(boxes[i].Value); }
        fx = Math.Max(-1, Math.Min(Fx.Names.Length - 1, Setting("fx", -1))); fxSpeed = Math.Max(0, Math.Min(2, Setting("fxhiz", 1))); fxOn = ledOn; if (demo && page == 2) fx = 17; fxMix = mix.Checked = Setting("fxkarisik", 0) == 1; mix.CheckedChanged += delegate { fxMix = mix.Checked; Save("fxkarisik", fxMix ? 1 : 0); if (fxMix && fx < 0) StartFx(0); };
        SelectZone(3); PaintLed(); Go(page);
        int saved = Setting("mode", demo ? 0 : -1); if (saved >= 0 && saved <= 2) mode = (Mode)saved; PaintModes();
        if (hw.Error != null) { state.Text = ledState.Text = hw.Error; foreach (Button b in modeButtons.Values) b.Enabled = false; test.Enabled = false; } else state.Text = "Bir mod seç. Mod hem donanıma hem Windows güç planına uygulanır.";
        line = demo ? PowerLineStatus.Online : SystemInformation.PowerStatus.PowerLineStatus;
        loading = false; IntPtr force = Handle; Hook(); SystemEvents.PowerModeChanged += OnPower;
        if (!demo) Reapply(); CheckLimits();
        if (demo) ramInfo.Text = Win.RamText(new List<string>(new string[] { "16 GB 3200 MHz" })); else ThreadPool.QueueUserWorkItem(delegate { string q = Win.RamModules(); Ui(delegate { ramInfo.Text = q; }); });
        Thread t = new Thread(Loop); t.IsBackground = true; t.Start();
        Thread t2 = new Thread(FxLoop); t2.IsBackground = true; t2.Start();
    }

    static string Nice(Mode m) { return m == Mode.Performans ? "Yüksek Performans" : m == Mode.Oyun ? "Oyun" : "Ofis"; }
    Label Add(string t, int x, int y, int w, int h, float size, Color c) { Label l = new Label(); l.Text = t; l.SetBounds(x, y, w, h); l.Font = new Font("Segoe UI", size); l.ForeColor = c; target.Controls.Add(l); return l; }
    Label AddCard(string title, int x, int y)
    {
        Panel p = new Panel(); p.SetBounds(x, y, 131, 78); p.BackColor = Card; Label a = new Label(); a.Text = title; a.SetBounds(9, 9, 120, 20); a.Font = new Font("Segoe UI", 9F); a.ForeColor = Dim;
        Label b = new Label(); b.Text = "-"; b.SetBounds(7, 34, 123, 34); b.Font = new Font("Segoe UI Semibold", 13F); b.ForeColor = Ink; p.Controls.Add(a); p.Controls.Add(b); target.Controls.Add(p); return b;
    }
    Button MakeButton(string t, int x, int y, int w, int h) { Button b = new Button(); b.Text = t; b.SetBounds(x, y, w, h); b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderColor = Color.FromArgb(70, 74, 84); b.BackColor = Card; b.ForeColor = Ink; b.Font = new Font("Segoe UI", 9.5F); target.Controls.Add(b); return b; }
    void AddMode(Mode m, string t, int x) { Button b = MakeButton(t, x, 16, 224, 50); b.Font = new Font("Segoe UI Semibold", 11F); b.Click += delegate { Apply(m, false); }; modeButtons[m] = b; }
    CheckBox Check(string t, int x, int y) { CheckBox c = new CheckBox(); c.Text = t; c.SetBounds(x, y, 470, 26); c.Font = new Font("Segoe UI", 9.5F); target.Controls.Add(c); return c; }
    static void Mark(Button b, bool on) { b.BackColor = on ? Accent : Card; b.ForeColor = on ? Color.Black : Ink; }
    void Go(int n) { for (int i = 0; i < 4; i++) { pages[i].Visible = i == n; Mark(nav[i], i == n); } }

    const string Key = @"Software\ExcaliburKontrol";
    int Setting(string n, int d) { if (demo) return d; using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Key)) { if (k == null) return d; object o = k.GetValue(n); return o is int ? (int)o : d; } }
    void Save(string n, int x) { if (demo) return; using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Key)) k.SetValue(n, x, RegistryValueKind.DWord); }
    void Ui(MethodInvoker a) { try { if (!IsDisposed) BeginInvoke(a); } catch (InvalidOperationException) { } }

    void Busy(bool b) { busy = b; foreach (Button x in modeButtons.Values) x.Enabled = !b; }
    void Apply(Mode m, bool notify)
    {
        if (busy || hw.Error != null) return; Busy(true); state.Text = Nice(m) + " uygulanıyor...";
        ThreadPool.QueueUserWorkItem(delegate
        {
            string e = hw.SetMode(m), p = e == null && !demo ? Win.ActivatePlan(m) : null;
            Ui(delegate
            {
                Busy(false); if (e != null) { state.Text = e; if (notify) osd.Say("Mod değişmedi"); return; }
                mode = m; Save("mode", (int)m); PaintModes(); state.Text = Nice(m) + " komutu gönderildi (" + DateTime.Now.ToString("HH:mm") + "). " + (p ?? ""); if (notify) osd.Say(Nice(m)); CheckLimits();
            });
        });
    }
    void PaintModes() { foreach (KeyValuePair<Mode, Button> k in modeButtons) Mark(k.Value, mode.HasValue && k.Key == mode.Value); }
    void Reapply() { if (mode.HasValue) Apply(mode.Value, false); if (fx >= 0 && ledOn) { fxForce = true; fxWake.Set(); } else if (ledSaved) SendStatic(); }
    void OnPower(object o, PowerModeChangedEventArgs e)
    {
        Ui(delegate
        {
            PowerLineStatus now = SystemInformation.PowerStatus.PowerLineStatus; bool changed = now != line; line = now;
            if (!keep.Checked || (e.Mode != PowerModes.Resume && !changed)) return;
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer(); t.Interval = 4000; t.Tick += delegate { t.Dispose(); Reapply(); }; t.Start();
        });
    }

    void SelectZone(int z) { zone = z; kb.Selected = z == 3 ? -1 : z; for (int i = 0; i < 4; i++) Mark(zoneButtons[i], i == z); kb.Invalidate(); }
    void SetColor(Color c) { for (int i = 0; i < 3; i++) if (zone == 3 || zone == i) kb.Colors[i] = c; ledOn = true; SendLed(); }
    void PaintLed() { bool f = fx >= 0 && ledOn; for (int i = 0; i < 5; i++) Mark(effectButtons[i], ledOn ? i == effect && !f : i == 4); for (int i = 0; i < 2; i++) Mark(levelButtons[i], ledOn && level == i + 1); for (int i = 0; i < fxButtons.Length; i++) Mark(fxButtons[i], f && i == fx); for (int i = 0; i < 3; i++) Mark(speedButtons[i], f && !Fx.Slow(fx) && i == fxSpeed); kb.On = kb2.On = ledOn; kb.Level = kb2.Level = level; kb.Invalidate(); kb2.Invalidate(); }
    void StartFx(int n) { fx = n; ledOn = true; fxOn = true; fxForce = true; Save("fx", n); Save("isik", 1); PaintLed(); fxState.Text = Fx.Names[n] + " çalışıyor."; fxWake.Set(); }
    void ToggleLed() { ledOn = !ledOn; fxOn = ledOn; if (fx >= 0 && ledOn) { Save("isik", 1); fxForce = true; PaintLed(); fxWake.Set(); } else SendStatic(); osd.Say(ledOn ? "Klavye ışığı açık" : "Klavye ışığı kapalı"); }
    void SendLed() { fx = -1; Save("fx", -1); SendStatic(); }
    void SendStatic()
    {
        fxOn = ledOn; kb.Live = kb2.Live = null; PaintLed(); if (hw.Error != null) return;
        Color[] c = (Color[])kb.Colors.Clone(); int code = ledOn ? EffectCodes[effect] : 0, lv = ledOn ? level : 0;
        ledSaved = true; Save("led", 1); for (int i = 0; i < 3; i++) Save("renk" + i, c[i].ToArgb() & 0xFFFFFF); Save("efekt", effect); Save("parlaklik", level); Save("isik", ledOn ? 1 : 0);
        ThreadPool.QueueUserWorkItem(delegate { string e; lock (ledGate) e = hw.SetLeds(c, code, lv); Ui(delegate { ledState.Text = e ?? "Klavyeye gönderildi. Işık değişmediyse bana söyle."; }); });
    }

    void Hook()
    {
        if (demo) return; string bad = "";
        for (int i = 0; i < 6; i++) { Hot.UnregisterHotKey(Handle, i + 1); Keys k = boxes[i].Value; if (k != Keys.None && !Hot.RegisterHotKey(Handle, i + 1, Hot.Mods(k), (uint)(k & Keys.KeyCode))) bad += (bad == "" ? "" : ", ") + Hot.Name(k); }
        hotState.Text = bad == "" ? "Kısayollar uygulama arka plandayken de çalışır." : "Başka bir program kullandığı için çalışmıyor: " + bad; hotState.ForeColor = bad == "" ? Dim : Accent;
    }
    void Unhook() { if (!demo) for (int i = 0; i < 6; i++) Hot.UnregisterHotKey(Handle, i + 1); }
    void PickHot(HotBox b, Keys k)
    {
        if (k != Keys.None) { string e = Hot.Check(k); if (e != null) { if (e != "") hotState.Text = e; return; } foreach (HotBox o in boxes) if (o != b && o.Value == k) { hotState.Text = "Bu birleşim zaten başka bir işe atanmış."; return; } }
        b.Value = k; b.Text = Hot.Name(k); Save("tus" + Array.IndexOf(boxes, b), (int)k); hotState.Text = "Kaydedildi: " + Hot.Name(k) + ". Etkinleşmesi için başka bir yere tıkla."; nav[3].Focus();
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312)
        {
            switch (m.WParam.ToInt32())
            { case 1: Apply(Mode.Ofis, true); break; case 2: Apply(Mode.Oyun, true); break; case 3: Apply(Mode.Performans, true); break; case 4: Apply(Next(mode), true); break; case 5: ToggleLed(); break; case 6: { int n = (fx + 1) % Fx.Names.Length; StartFx(n); osd.Say(Fx.Names[n]); break; } }
        }
        base.WndProc(ref m);
    }
    public static Mode Next(Mode? m) { return m == Mode.Ofis ? Mode.Oyun : m == Mode.Oyun ? Mode.Performans : Mode.Ofis; }

    void CheckLimits() { if (demo) { ShowLimits(100, 2); return; } ThreadPool.QueueUserWorkItem(delegate { int a = Win.MaxState(), b = Win.Boost(); Ui(delegate { ShowLimits(a, b); }); }); }
    void ShowLimits(int a, int b)
    {
        maxState = a; boost = b; bool badMax = a >= 0 && a < 100, quiet = mode == Mode.Ofis && b == 0, bad = badMax || (b == 0 && !quiet); fix.Visible = bad; limit.ForeColor = bad ? Accent : Dim;
        limit.Text = badMax ? "Güç planı işlemciyi prizde %" + a + " ile sınırlıyor." : quiet ? "Sessiz Ofis: turbo bilerek kapalı, işlemci serin kalsın diye." : b == 0 ? "Güç planında turbo kapalı." : a < 0 ? "İşlemci sınırı okunamadı." : "Windows işlemciyi kısmıyor (%100)" + (b < 0 ? "." : ", turbo açık.");
    }
    void FixLimits() { try { Win.FixLimits(maxState >= 0 && maxState < 100, boost == 0 && mode != Mode.Ofis); } catch (Exception e) { state.Text = "Sınır kaldırılamadı: " + e.Message; } CheckLimits(); }
    void CloseCasper()
    {
        foreach (Process p in Process.GetProcessesByName("ControlCenter")) using (p)
            try { if (p.MainModule.FileName.IndexOf("Casper Excalibur", StringComparison.OrdinalIgnoreCase) >= 0) p.Kill(); } catch (Exception e) { state.Text = "Kapatılamadı: " + e.Message; }
        wake.Set();
    }
    void OpenFolder() { try { Directory.CreateDirectory(Recorder.Folder); Process.Start("explorer.exe", "\"" + Recorder.Folder + "\""); } catch (Exception e) { state.Text = e.Message; } }
    void Test()
    {
        if (running != null) { running.Cancel = true; return; } if (busy || demo) return;
        if (SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online) { last.Text = "Önce adaptörü tak."; return; }
        Mode back = mode ?? Mode.Performans; Busy(true); test.Text = "Testi iptal et";
        ModeTest mt = running = new ModeTest(hw, delegate(string s) { Ui(delegate { last.Text = s; }); });
        ThreadPool.QueueUserWorkItem(delegate
        {
            string r; try { r = mt.Run(); } catch (Exception e) { r = "Test yapılamadı: " + e.Message; }
            try { Directory.CreateDirectory(Recorder.Folder); File.AppendAllText(Path.Combine(Recorder.Folder, "mod-testi.txt"), DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "  " + r + "\r\n", Encoding.UTF8); } catch (Exception) { }
            Ui(delegate { running = null; test.Text = "Modları test et (yaklaşık 4 dk)"; last.Text = r; Busy(false); Apply(back, false); });
        });
    }

    void FxLoop()
    {
        Random rnd = new Random(); int load = 0; double mixAt = 0; Stopwatch clock = Stopwatch.StartNew(), work = new Stopwatch(); Color[] sent = null; int cpu = 0, slowHits = 0, frames = 0; double tempAt = -100, rateAt = 0; bool paused = false;
        while (true)
        {
            int f = fx; if (f < 0 || !fxOn || hw.Error != null) { sent = null; fxWake.WaitOne(1000); continue; }
            try
            {
                double t = clock.Elapsed.TotalSeconds; bool slow = Fx.Slow(f);
                if (!slow && !demo && Fx.FullscreenGame())
                {
                    // Oyunda sürekli donanım komutu göndermemek için sabit renge geç.
                    if (!paused) { paused = true; Color[] st = (Color[])kb.Colors.Clone(); lock (ledGate) if (fx == f && fxOn) hw.SetLeds(st, 1, level); }
                    sent = null; fxWake.WaitOne(3000); continue;
                }
                paused = false;
                if (f == Fx.Temp && t - tempAt > 5) { FanStatus s; if (hw.ReadStatus(out s)) cpu = s.CpuC; tempAt = t; }
                if (f == Fx.Load) { int a1, a2, ld = 45; if (demo || Win.CpuSpeed(out a1, out a2, out ld)) load = ld; }
                if (!fxMix) mixAt = t; else if (t - mixAt >= 30) { mixAt = t; int n; do n = rnd.Next(Fx.Names.Length); while (n == f || Fx.Slow(n)); if (fx == f) { fx = n; Ui(PaintLed); } continue; }
                Color[] c = Fx.Frame(f, t, fxSpeed, cpu, mode, load); if (fxForce) { sent = null; fxForce = false; }
                string e = null; work.Restart();
                if (!Fx.Same(c, sent)) { lock (ledGate) if (fx == f && fxOn) { e = hw.SetLeds(c, 1, level); sent = c; frames++; } }
                long ms = work.ElapsedMilliseconds;
                if (ms > 1500) slowHits++; else if (ms < 500) slowHits = 0;
                if (e != null || slowHits >= 2)
                { fx = -1; string m = e ?? "Klavye yavaş yanıt verdiği için efekt durduruldu."; Ui(delegate { SendLed(); fxState.Text = m; }); continue; }
                string rate = null; if (t - rateAt >= 3) { if (!slow) rate = Fx.Names[f] + " çalışıyor, saniyede " + Math.Round(frames / (t - rateAt), 1) + " renk değişimi."; frames = 0; rateAt = t; }
                if (visible) Ui(delegate { if (fx == f) { kb.Live = kb2.Live = c; kb.Invalidate(); kb2.Invalidate(); if (rate != null) fxState.Text = rate; } });
                fxWake.WaitOne(slow ? 1000 : (int)Math.Max(30, 100 - ms));
            }
            catch (Exception x) { string m = x.Message; fx = -1; Ui(delegate { SendLed(); fxState.Text = "Efekt durdu: " + m; }); }
        }
    }

    void Loop()
    {
        int tick = 0, fails = 0; FanStatus s = new FanStatus(); bool has = false; string gpu = ";;";
        while (true)
        {
            try
            {
                if (wantRecord && !recorder.Active) recorder.Start();
                string done = !wantRecord && recorder.Active ? recorder.Stop() : null; bool on = recorder.Active;
                if (visible || on || done != null)
                {
                    bool ac = demo || SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
                    // Donanım sorgusu kısa duraksama yaratabilir; kayıt sırasında (oyunda) 10 saniyede bire iner.
                    if (!on || tick % 5 == 0) { FanStatus n; if (hw.ReadStatus(out n)) { s = n; has = true; fails = 0; } else if (++fails >= 3) has = false; }
                    if (tick % 5 == 0) gpu = demo ? "52;1545;3" : ac || on ? Win.Gpu() : ";;"; // pilde ekran kartını uyandırma
                    int max = 4180, avg = 3650, ld = 34; bool ok = demo || Win.CpuSpeed(out max, out avg, out ld);
                    Mode? mm = mode; if (on && ok) recorder.Add(mm.HasValue ? mm.Value.ToString() : "", ac, max, avg, ld, has, s, gpu);
                    string ram = demo ? "%58" : Win.Ram(), disk = demo ? "%94" : Win.Disk(); bool casper = Win.Running("ControlCenter"), h = has; FanStatus c = s; string[] g = gpu.Split(';');
                    Ui(delegate
                    {
                        v[0].Text = ok ? Recorder.Ghz(max) : "-"; v[1].Text = h ? c.CpuC + " °C" : "-"; v[1].ForeColor = h && c.CpuC >= 95 ? Accent : Ink; v[2].Text = ok ? "%" + ld : "-"; v[3].Text = h ? c.CpuRpm + " RPM" : "-"; v[4].Text = ram;
                        int gm; v[5].Text = int.TryParse(g[1], out gm) ? Recorder.Ghz(gm) : "-"; v[6].Text = g[0] == "" ? "-" : g[0] + " °C"; v[7].Text = g[2] == "" ? "-" : "%" + g[2]; v[8].Text = h ? c.GpuRpm + " RPM" : "-"; v[9].Text = disk;
                        killCasper.Visible = casper; if (done != null) last.Text = done; else if (on && running == null) last.Text = "Kaydediliyor...";
                    });
                }
            }
            catch (Exception e) { string m = e.Message; Ui(delegate { last.Text = "Ölçüm hatası: " + m; }); }
            tick++; wake.WaitOne(visible || recorder.Active ? 2000 : 30000);
        }
    }

    void ShowMe() { startHidden = false; visible = true; Show(); WindowState = FormWindowState.Normal; Activate(); wake.Set(); }
    protected override void SetVisibleCore(bool x) { base.SetVisibleCore(startHidden ? false : x); }
    protected override void OnResize(EventArgs e) { base.OnResize(e); if (!startHidden) visible = WindowState != FormWindowState.Minimized; if (visible) wake.Set(); }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        { e.Cancel = true; visible = false; Hide(); if (!told) { told = true; tray.ShowBalloonTip(4000, "Excalibur Kontrol", "Sağ altta çalışmaya devam ediyor. Kapatmak için simgeye sağ tıkla > Çıkış.", ToolTipIcon.Info); } return; }
        if (running != null) running.Cancel = true; Unhook();
        if (fx >= 0 && fxOn && !demo) { fxOn = false; lock (ledGate) hw.SetLeds(kb.Colors, 1, level); } SystemEvents.PowerModeChanged -= OnPower; tray.Visible = false; tray.Dispose(); base.OnFormClosing(e); Application.Exit();
    }
}

static class Program
{
    static void Assert(bool ok, string what) { Console.WriteLine((ok ? "OK    " : "HATA  ") + what); if (!ok) Environment.ExitCode = 1; }
    static void Tests()
    {
        Assert(BitConverter.ToString(Protocol.StatusRequest()).StartsWith("00-FA-00-02-00") && Protocol.StatusRequest().Length == 32, "durum isteği");
        Assert(BitConverter.ToString(Protocol.ModeRequest(Mode.Performans)).StartsWith("00-FB-00-03-00-00"), "performans=0");
        Assert(BitConverter.ToString(Protocol.ModeRequest(Mode.Oyun)).StartsWith("00-FB-00-03-01-00"), "oyun=1");
        Assert(BitConverter.ToString(Protocol.ModeRequest(Mode.Ofis)).StartsWith("00-FB-00-03-02-00"), "ofis=2");
        Assert(BitConverter.ToString(Protocol.LedRequest(0, Color.FromArgb(255, 0, 0), 1, 2)).StartsWith("00-FB-00-01-05-00-00-00-00-00-FF-12-00"), "sol kirmizi sabit");
        Assert(BitConverter.ToString(Protocol.LedRequest(2, Color.FromArgb(0x12, 0x34, 0x56), 7, 1)).StartsWith("00-FB-00-01-03-00-00-00-56-34-12-71-00"), "sag dinamik");
        Assert(Hot.Check(Keys.Control | Keys.Shift | Keys.F1) == null && Hot.Check(Keys.Control | Keys.Alt | Keys.D1) != null && Hot.Check(Keys.Control | Keys.C) != null && Hot.Check(Keys.Control | Keys.ControlKey) == "", "kisayol kurallari");
        Assert(Hot.Mods(Keys.Control | Keys.Shift | Keys.F1) == 0x4006, "kisayol kodu");
        Assert(MainForm.Next(null) == Mode.Ofis && MainForm.Next(Mode.Ofis) == Mode.Oyun && MainForm.Next(Mode.Oyun) == Mode.Performans && MainForm.Next(Mode.Performans) == Mode.Ofis, "siradaki mod");
        Assert(Fx.Names.Length == 40, "40 efekt");
        for (int f = 0; f < Fx.Names.Length; f++)
        {
            double m = 0; bool moves = false; Color[] first = Fx.Frame(f, 0.3, 1, 70, Mode.Oyun, 50); for (int sp = 0; sp < 3; sp++) m = Math.Max(m, Fx.MaxFlashes(f, sp));
            for (int q = 0; q < 300; q++) if (!Fx.Same(first, Fx.Frame(f, q * 0.05, 1, 70, Mode.Oyun, 50))) moves = true;
            Assert(m <= 3 && moves != Fx.Slow(f), "efekt " + f + " en cok " + m + " yanip sonme/sn");
        }
        Assert(Fx.Frame(Fx.Temp, 0, 1, 95, null, 0)[0].ToArgb() == Color.FromArgb(255, 0, 0).ToArgb() && Fx.Frame(Fx.Temp, 0, 1, 45, null, 0)[0].G == 255, "sicaklik renkleri");
        Assert(Fx.Frame(Fx.Load, 0, 1, 0, null, 100)[2].R == 255 && Fx.Frame(Fx.Load, 0, 1, 0, null, 5)[2].R == 16, "yuk cubugu");
        Assert(BitConverter.ToString(Protocol.LedRequest(3, Color.Red, 1, 2)).StartsWith("00-FB-00-01-06"), "tum klavye");
        ModeTest.Result x = new ModeTest.Result(), y = new ModeTest.Result(); x.Mhz = 2500; x.Fan = 4000; y.Mhz = 3200; y.Fan = 4100; Assert(ModeTest.Verdict(x, y).Contains("fark yarat"), "test: fark var"); y.Mhz = 2550; Assert(ModeTest.Verdict(x, y).Contains("fark yok"), "test: fark yok"); x.MaxC = 96; y.MaxC = 97; Assert(ModeTest.Verdict(x, y).Contains("sicaklik".Replace("i", "ı").Replace("sı", "sı")), "test: sicaklik siniri");
        Assert(Win.Tunes(Mode.Ofis)[0].Ac == 0 && Win.Tunes(Mode.Ofis)[0].Dc == 0 && Win.Tunes(Mode.Performans)[0].Ac == 2 && Win.Tunes(Mode.Performans)[0].Dc == -1, "mod ayarlari");
        Assert(Win.RamText(new List<string>(new string[] { "16 GB 3200 MHz" })).Contains("Tek") && !Win.RamText(new List<string>(new string[] { "8 GB", "8 GB" })).Contains("Tek"), "ram metni");
        byte[] r = new byte[32]; byte[] h = { 0, 0xFA, 0, 2, 0x2B, 0, 0, 0, 0, 0, 0, 0, 0x79, 9, 0, 0, 0x1C, 0x0A, 0, 0 }; h.CopyTo(r, 0);
        FanStatus s; Assert(Protocol.TryStatus(r, out s) && s.CpuC == 43 && s.CpuRpm == 2425 && s.GpuRpm == 2588, "gerçek G770 yanıtı çözülüyor");
        Assert(!Protocol.TryStatus(Protocol.StatusRequest(), out s), "yansıyan istek reddediliyor");
        r[1] = 0xFB; Assert(!Protocol.TryStatus(r, out s), "başka komutun yanıtı reddediliyor");
        int v; Assert(!Protocol.TryBios(Protocol.BiosRequest(), out v), "yansıyan BIOS isteği reddediliyor");
        byte[] b = new byte[32]; b[0] = 0x0D; b[1] = 1; b[2] = 1; b[3] = 2; Assert(Protocol.TryBios(b, out v) && v == 0x10D, "BIOS sürümü");
        string list = "Güç Düzeni GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Dengeli)\r\nGüç Düzeni GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (High performance) *\r\nGüç Düzeni GUID: 11111111-2222-3333-4444-555555555555  (Office)\r\n";
        Assert(Win.FindPlan(list, "High performance") == "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "güç planı bulunuyor");
        Assert(Win.FindPlan(list, "Gaming") == null, "olmayan plan");
        Assert(Win.AcValue("En az: 0x00000000\r\nEn çok: 0x00000064\r\nArtış: 0x00000001\r\nAC: 0x00000063\r\nDC: 0x00000050\r\n") == 99, "prizdeki sınır");
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (Array.IndexOf(args, "--test") >= 0) { Tests(); return; }
        if (Array.IndexOf(args, "--planlari-geri-al") >= 0) { Win.RestorePlans(); return; }
        bool demo = Array.IndexOf(args, "--demo") >= 0, first;
        using (Mutex m = new Mutex(true, "Local\\ExcaliburKontrol", out first))
        {
            if (!first) { MessageBox.Show("Excalibur Kontrol zaten açık. Sağ alttaki simgelere bak.", "Excalibur Kontrol"); return; }
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            MainForm f = new MainForm(demo ? (IHardware)new DemoHardware() : new WmiHardware(), demo, Array.IndexOf(args, "--tray") >= 0, Array.IndexOf(args, "--p1") >= 0 ? 1 : Array.IndexOf(args, "--p2") >= 0 ? 2 : Array.IndexOf(args, "--p3") >= 0 ? 3 : 0);
            Application.Run(f);
        }
    }
}
