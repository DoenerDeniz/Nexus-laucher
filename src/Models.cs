using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace Nexus
{
    public enum Platform { Riot, Steam, Epic }

    public abstract class Observable : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        protected void Raise(params string[] names)
        {
            var h = PropertyChanged;
            if (h == null) return;
            foreach (var n in names) h(this, new PropertyChangedEventArgs(n));
        }
    }

    public class Game : Observable
    {
        public static readonly CultureInfo De = new CultureInfo("de-DE");

        public string Id { get; set; }
        public string Title { get; set; }
        public Platform Platform { get; set; }
        public string InstallPath { get; set; }
        public string AccentHex { get; set; }
        public string[] ProcessNames { get; set; }

        // Plattform-spezifisch
        public string SteamAppId { get; set; }
        public string RiotProduct { get; set; }
        public string RiotPatchline { get; set; }
        public string RiotClientPath { get; set; }
        public string UninstallCommand { get; set; }
        public string EpicLaunchUri { get; set; }

        // Bildquellen auf der Platte
        public string CoverPath { get; set; }
        public string HeroPath { get; set; }
        public string LogoPath { get; set; }
        public string IconPath { get; set; }

        public string PlatformName
        {
            get
            {
                switch (Platform)
                {
                    case Platform.Riot: return "Riot Games";
                    case Platform.Steam: return "Steam";
                    default: return "Epic Games";
                }
            }
        }

        public string PlatformOpenText
        {
            get
            {
                switch (Platform)
                {
                    case Platform.Riot: return "Riot Client";
                    case Platform.Steam: return "In Steam";
                    default: return "Epic Launcher";
                }
            }
        }

        public Brush PlatformBrush
        {
            get
            {
                switch (Platform)
                {
                    case Platform.Riot: return Frozen("#FF4655");
                    case Platform.Steam: return Frozen("#66C0F4");
                    default: return Frozen("#E6E6E6");
                }
            }
        }

        Brush tileBrush;
        public Brush TileBrush
        {
            get
            {
                if (tileBrush == null)
                {
                    var c = (Color)ColorConverter.ConvertFromString(AccentHex ?? "#6C7BFF");
                    var dark = Color.FromRgb((byte)(c.R * 0.18), (byte)(c.G * 0.18), (byte)(c.B * 0.18));
                    var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
                    b.GradientStops.Add(new GradientStop(c, 0));
                    b.GradientStops.Add(new GradientStop(Color.FromRgb((byte)(c.R * 0.55), (byte)(c.G * 0.55), (byte)(c.B * 0.55)), 0.45));
                    b.GradientStops.Add(new GradientStop(dark, 1));
                    b.Freeze();
                    tileBrush = b;
                }
                return tileBrush;
            }
        }

        public Brush AccentBrush { get { return Frozen(AccentHex ?? "#6C7BFF"); } }

        public Color AccentColor { get { return (Color)ColorConverter.ConvertFromString(AccentHex ?? "#6C7BFF"); } }

        /// <summary>Setzt eine (aus dem Cover berechnete) Akzentfarbe.</summary>
        public void SetAccent(string hex)
        {
            if (hex == null || hex == AccentHex) return;
            AccentHex = hex;
            tileBrush = null;
            Raise("AccentHex", "AccentBrush", "AccentColor", "TileBrush");
        }

        public bool IsDemo { get { return Title != null && Regex.IsMatch(Title, @"\bDemo\b", RegexOptions.IgnoreCase); } }

        // ---- Favorit / Auswahl (Controller) ----
        bool favorite;
        public bool IsFavorite
        {
            get { return favorite; }
            set { favorite = value; Raise("IsFavorite", "FavoriteVisibility", "FavoriteGlyph", "FavoriteText"); }
        }
        public Visibility FavoriteVisibility { get { return favorite ? Visibility.Visible : Visibility.Collapsed; } }
        public string FavoriteGlyph { get { return favorite ? "" : ""; } }
        public string FavoriteText { get { return favorite ? "Favorit" : "Merken"; } }

        bool selected;
        public bool IsSelected
        {
            get { return selected; }
            set { if (selected == value) return; selected = value; Raise("IsSelected", "SelectedVisibility"); }
        }
        public Visibility SelectedVisibility { get { return selected ? Visibility.Visible : Visibility.Collapsed; } }

        // ---- Spielzeit ----
        int steamMinutes;
        public int SteamMinutes { get { return steamMinutes; } set { steamMinutes = value; RefreshPlaytime(); } }

        public void RefreshPlaytime() { Raise("PlaytimeText", "WeekPlaytimeText", "CollectionsText"); }

        public string PlaytimeText
        {
            get
            {
                int nexus = Store.SecondsTotal(Id);
                int steam = steamMinutes * 60;
                // Steam zählt selbst mit – die größere Zahl ist die vollständigere.
                int best = Math.Max(nexus, steam);
                return best <= 0 ? "Noch keine erfasst" : Store.FormatDuration(best);
            }
        }

        public string WeekPlaytimeText
        {
            get
            {
                int s = Store.SecondsSince(Id, DateTime.Today.AddDays(-6));
                return s <= 0 ? "–" : Store.FormatDuration(s);
            }
        }

        public string CollectionsText
        {
            get
            {
                var names = Store.Data.Collections.Where(c => c.GameIds.Contains(Id)).Select(c => c.Name).ToList();
                return names.Count == 0 ? "Keine" : string.Join(", ", names);
            }
        }

        public bool IsSteamGame { get { return Platform == Platform.Steam; } }

        // ---- Bilder ----
        ImageSource cover, hero, logo, icon;
        public ImageSource CoverImage { get { return cover; } set { cover = value; Raise("CoverImage", "CoverVisibility", "FallbackVisibility"); } }
        public ImageSource HeroImage { get { return hero; } set { hero = value; Raise("HeroImage", "HeroVisibility", "HeroFallbackVisibility"); } }
        public ImageSource LogoImage { get { return logo; } set { logo = value; Raise("LogoImage", "LogoVisibility", "TitleVisibility"); } }
        public ImageSource IconImage { get { return icon; } set { icon = value; Raise("IconImage"); } }

        public Visibility CoverVisibility { get { return cover != null ? Visibility.Visible : Visibility.Collapsed; } }
        public Visibility FallbackVisibility { get { return cover == null ? Visibility.Visible : Visibility.Collapsed; } }
        public Visibility HeroVisibility { get { return hero != null ? Visibility.Visible : Visibility.Collapsed; } }
        public Visibility HeroFallbackVisibility { get { return hero == null ? Visibility.Visible : Visibility.Collapsed; } }
        public Visibility LogoVisibility { get { return logo != null ? Visibility.Visible : Visibility.Collapsed; } }
        public Visibility TitleVisibility { get { return logo == null ? Visibility.Visible : Visibility.Collapsed; } }

        // ---- Größe ----
        long sizeBytes = -1;
        public long SizeBytes
        {
            get { return sizeBytes; }
            set { sizeBytes = value; Raise("SizeBytes", "SizeText"); }
        }
        public string SizeText { get { return sizeBytes < 0 ? "Wird berechnet …" : FormatBytes(sizeBytes); } }

        // ---- Zuletzt gespielt ----
        DateTime? lastPlayed;
        public DateTime? LastPlayed
        {
            get { return lastPlayed; }
            set { lastPlayed = value; Raise("LastPlayed", "LastPlayedText"); }
        }
        public string LastPlayedText
        {
            get
            {
                if (!lastPlayed.HasValue) return "Noch nicht gespielt";
                var d = lastPlayed.Value.ToLocalTime().Date;
                var days = (DateTime.Today - d).Days;
                if (days <= 0) return "Heute";
                if (days == 1) return "Gestern";
                if (days < 7) return "Vor " + days + " Tagen";
                if (days < 14) return "Vor einer Woche";
                if (days < 31) return "Vor " + (days / 7) + " Wochen";
                return d.ToString("d. MMM yyyy", De);
            }
        }

        // ---- Status ----
        bool updateAvailable;
        public bool UpdateAvailable
        {
            get { return updateAvailable; }
            set { updateAvailable = value; Raise("UpdateAvailable", "UpdateVisibility", "StatusText", "StatusBrush"); }
        }
        bool isRunning;
        public bool IsRunning
        {
            get { return isRunning; }
            set
            {
                if (isRunning == value) return;
                isRunning = value;
                Raise("IsRunning", "RunningVisibility", "StatusText", "StatusBrush", "PlayText");
            }
        }
        public Visibility UpdateVisibility { get { return updateAvailable && !isRunning ? Visibility.Visible : Visibility.Collapsed; } }
        public Visibility RunningVisibility { get { return isRunning ? Visibility.Visible : Visibility.Collapsed; } }
        public string PlayText { get { return isRunning ? "Läuft gerade" : (updateAvailable ? "Aktualisieren & spielen" : "Spielen"); } }

        public string StatusText
        {
            get
            {
                if (isRunning) return "Läuft gerade";
                if (updateAvailable) return "Update verfügbar";
                return "Bereit";
            }
        }
        public Brush StatusBrush
        {
            get
            {
                if (isRunning) return Frozen("#3DDC97");
                if (updateAvailable) return Frozen("#FFB547");
                return Frozen("#3DDC97");
            }
        }

        public static string FormatBytes(long b)
        {
            if (b <= 0) return "0 MB";
            double gb = b / 1073741824.0;
            if (gb >= 1) return gb.ToString(gb >= 100 ? "N0" : "N1", De) + " GB";
            return (b / 1048576.0).ToString("N0", De) + " MB";
        }

        static readonly Dictionary<string, Brush> brushCache = new Dictionary<string, Brush>();
        public static Brush Frozen(string hex)
        {
            Brush b;
            lock (brushCache)
            {
                if (!brushCache.TryGetValue(hex, out b))
                {
                    b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                    b.Freeze();
                    brushCache[hex] = b;
                }
            }
            return b;
        }
    }

    public class DriveItem
    {
        public string Name { get; set; }
        public string Label { get; set; }
        public double Percent { get; set; }
        public string UsedText { get; set; }
        public string FreeText { get; set; }
        public string GamesText { get; set; }
        public Brush BarBrush { get; set; }
    }

    public class DayBar
    {
        public string Label { get; set; }
        public string ValueText { get; set; }
        public double BarHeight { get; set; }
        public Brush BarBrush { get; set; }
        public FontWeight LabelWeight { get; set; }
    }

    public class NavCollection
    {
        public string Name { get; set; }
        public string Tag { get { return "col:" + Name; } }
        public int Count { get; set; }
    }

    public class ChoiceItem : Observable
    {
        public string Text { get; set; }
        public string Detail { get; set; }
        public object Value { get; set; }
        bool chosen;
        public bool IsChosen { get { return chosen; } set { chosen = value; Raise("IsChosen"); } }
    }

    public class StorageItem
    {
        public string Title { get; set; }
        public string SizeText { get; set; }
        public double Percent { get; set; }
        public Brush AccentBrush { get; set; }
        public string PlatformName { get; set; }
    }
}
