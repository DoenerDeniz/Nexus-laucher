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
    public class Collection
    {
        public string Name { get; set; }
        public List<string> GameIds { get; set; }
        public Collection() { GameIds = new List<string>(); }
    }

    public class Settings
    {
        public bool Autostart { get; set; }
        public bool CloseToTray { get; set; }
        public bool DynamicColors { get; set; }
        public bool Controller { get; set; }
        public bool ShowDemos { get; set; }
        public bool DiscordEnabled { get; set; }
        public string DiscordAppId { get; set; }
        public bool TrayHintShown { get; set; }

        public Settings()
        {
            CloseToTray = true; DynamicColors = true; Controller = true; ShowDemos = true; DiscordAppId = "";
        }
    }

    /// <summary>Alles, was Nexus sich merkt – liegt als JSON in %APPDATA%\Nexus Launcher.</summary>
    public class AppData
    {
        public List<string> Favorites { get; set; }
        public List<Collection> Collections { get; set; }
        /// <summary>Spiel-ID → Datum (yyyy-MM-dd) → gespielte Sekunden.</summary>
        public Dictionary<string, Dictionary<string, int>> Playtime { get; set; }
        public Dictionary<string, string> CustomCovers { get; set; }
        public Settings Settings { get; set; }

        public AppData()
        {
            Favorites = new List<string>();
            Collections = new List<Collection>();
            Playtime = new Dictionary<string, Dictionary<string, int>>();
            CustomCovers = new Dictionary<string, string>();
            Settings = new Settings();
        }
    }

    public static class Store
    {
        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nexus Launcher");
        public static readonly string CoverDir = Path.Combine(Dir, "covers");
        static readonly string FilePath = Path.Combine(Dir, "data.json");
        static readonly object gate = new object();

        public static AppData Data { get; private set; }

        public static void Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    Data = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<AppData>(File.ReadAllText(FilePath, Encoding.UTF8));
            }
            catch { Data = null; }
            if (Data == null) Data = new AppData();
            if (Data.Settings == null) Data.Settings = new Settings();
            if (Data.Favorites == null) Data.Favorites = new List<string>();
            if (Data.Collections == null) Data.Collections = new List<Collection>();
            if (Data.Playtime == null) Data.Playtime = new Dictionary<string, Dictionary<string, int>>();
            if (Data.CustomCovers == null) Data.CustomCovers = new Dictionary<string, string>();
        }

        public static void Save()
        {
            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(Data);
                    var tmp = FilePath + ".tmp";
                    File.WriteAllText(tmp, json, Encoding.UTF8);
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
                }
                catch { }
            }
        }

        // ---------------------------------------------------------- Spielzeit

        public static void AddPlaytime(string gameId, int seconds)
        {
            lock (gate)
            {
                Dictionary<string, int> days;
                if (!Data.Playtime.TryGetValue(gameId, out days)) Data.Playtime[gameId] = days = new Dictionary<string, int>();
                var key = DateTime.Today.ToString("yyyy-MM-dd");
                int cur;
                days.TryGetValue(key, out cur);
                days[key] = cur + seconds;
            }
        }

        public static int SecondsOn(string gameId, DateTime day)
        {
            lock (gate)
            {
                Dictionary<string, int> days;
                int s;
                return Data.Playtime.TryGetValue(gameId, out days) && days.TryGetValue(day.ToString("yyyy-MM-dd"), out s) ? s : 0;
            }
        }

        public static int SecondsTotal(string gameId)
        {
            lock (gate)
            {
                Dictionary<string, int> days;
                return Data.Playtime.TryGetValue(gameId, out days) ? days.Values.Sum() : 0;
            }
        }

        public static int SecondsSince(string gameId, DateTime from)
        {
            int total = 0;
            for (var d = from.Date; d <= DateTime.Today; d = d.AddDays(1)) total += SecondsOn(gameId, d);
            return total;
        }

        public static string FormatDuration(int seconds)
        {
            if (seconds < 60) return seconds <= 0 ? "0 Min." : "< 1 Min.";
            int h = seconds / 3600, m = (seconds % 3600) / 60;
            if (h == 0) return m + " Min.";
            return m == 0 ? h + " Std." : h + " Std. " + m + " Min.";
        }

        // ------------------------------------------------ Steam-Gesamtspielzeit

        /// <summary>Liest die Spielzeit (Minuten) pro App aus Steams localconfig.vdf.</summary>
        public static Dictionary<string, int> SteamPlaytimeMinutes()
        {
            var result = new Dictionary<string, int>();
            var root = Scanner.SteamRoot();
            if (root == null) return result;
            try
            {
                var userdata = Path.Combine(root, "userdata");
                if (!Directory.Exists(userdata)) return result;
                foreach (var user in Directory.GetDirectories(userdata))
                {
                    var cfg = Path.Combine(user, @"config\localconfig.vdf");
                    if (!File.Exists(cfg)) continue;
                    var text = File.ReadAllText(cfg, Encoding.UTF8);
                    foreach (Match m in Regex.Matches(text, "\"(\\d+)\"\\s*\\{[^{}]*?\"Playtime\"\\s*\"(\\d+)\"", RegexOptions.Singleline))
                    {
                        int mins = int.Parse(m.Groups[2].Value);
                        int cur;
                        result.TryGetValue(m.Groups[1].Value, out cur);
                        if (mins > cur) result[m.Groups[1].Value] = mins;
                    }
                }
            }
            catch { }
            return result;
        }

        // ------------------------------------------------------------ Autostart

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static void SetAutostart(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("NexusLauncher", "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\" --tray");
                else if (k.GetValue("NexusLauncher") != null) k.DeleteValue("NexusLauncher");
            }
        }
    }
}
