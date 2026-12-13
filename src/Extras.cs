using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nexus
{
    // ------------------------------------------------------------ Farben

    public static class ColorUtil
    {
        /// <summary>Ermittelt eine kräftige, gut lesbare Akzentfarbe aus einem Cover.</summary>
        public static Color? Dominant(BitmapSource src)
        {
            if (src == null) return null;
            try
            {
                var scaled = new TransformedBitmap(src, new ScaleTransform(32.0 / src.PixelWidth, 32.0 / src.PixelWidth));
                var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
                int w = bgra.PixelWidth, h = bgra.PixelHeight;
                var px = new byte[w * h * 4];
                bgra.CopyPixels(px, w * 4, 0);

                double r = 0, g = 0, b = 0, weight = 0;
                for (int i = 0; i < px.Length; i += 4)
                {
                    double pb = px[i], pg = px[i + 1], pr = px[i + 2];
                    double max = Math.Max(pr, Math.Max(pg, pb)), min = Math.Min(pr, Math.Min(pg, pb));
                    double sat = max <= 0 ? 0 : (max - min) / max;
                    double wgt = 0.05 + sat * sat * (max / 255.0);
                    r += pr * wgt; g += pg * wgt; b += pb * wgt; weight += wgt;
                }
                if (weight <= 0) return null;
                return Normalize(Color.FromRgb((byte)(r / weight), (byte)(g / weight), (byte)(b / weight)));
            }
            catch { return null; }
        }

        static Color Normalize(Color c)
        {
            double h, s, l;
            ToHsl(c, out h, out s, out l);
            s = Math.Max(s, 0.5);
            l = Math.Min(Math.Max(l, 0.42), 0.55);
            return FromHsl(h, s, l);
        }

        static void ToHsl(Color c, out double h, out double s, out double l)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            l = (max + min) / 2;
            if (max == min) { h = 0; s = 0; return; }
            double d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h /= 6;
        }

        static Color FromHsl(double h, double s, double l)
        {
            Func<double, double, double, double> hue = (p, q, t) =>
            {
                if (t < 0) t += 1; if (t > 1) t -= 1;
                if (t < 1.0 / 6) return p + (q - p) * 6 * t;
                if (t < 0.5) return q;
                if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
                return p;
            };
            double qq = l < 0.5 ? l * (1 + s) : l + s - l * s, pp = 2 * l - qq;
            return Color.FromRgb((byte)(hue(pp, qq, h + 1.0 / 3) * 255), (byte)(hue(pp, qq, h) * 255), (byte)(hue(pp, qq, h - 1.0 / 3) * 255));
        }

        public static string Hex(Color c) { return string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B); }
    }

    // ------------------------------------------------------------ Controller

    public static class XInput
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Gamepad
        {
            public ushort Buttons;
            public byte LeftTrigger, RightTrigger;
            public short ThumbLX, ThumbLY, ThumbRX, ThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct State
        {
            public uint Packet;
            public Gamepad Pad;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        static extern int GetState14(int index, out State state);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
        static extern int GetState910(int index, out State state);

        public const ushort Up = 0x1, Down = 0x2, Left = 0x4, Right = 0x8, Start = 0x10, Back = 0x20,
            LB = 0x100, RB = 0x200, A = 0x1000, B = 0x2000, X = 0x4000, Y = 0x8000;

        static bool use910, unavailable;

        /// <summary>Liefert die gedrückten Tasten des ersten verbundenen Controllers (Stick zählt als Steuerkreuz).</summary>
        public static ushort Read()
        {
            if (unavailable) return 0;
            for (int i = 0; i < 4; i++)
            {
                State s;
                int r;
                try { r = use910 ? GetState910(i, out s) : GetState14(i, out s); }
                catch (DllNotFoundException)
                {
                    if (use910) { unavailable = true; return 0; }
                    use910 = true; i--; continue;
                }
                catch { unavailable = true; return 0; }
                if (r != 0) continue;

                ushort b = s.Pad.Buttons;
                const int dead = 16000;
                if (s.Pad.ThumbLY > dead) b |= Up;
                if (s.Pad.ThumbLY < -dead) b |= Down;
                if (s.Pad.ThumbLX < -dead) b |= Left;
                if (s.Pad.ThumbLX > dead) b |= Right;
                return b;
            }
            return 0;
        }
    }

    // ------------------------------------------------------- Discord-Status

    /// <summary>Minimaler Discord-Rich-Presence-Client über die lokale IPC-Pipe.</summary>
    public class DiscordPresence : IDisposable
    {
        NamedPipeClientStream pipe;
        string appId;
        readonly JavaScriptSerializer js = new JavaScriptSerializer();
        readonly object gate = new object();

        /// <summary>Bild und Knopf für den Status: Steam-Cover per URL, Riot-Spiele über hochgeladene Art Assets.</summary>
        public static Dictionary<string, object> ExtrasFor(Game g)
        {
            var assets = new Dictionary<string, object>
            {
                { "small_image", "nexus" },
                { "small_text", "Nexus Launcher" },
                { "large_text", g.Title },
            };
            string buttonLabel = null, buttonUrl = null;
            switch (g.Platform)
            {
                case Platform.Steam:
                    assets["large_image"] = "https://cdn.cloudflare.steamstatic.com/steam/apps/" + g.SteamAppId + "/header.jpg";
                    buttonLabel = "Im Steam-Shop ansehen";
                    buttonUrl = "https://store.steampowered.com/app/" + g.SteamAppId;
                    break;
                case Platform.Riot:
                    // Asset-Name = Riot-Produkt, z. B. „valorant“ (im Discord-Portal hochgeladen).
                    assets["large_image"] = g.RiotProduct.ToLowerInvariant();
                    switch (g.RiotProduct.ToLowerInvariant())
                    {
                        case "valorant": buttonLabel = "VALORANT ansehen"; buttonUrl = "https://playvalorant.com"; break;
                        case "league_of_legends": buttonLabel = "League ansehen"; buttonUrl = "https://www.leagueoflegends.com"; break;
                        case "teamfighttactics": buttonLabel = "TFT ansehen"; buttonUrl = "https://teamfighttactics.leagueoflegends.com"; break;
                    }
                    break;
                default:
                    assets["large_image"] = "nexus";
                    break;
            }
            var extras = new Dictionary<string, object> { { "assets", assets } };
            if (buttonUrl != null)
                extras["buttons"] = new object[] { new Dictionary<string, object> { { "label", buttonLabel }, { "url", buttonUrl } } };
            return extras;
        }

        public void Update(string clientId, string title, DateTime? startUtc, Dictionary<string, object> extras = null, string state = "über Nexus Launcher")
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (gate)
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(clientId)) { Close(); return; }
                        if (pipe == null || !pipe.IsConnected || appId != clientId)
                        {
                            Close();
                            if (title == null) return;
                            if (!Connect(clientId)) return;
                        }

                        object activity = null;
                        if (title != null)
                        {
                            var act = new Dictionary<string, object>
                            {
                                { "details", title },
                                { "state", state },
                            };
                            if (startUtc.HasValue)
                                act["timestamps"] = new Dictionary<string, object> { { "start", (long)(startUtc.Value - new DateTime(1970, 1, 1)).TotalSeconds } };
                            if (extras != null)
                                foreach (var kv in extras) act[kv.Key] = kv.Value;
                            activity = act;
                        }
                        var payload = new Dictionary<string, object>
                        {
                            { "cmd", "SET_ACTIVITY" },
                            { "args", new Dictionary<string, object> { { "pid", Process.GetCurrentProcess().Id }, { "activity", activity } } },
                            { "nonce", Guid.NewGuid().ToString() },
                        };
                        Send(1, payload);
                        Drain();
                    }
                    catch { Close(); }
                }
            });
        }

        bool Connect(string clientId)
        {
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    var p = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut, PipeOptions.None);
                    p.Connect(150);
                    pipe = p;
                    appId = clientId;
                    Send(0, new Dictionary<string, object> { { "v", 1 }, { "client_id", clientId } });
                    Drain();
                    return true;
                }
                catch { }
            }
            return false;
        }

        void Send(int op, object payload)
        {
            var body = Encoding.UTF8.GetBytes(js.Serialize(payload));
            var buf = new byte[8 + body.Length];
            BitConverter.GetBytes(op).CopyTo(buf, 0);
            BitConverter.GetBytes(body.Length).CopyTo(buf, 4);
            body.CopyTo(buf, 8);
            pipe.Write(buf, 0, buf.Length);
            pipe.Flush();
        }

        void Drain()
        {
            // Antwort lesen (Kopf + Inhalt), damit die Pipe nicht vollläuft.
            var head = new byte[8];
            if (ReadExact(head, 8))
            {
                int len = BitConverter.ToInt32(head, 4);
                if (len > 0 && len < 1 << 20) ReadExact(new byte[len], len);
            }
        }

        bool ReadExact(byte[] buf, int n)
        {
            int read = 0;
            while (read < n)
            {
                int r = pipe.Read(buf, read, n - read);
                if (r <= 0) return false;
                read += r;
            }
            return true;
        }

        void Close()
        {
            if (pipe != null) { try { pipe.Dispose(); } catch { } }
            pipe = null;
        }

        public void Dispose() { lock (gate) Close(); }
    }

    // ------------------------------------------------------------ Aufräumen

    public class CleanItem : Observable
    {
        public string Title { get; set; }
        public string Description { get; set; }
        public string Glyph { get; set; }
        public List<string> Folders { get; set; }
        /// <summary>Statt ganzer Ordner nur diese Dateien (z. B. alte Installer).</summary>
        public List<string> Files { get; set; }
        public bool Protected { get; set; }

        long size = -1;
        public long SizeBytes { get { return size; } set { size = value; Raise("SizeBytes", "SizeText"); } }
        public string SizeText { get { return size < 0 ? "…" : Game.FormatBytes(size); } }

        public CleanItem() { Folders = new List<string>(); }
    }

    public static class Cleaner
    {
        public static List<CleanItem> Candidates()
        {
            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            var list = new List<CleanItem>();

            list.Add(new CleanItem
            {
                Title = "Spiele-Clips (Outplayed, NVIDIA, Xbox)", Glyph = "\uE714", Protected = true,
                Description = "Automatisch aufgenommene Clips. Windows schützt den Videos-Ordner – Löschen öffnet den Explorer.",
                Folders = new List<string> { Path.Combine(videos, @"Overwolf\Outplayed"), Path.Combine(videos, "NVIDIA"), Path.Combine(videos, "Captures") },
            });
            list.Add(new CleanItem
            {
                Title = "Temporäre Dateien", Glyph = "\uE74D",
                Description = "Reste von Installationen und Programmen. Gesperrte Dateien werden übersprungen.",
                Folders = new List<string> { Path.GetTempPath() },
            });
            list.Add(new CleanItem
            {
                Title = "Grafik-Shader-Cache", Glyph = "\uE7F4",
                Description = "Wird beim nächsten Spielstart neu erstellt (erste Minuten evtl. kurze Ruckler).",
                Folders = new List<string> { Path.Combine(local, @"NVIDIA\DXCache"), Path.Combine(local, @"NVIDIA\GLCache"), Path.Combine(local, "D3DSCache"), Path.Combine(local, @"AMD\DxCache") },
            });

            var downloads = Path.Combine(user, "Downloads");
            if (Directory.Exists(downloads))
            {
                try
                {
                    var old = new DirectoryInfo(downloads).EnumerateFiles()
                        .Where(f => Regex.IsMatch(f.Extension, @"^\.(exe|msi)$", RegexOptions.IgnoreCase) && f.LastWriteTime < DateTime.Now.AddDays(-7))
                        .Select(f => f.FullName).ToList();
                    if (old.Count > 0)
                        list.Add(new CleanItem
                        {
                            Title = "Alte Installer in Downloads", Glyph = "\uE896", Files = old,
                            Description = old.Count + " Setup-Dateien (.exe/.msi), älter als 7 Tage – die Programme bleiben installiert.",
                        });
                }
                catch { }
            }
            return list;
        }

        public static long Measure(CleanItem item)
        {
            if (item.Files != null) return item.Files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
            return item.Folders.Where(Directory.Exists).Sum(f => Scanner.DirectorySize(f));
        }

        /// <summary>Löscht den Inhalt. Gibt die Anzahl der Dateien zurück, die nicht gelöscht werden konnten.</summary>
        public static int Clean(CleanItem item)
        {
            int failed = 0;
            if (item.Files != null)
            {
                foreach (var f in item.Files) { try { File.Delete(f); } catch { failed++; } }
                return failed;
            }
            foreach (var folder in item.Folders.Where(Directory.Exists))
            {
                var di = new DirectoryInfo(folder);
                foreach (var f in di.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
                {
                    try { f.Attributes = FileAttributes.Normal; f.Delete(); } catch { failed++; }
                }
                foreach (var d in di.EnumerateDirectories())
                {
                    try { d.Delete(true); } catch { failed++; }
                }
            }
            return failed;
        }
    }

    // ----------------------------------------------------- Steam-Spiel umziehen

    public static class SteamMover
    {
        public static List<string> Libraries()
        {
            var root = Scanner.SteamRoot();
            var libs = new List<string>();
            if (root == null) return libs;
            libs.Add(root);
            try
            {
                var vdf = File.ReadAllText(Path.Combine(root, @"steamapps\libraryfolders.vdf"), Encoding.UTF8);
                foreach (Match m in Regex.Matches(vdf, "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch { }
            return libs.Select(l => l.TrimEnd('\\')).Where(l => Directory.Exists(Path.Combine(l, "steamapps")))
                       .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static string LibraryOf(Game g)
        {
            // ...\steamapps\common\<Ordner>
            var common = Path.GetDirectoryName(g.InstallPath);
            var apps = common == null ? null : Path.GetDirectoryName(common);
            return apps == null ? null : Path.GetDirectoryName(apps);
        }

        public static bool SteamRunning() { return Process.GetProcessesByName("steam").Length > 0; }

        /// <summary>Kopiert das Spiel in eine andere Bibliothek, verschiebt das Manifest und löscht dann das Original.</summary>
        public static void Move(Game g, string targetLib, Action<double, string> progress, CancellationToken ct)
        {
            var srcLib = LibraryOf(g);
            var folderName = Path.GetFileName(g.InstallPath);
            var dst = Path.Combine(targetLib, "steamapps", "common", folderName);
            var srcAcf = Path.Combine(srcLib, "steamapps", "appmanifest_" + g.SteamAppId + ".acf");
            var dstAcf = Path.Combine(targetLib, "steamapps", "appmanifest_" + g.SteamAppId + ".acf");

            if (!File.Exists(srcAcf)) throw new InvalidOperationException("Steam-Manifest nicht gefunden.");
            if (Directory.Exists(dst) && Directory.EnumerateFileSystemEntries(dst).Any())
                throw new InvalidOperationException("Im Ziel gibt es bereits einen Ordner „" + folderName + "“.");

            var files = new DirectoryInfo(g.InstallPath).EnumerateFiles("*", SearchOption.AllDirectories).ToList();
            long total = files.Sum(f => f.Length), done = 0;
            var free = new DriveInfo(Path.GetPathRoot(targetLib)).AvailableFreeSpace;
            if (free < total + 1073741824L) throw new InvalidOperationException("Nicht genug Platz auf dem Ziel-Laufwerk.");

            try
            {
                var buffer = new byte[4 << 20];
                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = f.FullName.Substring(g.InstallPath.TrimEnd('\\').Length + 1);
                    var target = Path.Combine(dst, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var i = f.OpenRead())
                    using (var o = File.Create(target))
                    {
                        int n;
                        while ((n = i.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            o.Write(buffer, 0, n);
                            done += n;
                            progress(total == 0 ? 1 : (double)done / total, rel);
                        }
                    }
                }
                if (done != total) throw new IOException("Kopie unvollständig.");
            }
            catch
            {
                // Halbe Kopie wieder entfernen, das Original bleibt unangetastet.
                try { if (Directory.Exists(dst)) Directory.Delete(dst, true); } catch { }
                throw;
            }

            File.Copy(srcAcf, dstAcf, true);
            File.Delete(srcAcf);
            progress(1, "Original wird entfernt …");
            try { Directory.Delete(g.InstallPath, true); } catch { }
        }
    }

    // ---------------------------------------------------------- Einzelinstanz

    public static class SingleInstance
    {
        static Mutex mutex;
        static EventWaitHandle showSignal;

        /// <summary>true, wenn diese Instanz die erste ist. Sonst wird die laufende Instanz nach vorne geholt.</summary>
        public static bool Claim()
        {
            bool created;
            mutex = new Mutex(true, "Local\\NexusLauncher.Single", out created);
            showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\NexusLauncher.Show");
            if (!created) showSignal.Set();
            return created;
        }

        public static void ListenForShow(Action onShow)
        {
            var t = new Thread(() =>
            {
                while (true) { showSignal.WaitOne(); onShow(); }
            }) { IsBackground = true };
            t.Start();
        }
    }
}
