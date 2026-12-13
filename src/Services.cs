using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Nexus
{
    // ------------------------------------------------------------- Bilder

    public static class ImageLoader
    {
        static readonly Dictionary<string, ImageSource> cache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Lädt ein Bild threadsicher (eingefroren), verkleinert auf decodeWidth.</summary>
        public static ImageSource Load(string path, int decodeWidth)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            var key = path + "|" + decodeWidth;
            lock (cache)
            {
                ImageSource hit;
                if (cache.TryGetValue(key, out hit)) return hit;
            }

            ImageSource result = null;
            try
            {
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext == ".ico" || ext == ".exe") result = LoadIcon(path);
                else
                {
                    var bmp = new BitmapImage();
                    using (var fs = File.OpenRead(path))
                    {
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = fs;
                        if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
                        bmp.EndInit();
                    }
                    bmp.Freeze();
                    result = bmp;
                }
            }
            catch { result = null; }

            lock (cache) cache[key] = result;
            return result;
        }

        static ImageSource LoadIcon(string path)
        {
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                using (var ico = System.Drawing.Icon.ExtractAssociatedIcon(path))
                using (var bmp = ico.ToBitmap())
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    ms.Position = 0;
                    var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    var f = dec.Frames[0];
                    f.Freeze();
                    return f;
                }
            }
            using (var fs = File.OpenRead(path))
            {
                var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var best = dec.Frames.OrderByDescending(fr => fr.PixelWidth).ThenByDescending(fr => fr.Format.BitsPerPixel).First();
                best.Freeze();
                return best;
            }
        }
    }

    // ------------------------------------------------------- Laufende Spiele

    public static class ProcessMonitor
    {
        /// <summary>Gibt die IDs aller Spiele zurück, deren Prozess gerade läuft.</summary>
        public static HashSet<string> RunningGameIds(IList<Game> games)
        {
            var running = new HashSet<string>();
            var procs = new List<KeyValuePair<string, string>>(); // name, path
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name, ExecutablePath FROM Win32_Process"))
                using (var res = s.Get())
                {
                    foreach (ManagementObject mo in res)
                    {
                        using (mo)
                        {
                            var name = Path.GetFileNameWithoutExtension((mo["Name"] as string) ?? "");
                            procs.Add(new KeyValuePair<string, string>(name, mo["ExecutablePath"] as string));
                        }
                    }
                }
            }
            catch { return running; }

            foreach (var g in games)
            {
                var prefix = (g.InstallPath ?? "").TrimEnd('\\') + "\\";
                foreach (var p in procs)
                {
                    bool byPath = prefix.Length > 3 && p.Value != null && p.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                    bool byName = g.ProcessNames != null && g.ProcessNames.Any(n => n.Equals(p.Key, StringComparison.OrdinalIgnoreCase));
                    if (byPath || byName) { running.Add(g.Id); break; }
                }
            }
            return running;
        }
    }

    // ---------------------------------------------------------- Systeminfo

    public class SystemSnapshot
    {
        public string GpuName = "Unbekannt", GpuVram = "", DriverVersion = "–", DriverDateText = "–";
        public int DriverAgeDays = -1;
        public bool IsNvidia, IsAmd;
        public string CpuName = "Unbekannt", CpuDetail = "";
        public string RamTotal = "–", RamDetail = "";
        public double RamPercent;
        public string OsName = "Windows", OsDetail = "";
        public string VanguardState = "Nicht installiert", VanguardDetail = "";
        public bool VanguardOk;
        public List<DriveInfo> Drives = new List<DriveInfo>();
    }

    public static class SystemInfo
    {
        public static SystemSnapshot Read()
        {
            var s = new SystemSnapshot();
            try { ReadGpu(s); } catch { }
            try
            {
                foreach (var mo in Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor"))
                {
                    s.CpuName = Regex.Replace(((string)mo["Name"] ?? "").Trim(), @"\s+", " ");
                    s.CpuDetail = mo["NumberOfCores"] + " Kerne · " + mo["NumberOfLogicalProcessors"] + " Threads · " +
                                  (Convert.ToDouble(mo["MaxClockSpeed"]) / 1000.0).ToString("N1", Game.De) + " GHz";
                    break;
                }
            }
            catch { }
            try
            {
                foreach (var mo in Query("SELECT Caption, BuildNumber, TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem"))
                {
                    s.OsName = ((string)mo["Caption"] ?? "Windows").Replace("Microsoft ", "");
                    s.OsDetail = "Build " + mo["BuildNumber"] + " · " + (Environment.Is64BitOperatingSystem ? "64-Bit" : "32-Bit");
                    double totalKb = Convert.ToDouble(mo["TotalVisibleMemorySize"]);
                    double freeKb = Convert.ToDouble(mo["FreePhysicalMemory"]);
                    double totalGb = Math.Round(totalKb / 1048576.0);
                    s.RamTotal = totalGb.ToString("N0", Game.De) + " GB";
                    s.RamPercent = totalKb > 0 ? (totalKb - freeKb) / totalKb : 0;
                    s.RamDetail = ((totalKb - freeKb) / 1048576.0).ToString("N1", Game.De) + " GB belegt · " +
                                  (freeKb / 1048576.0).ToString("N1", Game.De) + " GB frei";
                    break;
                }
            }
            catch { }
            try { ReadVanguard(s); } catch { }
            try { s.Drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).ToList(); } catch { }
            return s;
        }

        static void ReadGpu(SystemSnapshot s)
        {
            // Werte sofort auslesen: die WMI-Objekte sind nach dem Durchlauf nicht mehr gültig.
            string[] best = null;
            foreach (var mo in Query("SELECT Name, DriverVersion, DriverDate, AdapterCompatibility FROM Win32_VideoController"))
            {
                var row = new[] { (string)mo["Name"] ?? "", (string)mo["DriverVersion"] ?? "", (string)mo["DriverDate"], (string)mo["AdapterCompatibility"] ?? "" };
                bool discrete = Regex.IsMatch(row[3] + " " + row[0], "NVIDIA|AMD|Advanced Micro|Radeon", RegexOptions.IgnoreCase);
                if (best == null || discrete) best = row;
                if (discrete) break;
            }
            if (best == null) return;

            s.GpuName = best[0].Trim().Length > 0 ? best[0].Trim() : "Unbekannt";
            var compat = best[3] + " " + s.GpuName;
            s.IsNvidia = compat.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0;
            s.IsAmd = Regex.IsMatch(compat, "AMD|Advanced Micro|Radeon", RegexOptions.IgnoreCase);

            var raw = best[1];
            s.DriverVersion = s.IsNvidia ? NvidiaVersion(raw) : raw;

            var dd = best[2];
            if (!string.IsNullOrEmpty(dd))
            {
                var date = ManagementDateTimeConverter.ToDateTime(dd).Date;
                s.DriverDateText = date.ToString("d. MMMM yyyy", Game.De);
                s.DriverAgeDays = Math.Max(0, (DateTime.Today - date).Days);
            }

            long vram = ReadVram(s.GpuName);
            if (vram > 0) s.GpuVram = Math.Round(vram / 1073741824.0).ToString("N0", Game.De) + " GB VRAM";
        }

        /// <summary>Windows zeigt NVIDIA-Treiber als 32.0.16.2101 an – daraus wird 621.01.</summary>
        public static string NvidiaVersion(string raw)
        {
            var parts = raw.Split('.');
            if (parts.Length < 4) return raw;
            var digits = (parts[2] + parts[3].PadLeft(4, '0'));
            if (digits.Length < 5) return raw;
            digits = digits.Substring(digits.Length - 5);
            return digits.Substring(0, 3) + "." + digits.Substring(3);
        }

        static long ReadVram(string gpuName)
        {
            const string cls = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(cls))
                {
                    if (k == null) return 0;
                    foreach (var n in k.GetSubKeyNames())
                    {
                        if (!Regex.IsMatch(n, @"^\d{4}$")) continue;
                        using (var s = k.OpenSubKey(n))
                        {
                            if (s == null) continue;
                            var desc = s.GetValue("DriverDesc") as string;
                            if (desc == null || !desc.Equals(gpuName, StringComparison.OrdinalIgnoreCase)) continue;
                            var v = s.GetValue("HardwareInformation.qwMemorySize");
                            if (v is long) return (long)v;
                            if (v is byte[] && ((byte[])v).Length >= 8) return BitConverter.ToInt64((byte[])v, 0);
                            if (v != null) { long l; if (long.TryParse(v.ToString(), out l)) return l; }
                        }
                    }
                }
            }
            catch { }
            return 0;
        }

        static void ReadVanguard(SystemSnapshot s)
        {
            string vgk = null, vgc = null;
            foreach (var mo in Query("SELECT Name, State FROM Win32_SystemDriver WHERE Name='vgk'")) vgk = (string)mo["State"];
            foreach (var mo in Query("SELECT Name, State FROM Win32_Service WHERE Name='vgc'")) vgc = (string)mo["State"];
            if (vgk == null && vgc == null) return;

            s.VanguardOk = vgk == "Running";
            s.VanguardState = s.VanguardOk ? "Aktiv" : "Installiert";
            s.VanguardDetail = s.VanguardOk
                ? "Anti-Cheat läuft – VALORANT ist startklar"
                : "Kernel-Treiber nicht geladen – ggf. PC neu starten";
        }

        static IEnumerable<ManagementBaseObject> Query(string wql)
        {
            using (var s = new ManagementObjectSearcher(wql))
            using (var res = s.Get())
                foreach (var mo in res) yield return mo;
        }
    }

    // ------------------------------------------------------------- Aktionen

    public static class Actions
    {
        public static void Shell(string target, string args = null)
        {
            var psi = new ProcessStartInfo(target) { UseShellExecute = true };
            if (args != null) psi.Arguments = args;
            Process.Start(psi);
        }

        public static void Launch(Game g)
        {
            switch (g.Platform)
            {
                case Platform.Riot:
                    Shell(g.RiotClientPath, "--launch-product=" + g.RiotProduct + " --launch-patchline=" + g.RiotPatchline);
                    break;
                case Platform.Steam:
                    Shell("steam://rungameid/" + g.SteamAppId);
                    break;
                case Platform.Epic:
                    Shell(g.EpicLaunchUri);
                    break;
            }
        }

        public static void OpenPlatform(Game g)
        {
            switch (g.Platform)
            {
                case Platform.Riot: Shell(g.RiotClientPath); break;
                case Platform.Steam: Shell("steam://nav/games/details/" + g.SteamAppId); break;
                case Platform.Epic: Shell("com.epicgames.launcher://store/library"); break;
            }
        }

        public static void OpenFolder(Game g)
        {
            if (Directory.Exists(g.InstallPath)) Shell("explorer.exe", "\"" + g.InstallPath + "\"");
        }

        public static void Uninstall(Game g)
        {
            switch (g.Platform)
            {
                case Platform.Riot:
                    var m = Regex.Match(g.UninstallCommand ?? "", "^\\s*\"([^\"]+)\"\\s*(.*)$");
                    if (m.Success) Shell(m.Groups[1].Value, m.Groups[2].Value);
                    else Shell("ms-settings:appsfeatures");
                    break;
                case Platform.Steam:
                    Shell("steam://uninstall/" + g.SteamAppId);
                    break;
                case Platform.Epic:
                    Shell("com.epicgames.launcher://store/library");
                    break;
            }
        }

        public static void CheckDriverUpdates(SystemSnapshot s)
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (s != null && s.IsNvidia)
            {
                var app = Path.Combine(pf, @"NVIDIA Corporation\NVIDIA App\CEF\NVIDIA App.exe");
                if (File.Exists(app)) { Shell(app); return; }
                Shell("https://www.nvidia.com/de-de/drivers/");
            }
            else if (s != null && s.IsAmd) Shell("https://www.amd.com/de/support/download/drivers.html");
            else Shell("ms-settings:windowsupdate");
        }
    }
}
