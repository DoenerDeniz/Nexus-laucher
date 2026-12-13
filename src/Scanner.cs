using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace Nexus
{
    /// <summary>Findet installierte Spiele von Riot, Steam und Epic.</summary>
    public static class Scanner
    {
        public static List<Game> ScanAll()
        {
            var list = new List<Game>();
            try { list.AddRange(ScanRiot()); } catch { }
            try { list.AddRange(ScanSteam()); } catch { }
            try { list.AddRange(ScanEpic()); } catch { }
            return list;
        }

        // ------------------------------------------------------------------ Riot

        class RiotInfo
        {
            public string Title, Accent;
            public string[] Procs, LogDirs;
            public RiotInfo(string title, string accent, string[] procs, string[] logDirs)
            {
                Title = title; Accent = accent; Procs = procs; LogDirs = logDirs;
            }
        }

        static RiotInfo RiotMeta(string product)
        {
            switch (product.ToLowerInvariant())
            {
                case "valorant":
                    return new RiotInfo("VALORANT", "#FF4655",
                        new[] { "VALORANT-Win64-Shipping", "VALORANT" },
                        new[] { @"%LOCALAPPDATA%\VALORANT\Saved\Logs" });
                case "league_of_legends":
                    return new RiotInfo("League of Legends", "#C8AA6E",
                        new[] { "League of Legends", "LeagueClient", "LeagueClientUx" },
                        new[] { @"{install}\Logs\GameLogs", @"{install}\Logs\LeagueClient Logs" });
                case "teamfighttactics":
                    return new RiotInfo("Teamfight Tactics", "#8E6CEF",
                        new[] { "Teamfight Tactics", "TFT" },
                        new[] { @"{install}\Logs" });
                case "bacon":
                    return new RiotInfo("Legends of Runeterra", "#2C9DD1", new[] { "LoR" }, new string[0]);
                case "lion":
                    return new RiotInfo("2XKO", "#E94E3C", new string[0], new string[0]);
                default:
                    return new RiotInfo(product, "#D13639", new string[0], new string[0]);
            }
        }

        static string RiotDataDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Riot Games"); }
        }

        public static string FindRiotClient(string fallbackFromUninstall)
        {
            try
            {
                var json = File.ReadAllText(Path.Combine(RiotDataDir, "RiotClientInstalls.json"));
                foreach (var key in new[] { "rc_default", "rc_live" })
                {
                    var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]+)\"");
                    if (m.Success)
                    {
                        var p = m.Groups[1].Value.Replace('/', '\\');
                        if (File.Exists(p)) return p;
                    }
                }
            }
            catch { }
            if (!string.IsNullOrEmpty(fallbackFromUninstall) && File.Exists(fallbackFromUninstall)) return fallbackFromUninstall;
            var def = @"C:\Riot Games\Riot Client\RiotClientServices.exe";
            return File.Exists(def) ? def : fallbackFromUninstall;
        }

        static IEnumerable<Game> ScanRiot()
        {
            foreach (var e in UninstallEntries())
            {
                string us = Get(e, "UninstallString");
                if (us == null) continue;
                var m = Regex.Match(us, @"--uninstall-product=""?([^\s""]+)");
                if (!m.Success) continue;
                string product = m.Groups[1].Value;
                if (product.Equals("Riot_Client", StringComparison.OrdinalIgnoreCase)) continue;

                string patch = Regex.Match(us, @"--uninstall-patchline=""?([^\s""]*)").Groups[1].Value;
                if (string.IsNullOrEmpty(patch)) patch = "live";

                string install = (Get(e, "InstallLocation") ?? "").Replace('/', '\\').TrimEnd('\\');
                if (install.Length == 0 || !Directory.Exists(install)) continue;

                var meta = RiotMeta(product);
                var exeFromUninstall = Regex.Match(us, "^\"([^\"]+)\"").Groups[1].Value;

                var g = new Game
                {
                    Platform = Platform.Riot,
                    Id = "riot:" + product + ":" + patch,
                    Title = Get(e, "DisplayName") ?? meta.Title,
                    InstallPath = install,
                    AccentHex = meta.Accent,
                    ProcessNames = meta.Procs,
                    RiotProduct = product,
                    RiotPatchline = patch,
                    RiotClientPath = FindRiotClient(exeFromUninstall),
                    UninstallCommand = us,
                };
                if (g.Title.Trim().Length == 0) g.Title = meta.Title;

                var metaDir = Path.Combine(RiotDataDir, "Metadata", product + "." + patch);
                var ico = Path.Combine(metaDir, product + "." + patch + ".ico");
                if (File.Exists(ico)) g.IconPath = ico;

                try
                {
                    var status = File.ReadAllText(Path.Combine(metaDir, product + "." + patch + ".update-status.json"));
                    g.UpdateAvailable = Regex.IsMatch(status, "\"update(Available|Required)\"\\s*:\\s*true");
                }
                catch { }

                g.LastPlayed = NewestWrite(meta.LogDirs.Select(d =>
                    Environment.ExpandEnvironmentVariables(d.Replace("{install}", install))));

                // Bei Riot gibt es keine lokalen Cover-Bilder; das Spiel-Icon dient als Logo.
                yield return g;
            }
        }

        static DateTime? NewestWrite(IEnumerable<string> dirs)
        {
            DateTime? best = null;
            foreach (var d in dirs)
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    foreach (var f in new DirectoryInfo(d).EnumerateFiles("*", SearchOption.TopDirectoryOnly))
                        if (!best.HasValue || f.LastWriteTimeUtc > best.Value) best = f.LastWriteTimeUtc;
                    foreach (var sub in new DirectoryInfo(d).EnumerateDirectories())
                        if (!best.HasValue || sub.LastWriteTimeUtc > best.Value) best = sub.LastWriteTimeUtc;
                }
                catch { }
            }
            return best;
        }

        // ----------------------------------------------------------------- Steam

        public static string SteamRoot()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    var p = k == null ? null : k.GetValue("SteamPath") as string;
                    if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return Path.GetFullPath(p.Replace('/', '\\'));
                }
            }
            catch { }
            var def = @"C:\Program Files (x86)\Steam";
            return Directory.Exists(def) ? def : null;
        }

        static IEnumerable<Game> ScanSteam()
        {
            var root = SteamRoot();
            if (root == null) yield break;

            var libs = new List<string> { root };
            try
            {
                var vdf = File.ReadAllText(Path.Combine(root, @"steamapps\libraryfolders.vdf"), Encoding.UTF8);
                foreach (Match m in Regex.Matches(vdf, "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch { }

            var seen = new HashSet<string>();
            var cache = Path.Combine(root, @"appcache\librarycache");

            foreach (var lib in libs.Select(l => l.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var apps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                string[] manifests;
                try { manifests = Directory.GetFiles(apps, "appmanifest_*.acf"); } catch { continue; }

                foreach (var acf in manifests)
                {
                    Dictionary<string, string> kv;
                    try { kv = ParseAcf(File.ReadAllText(acf, Encoding.UTF8)); } catch { continue; }

                    string id = Get(kv, "appid"), name = Get(kv, "name"), dir = Get(kv, "installdir");
                    if (id == null || name == null || dir == null || !seen.Add(id)) continue;
                    if (id == "228980" || name.IndexOf("Redistributable", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                    var install = Path.Combine(apps, "common", dir);
                    if (!Directory.Exists(install)) continue;

                    int flags; int.TryParse(Get(kv, "StateFlags") ?? "4", out flags);
                    long size; long.TryParse(Get(kv, "SizeOnDisk") ?? "-1", out size);
                    long played; long.TryParse(Get(kv, "LastPlayed") ?? "0", out played);

                    var g = new Game
                    {
                        Platform = Platform.Steam,
                        Id = "steam:" + id,
                        SteamAppId = id,
                        Title = CleanTitle(name),
                        InstallPath = install,
                        AccentHex = "#2A475E",
                        ProcessNames = new string[0],
                    };
                    g.SizeBytes = size > 0 ? size : -1;
                    g.UpdateAvailable = (flags & 2) != 0;
                    if (played > 0) g.LastPlayed = DateTimeOffset.FromUnixTimeSeconds(played).UtcDateTime;

                    var appCache = Path.Combine(cache, id);
                    g.CoverPath = FindSteamImage(cache, appCache, id, "library_600x900.jpg", "library_capsule.jpg");
                    g.HeroPath = FindSteamImage(cache, appCache, id, "library_hero.jpg", "library_header.jpg", "header.jpg");
                    g.LogoPath = FindSteamImage(cache, appCache, id, "logo.png");
                    yield return g;
                }
            }
        }

        static string FindSteamImage(string cache, string appCache, string id, params string[] names)
        {
            foreach (var n in names)
            {
                try
                {
                    var flat = Path.Combine(cache, id + "_" + n);
                    if (File.Exists(flat)) return flat;
                    if (!Directory.Exists(appCache)) continue;
                    var direct = Path.Combine(appCache, n);
                    if (File.Exists(direct)) return direct;
                    var hit = Directory.GetFiles(appCache, n, SearchOption.AllDirectories).FirstOrDefault();
                    if (hit != null) return hit;
                }
                catch { }
            }
            return null;
        }

        static Dictionary<string, string> ParseAcf(string text)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in Regex.Matches(text, "\"([^\"]+)\"[ \\t]+\"((?:[^\"\\\\]|\\\\.)*)\""))
                if (!d.ContainsKey(m.Groups[1].Value))
                    d[m.Groups[1].Value] = m.Groups[2].Value.Replace("\\\\", "\\").Replace("\\\"", "\"");
            return d;
        }

        static string CleanTitle(string s)
        {
            return s.Replace("™", "").Replace("®", "").Trim();
        }

        // ------------------------------------------------------------------ Epic

        static IEnumerable<Game> ScanEpic()
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                @"Epic\EpicGamesLauncher\Data\Manifests");
            if (!Directory.Exists(dir)) yield break;
            var js = new JavaScriptSerializer();

            foreach (var item in Directory.GetFiles(dir, "*.item"))
            {
                Dictionary<string, object> o;
                try { o = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(item)); } catch { continue; }

                object inc;
                if (o.TryGetValue("bIsIncompleteInstall", out inc) && inc is bool && (bool)inc) continue;
                string name = S(o, "DisplayName"), loc = S(o, "InstallLocation"), app = S(o, "AppName");
                if (name == null || loc == null || app == null || !Directory.Exists(loc)) continue;

                long size = -1;
                object sz;
                if (o.TryGetValue("InstallSize", out sz) && sz != null) long.TryParse(sz.ToString(), out size);

                var g = new Game
                {
                    Platform = Platform.Epic,
                    Id = "epic:" + app,
                    Title = CleanTitle(name),
                    InstallPath = loc,
                    AccentHex = "#3A3F4B",
                    ProcessNames = new string[0],
                    EpicLaunchUri = "com.epicgames.launcher://apps/" + S(o, "CatalogNamespace") + "%3A" +
                                    S(o, "CatalogItemId") + "%3A" + app + "?action=launch&silent=true",
                };
                g.SizeBytes = size;
                var exe = S(o, "LaunchExecutable");
                if (exe != null && File.Exists(Path.Combine(loc, exe))) g.IconPath = Path.Combine(loc, exe);
                yield return g;
            }
        }

        static string S(Dictionary<string, object> o, string key)
        {
            object v;
            return o.TryGetValue(key, out v) && v != null ? v.ToString() : null;
        }

        // --------------------------------------------------------------- Helfer

        static IEnumerable<Dictionary<string, string>> UninstallEntries()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    var found = new List<Dictionary<string, string>>();
                    try
                    {
                        using (var b = RegistryKey.OpenBaseKey(hive, view))
                        using (var k = b.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"))
                        {
                            if (k == null) continue;
                            foreach (var n in k.GetSubKeyNames())
                            {
                                using (var s = k.OpenSubKey(n))
                                {
                                    if (s == null) continue;
                                    var d = new Dictionary<string, string>();
                                    foreach (var v in new[] { "DisplayName", "UninstallString", "InstallLocation", "Publisher" })
                                        d[v] = s.GetValue(v) as string;
                                    if (seen.Add((d["DisplayName"] ?? "") + "|" + (d["UninstallString"] ?? n)))
                                        found.Add(d);
                                }
                            }
                        }
                    }
                    catch { }
                    foreach (var d in found) yield return d;
                }
        }

        static string Get(Dictionary<string, string> d, string key)
        {
            string v;
            return d.TryGetValue(key, out v) && !string.IsNullOrEmpty(v) ? v : null;
        }

        public static long DirectorySize(string path)
        {
            // Manuell rekursiv, damit ein gesperrter Ordner nicht die ganze Zählung abbricht.
            long total = 0;
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(path));
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                try
                {
                    foreach (var f in dir.EnumerateFiles()) total += f.Length;
                    foreach (var d in dir.EnumerateDirectories())
                        if ((d.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(d);
                }
                catch { }
            }
            return total;
        }
    }
}
