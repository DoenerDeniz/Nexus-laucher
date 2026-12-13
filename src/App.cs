using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace Nexus
{
    public static class Program
    {
        static readonly string ErrorLog = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-launcher-error.txt");
        static bool quiet;

        public static void Report(Exception ex)
        {
            try { File.AppendAllText(ErrorLog, DateTime.Now + "\r\n" + ex + "\r\n\r\n"); } catch { }
            if (!quiet) MessageBox.Show(ex.Message, "Nexus – Fehler", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        [STAThread]
        public static int Main(string[] args)
        {
            bool snapshot = args.Length >= 2 && args[0] == "--snapshot";
            bool startHidden = args.Contains("--tray");
            quiet = snapshot;

            // Nur eine Instanz: ein zweiter Start holt das vorhandene Fenster nach vorne.
            if (!snapshot && !SingleInstance.Claim()) return 0;

            Store.Load();
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (s, e) => { Report(e.Exception); e.Handled = true; };

            Window w;
            MainController ctl;
            try
            {
                using (var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("Nexus.MainWindow.xaml"))
                    w = (Window)XamlReader.Load(st);
                ctl = new MainController(w, snapshot);
            }
            catch (Exception ex) { Report(ex); return 1; }

            if (snapshot) ctl.SnapshotThenExit(args[1], args.Length >= 3 ? args[2] : "library");
            else SingleInstance.ListenForShow(() => w.Dispatcher.BeginInvoke(new Action(ctl.ShowFromTray)));

            if (startHidden && !snapshot) ctl.StartHidden();
            else w.Show();
            return app.Run();
        }
    }

    class DialogSpec
    {
        public string Glyph = "", IconColor = "#AEB6FF", IconBg = "#266C7BFF";
        public string Title, Text, OkText = "OK", CancelText = "Abbrechen", AltText;
        public bool Danger, HideCancel, Input, SingleChoice;
        public string InputText;
        public List<ChoiceItem> Choices;
        public Action Ok, Alt;
    }

    public class MainController
    {
        readonly Window w;
        readonly bool snapshotMode;
        readonly ObservableCollection<Game> visible = new ObservableCollection<Game>();
        List<Game> all = new List<Game>();
        SystemSnapshot sys;
        List<CleanItem> cleanItems;
        string nav = "all", sort = "recent";
        Game heroGame, drawerGame, selectedGame;
        DialogSpec dialog;
        CancellationTokenSource dialogCts;
        DateTime lastScan = DateTime.MinValue, lastPoll = DateTime.UtcNow, lastSave = DateTime.UtcNow;
        bool scanning, exiting;
        System.Threading.Timer runTimer;
        DispatcherTimer padTimer;
        readonly DispatcherTimerLite searchDebounce;
        readonly Dictionary<string, DateTime> sessionStart = new Dictionary<string, DateTime>();
        readonly DiscordPresence discord = new DiscordPresence();
        string discordShown;
        Tray tray;
        Dictionary<string, int> steamMinutes = new Dictionary<string, int>();

        Settings S { get { return Store.Data.Settings; } }
        T F<T>(string name) where T : class { return w.FindName(name) as T; }

        static readonly string[] MainNavs = { "all", "fav", "recent", "riot", "steam", "stats", "system", "settings" };

        public MainController(Window window, bool snapshot)
        {
            w = window;
            snapshotMode = snapshot;
            searchDebounce = new DispatcherTimerLite(w.Dispatcher, 140, ApplyFilter);

            var icon = LoadAppIcon();
            if (icon != null) { w.Icon = icon; F<Image>("LogoImage").Source = icon; }

            F<ItemsControl>("GameList").ItemsSource = visible;
            WireChrome();
            WireNavigation();
            WireLibrary();
            WireDrawer();
            WireDialog();
            WireSystem();
            WireSettings();
            RefreshCollectionsNav();

            w.Loaded += (s, e) => { Rescan(); LoadSystem(); };
            w.Activated += (s, e) => { if ((DateTime.Now - lastScan).TotalSeconds > 10) Rescan(); };
            w.Closing += (s, e) =>
            {
                if (!exiting && !snapshotMode && S.CloseToTray)
                {
                    e.Cancel = true;
                    HideToTray();
                }
            };
            w.Closed += (s, e) => Shutdown();
            w.IsVisibleChanged += (s, e) =>
            {
                if (w.IsVisible) menuSince = DateTime.UtcNow;
                UpdateDiscord();
            };

            if (!snapshot)
            {
                tray = new Tray(this);
                runTimer = new System.Threading.Timer(_ => PollRunning(), null, 2500, 4000);
            }
            SetupController();
        }

        // ============================================================ Lebenszyklus

        public void StartHidden()
        {
            // Unsichtbar starten (Autostart): Fenster einmal laden, damit die Bibliothek eingelesen wird.
            w.ShowInTaskbar = false;
            w.WindowState = WindowState.Minimized;
            w.Show();
            w.Hide();
            w.WindowState = WindowState.Normal;
            w.ShowInTaskbar = true;
            Rescan();
            LoadSystem();
        }

        public void ShowFromTray()
        {
            if (!w.IsVisible) w.Show();
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
            w.Topmost = true; w.Topmost = false;
        }

        void HideToTray()
        {
            w.Hide();
            if (!S.TrayHintShown && tray != null)
            {
                tray.Balloon("Nexus läuft im Hintergrund weiter", "Spielzeit wird weiter gezählt. Rechtsklick auf das Symbol für das Schnellmenü.");
                S.TrayHintShown = true;
                Store.Save();
            }
        }

        public void Exit()
        {
            exiting = true;
            w.Close();
        }

        void Shutdown()
        {
            if (runTimer != null) runTimer.Dispose();
            FlushPlaytime();
            Store.Save();
            discord.Dispose();
            if (tray != null) tray.Dispose();
            Application.Current.Shutdown();
        }

        // ================================================================ Fenster

        void WireChrome()
        {
            F<Button>("MinBtn").Click += (s, e) => w.WindowState = WindowState.Minimized;
            F<Button>("MaxBtn").Click += (s, e) => ToggleMax();
            F<Button>("CloseBtn").Click += (s, e) => w.Close();
            F<Button>("RefreshBtn").Click += (s, e) => { Rescan(); LoadSystem(); Toast("", "Bibliothek wird neu eingelesen …"); };

            w.StateChanged += (s, e) =>
            {
                // Randloses Fenster ragt maximiert über den Bildschirm hinaus – ausgleichen.
                F<Grid>("Root").Margin = w.WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
                F<Button>("MaxBtn").Content = w.WindowState == WindowState.Maximized ? "" : "";
            };

            w.PreviewKeyDown += (s, e) =>
            {
                bool typing = Keyboard.FocusedElement is TextBox;
                if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    if (!IsLibraryNav(nav)) SelectNav("all");
                    F<TextBox>("SearchBox").Focus();
                    F<TextBox>("SearchBox").SelectAll();
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape) { Back(); e.Handled = true; }
                else if (e.Key == Key.F5) { Rescan(); e.Handled = true; }
                else if (e.Key == Key.Enter && F<Grid>("DialogLayer").Visibility == Visibility.Visible && F<TextBox>("DialogInput").IsKeyboardFocused)
                {
                    DialogConfirm(); e.Handled = true;
                }
                else if (!typing && dialog == null)
                {
                    switch (e.Key)
                    {
                        case Key.Left: MoveSelection(-1, 0); e.Handled = true; break;
                        case Key.Right: MoveSelection(1, 0); e.Handled = true; break;
                        case Key.Up: MoveSelection(0, -1); e.Handled = true; break;
                        case Key.Down: MoveSelection(0, 1); e.Handled = true; break;
                        case Key.Enter: Confirm(); e.Handled = true; break;
                    }
                }
            };
        }

        void ToggleMax()
        {
            w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        void Back()
        {
            if (dialog != null) { DialogCancel(); return; }
            if (drawerGame != null) { CloseDrawer(); return; }
            if (F<TextBox>("SearchBox").Text.Length > 0) { F<TextBox>("SearchBox").Text = ""; return; }
            if (selectedGame != null) Select(null);
        }

        // ============================================================ Navigation

        static bool IsLibraryNav(string key)
        {
            return key != "stats" && key != "system" && key != "settings";
        }

        void WireNavigation()
        {
            foreach (var n in new[] { "NavAll", "NavFav", "NavRecent", "NavRiot", "NavSteam", "NavEpic", "NavStats", "NavSystem", "NavSettings" })
                F<RadioButton>(n).Checked += (s, e) => OnNav((string)((RadioButton)s).Tag);

            var cols = F<ItemsControl>("CollectionNav");
            cols.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((s, e) =>
            {
                var rb = e.OriginalSource as RadioButton;
                if (rb != null && rb.Tag is string) OnNav((string)rb.Tag);
            }));
            cols.MouseRightButtonUp += (s, e) =>
            {
                var fe = e.OriginalSource as FrameworkElement;
                var nc = fe == null ? null : fe.DataContext as NavCollection;
                if (nc != null) { EditCollection(nc.Name); e.Handled = true; }
            };
            F<Button>("AddCollectionBtn").Click += (s, e) => NewCollection(null);
            F<Button>("SideGpuCard").Click += (s, e) => SelectNav("system");
        }

        void OnNav(string key)
        {
            nav = key;
            Select(null);
            ShowPage();
        }

        void SelectNav(string key)
        {
            var map = new Dictionary<string, string>
            {
                { "all", "NavAll" }, { "fav", "NavFav" }, { "recent", "NavRecent" }, { "riot", "NavRiot" }, { "steam", "NavSteam" },
                { "epic", "NavEpic" }, { "stats", "NavStats" }, { "system", "NavSystem" }, { "settings", "NavSettings" },
            };
            string name;
            if (map.TryGetValue(key, out name)) F<RadioButton>(name).IsChecked = true;
            else if (key.StartsWith("col:"))
            {
                var cols = F<ItemsControl>("CollectionNav");
                foreach (var item in cols.Items)
                {
                    var c = cols.ItemContainerGenerator.ContainerFromItem(item) as ContentPresenter;
                    var rb = c == null ? null : VisualTreeHelper.GetChildrenCount(c) > 0 ? VisualTreeHelper.GetChild(c, 0) as RadioButton : null;
                    if (rb != null && (string)rb.Tag == key) { rb.IsChecked = true; return; }
                }
            }
        }

        void ShowPage()
        {
            var pages = new Dictionary<string, ScrollViewer>
            {
                { "library", F<ScrollViewer>("LibraryPage") }, { "stats", F<ScrollViewer>("StatsPage") },
                { "system", F<ScrollViewer>("SystemPage") }, { "settings", F<ScrollViewer>("SettingsPage") },
            };
            var key = IsLibraryNav(nav) ? "library" : nav;
            foreach (var p in pages) p.Value.Visibility = p.Key == key ? Visibility.Visible : Visibility.Collapsed;
            var show = pages[key];
            FadeIn(show);
            show.ScrollToTop();

            switch (key)
            {
                case "library": ApplyFilter(); break;
                case "stats": RenderStats(); break;
                case "system": RenderSystem(); LoadCleaner(); break;
                case "settings": RenderSettings(); break;
            }
            UpdateAmbient();
        }

        // ============================================================ Bibliothek

        void WireLibrary()
        {
            var search = F<TextBox>("SearchBox");
            search.TextChanged += (s, e) =>
            {
                F<TextBlock>("SearchHint").Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (search.Text.Length > 0 && !IsLibraryNav(nav)) SelectNav("all");
                searchDebounce.Kick();
            };

            foreach (var n in new[] { "SortRecent", "SortName", "SortSize" })
                F<RadioButton>(n).Checked += (s, e) => { sort = (string)((RadioButton)s).Tag; ApplyFilter(); };

            F<ItemsControl>("GameList").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                var b = e.OriginalSource as Button;
                var g = b == null ? null : b.DataContext as Game;
                if (g == null) return;
                Select(g);
                if ((b.Tag as string) == "play") Play(g); else OpenDrawer(g);
                e.Handled = true;
            }));

            F<Button>("HeroPlay").Click += (s, e) => { if (heroGame != null) Play(heroGame); };
            F<Button>("HeroDetails").Click += (s, e) => { if (heroGame != null) OpenDrawer(heroGame); };
            F<Button>("DriveWarningBtn").Click += (s, e) => SelectNav("system");
            F<Button>("UpdatesBtn").Click += (s, e) => RunUpdates();
        }

        void Rescan()
        {
            if (scanning) return;
            scanning = true;
            lastScan = DateTime.Now;
            Task.Run(() =>
            {
                var games = Scanner.ScanAll();
                var minutes = Store.SteamPlaytimeMinutes();
                return Tuple.Create(games, minutes);
            }).ContinueWith(t =>
            {
                scanning = false;
                if (t.IsFaulted) return;
                steamMinutes = t.Result.Item2;
                MergeScan(t.Result.Item1);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        void MergeScan(List<Game> found)
        {
            // Bereits geladene Bilder/Größen übernehmen, damit nichts flackert.
            var old = all.ToDictionary(g => g.Id);
            foreach (var g in found)
            {
                string custom;
                if (Store.Data.CustomCovers.TryGetValue(g.Id, out custom) && File.Exists(custom)) g.CoverPath = custom;
                g.IsFavorite = Store.Data.Favorites.Contains(g.Id);
                int mins;
                if (g.SteamAppId != null && steamMinutes.TryGetValue(g.SteamAppId, out mins)) g.SteamMinutes = mins;

                Game prev;
                if (!old.TryGetValue(g.Id, out prev)) continue;
                if (prev.CoverPath == g.CoverPath) g.CoverImage = prev.CoverImage;
                g.HeroImage = prev.HeroImage; g.LogoImage = prev.LogoImage; g.IconImage = prev.IconImage;
                if (g.SizeBytes < 0) g.SizeBytes = prev.SizeBytes;
                g.IsRunning = prev.IsRunning;
                g.SetAccent(prev.AccentHex);
            }
            all = found;

            if (drawerGame != null)
            {
                var again = all.FirstOrDefault(g => g.Id == drawerGame.Id);
                if (again == null) CloseDrawer(); else { drawerGame = again; F<Border>("Drawer").DataContext = again; }
            }
            if (selectedGame != null) Select(all.FirstOrDefault(g => g.Id == selectedGame.Id));

            UpdateCounts();
            if (IsLibraryNav(nav)) ApplyFilter();
            else if (nav == "system") RenderSystem();
            else if (nav == "stats") RenderStats();
            UpdateDiscord();
            LoadAssetsAsync(found);
        }

        void UpdateCounts()
        {
            var shown = all.Where(g => S.ShowDemos || !g.IsDemo).ToList();
            F<TextBlock>("CountAll").Text = shown.Count.ToString();
            F<TextBlock>("CountFav").Text = shown.Count(g => g.IsFavorite).ToString();
            F<TextBlock>("CountRiot").Text = shown.Count(g => g.Platform == Platform.Riot).ToString();
            F<TextBlock>("CountSteam").Text = shown.Count(g => g.Platform == Platform.Steam).ToString();
            int epic = shown.Count(g => g.Platform == Platform.Epic);
            F<TextBlock>("CountEpic").Text = epic.ToString();
            F<RadioButton>("NavEpic").Visibility = epic > 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshCollectionsNav();

            int updates = all.Count(g => g.UpdateAvailable);
            F<Button>("UpdatesBtn").Visibility = updates > 0 ? Visibility.Visible : Visibility.Collapsed;
            F<TextBlock>("UpdatesText").Text = updates == 1 ? "1 Update" : updates + " Updates";
        }

        void LoadAssetsAsync(List<Game> games)
        {
            var disp = w.Dispatcher;
            Task.Run(() =>
            {
                // Zuerst die Cover in Listenreihenfolge, dann die großen Bilder.
                foreach (var g in games)
                {
                    var game = g;
                    if (game.CoverImage == null && game.CoverPath != null)
                    {
                        var img = ImageLoader.Load(game.CoverPath, 360);
                        var accent = game.Platform == Platform.Steam || Store.Data.CustomCovers.ContainsKey(game.Id) ? ColorUtil.Dominant(img as BitmapSource) : null;
                        disp.BeginInvoke(new Action(() =>
                        {
                            game.CoverImage = img;
                            if (accent.HasValue) { game.SetAccent(ColorUtil.Hex(accent.Value)); if (game == heroGame) UpdateAmbient(); }
                        }));
                    }
                    if (game.IconImage == null && game.IconPath != null)
                    {
                        var img = ImageLoader.Load(game.IconPath, 0);
                        disp.BeginInvoke(new Action(() => game.IconImage = img));
                    }
                }
                foreach (var g in games)
                {
                    var game = g;
                    if (game.HeroImage == null && game.HeroPath != null)
                    {
                        var img = ImageLoader.Load(game.HeroPath, 1600);
                        disp.BeginInvoke(new Action(() => game.HeroImage = img));
                    }
                    if (game.LogoImage == null && game.LogoPath != null)
                    {
                        var img = ImageLoader.Load(game.LogoPath, 0);
                        disp.BeginInvoke(new Action(() => game.LogoImage = img));
                    }
                }
                // Riot meldet keine Größe – selbst nachzählen.
                foreach (var g in games.Where(x => x.Platform == Platform.Riot))
                {
                    var game = g;
                    var size = Scanner.DirectorySize(game.InstallPath);
                    disp.BeginInvoke(new Action(() =>
                    {
                        game.SizeBytes = size;
                        if (sort == "size" && IsLibraryNav(nav)) ApplyFilter();
                        if (nav == "system") RenderSystem();
                    }));
                }
            });
        }

        void ApplyFilter()
        {
            if (!IsLibraryNav(nav)) return;
            var q = F<TextBox>("SearchBox").Text.Trim();
            IEnumerable<Game> items = all.Where(g => S.ShowDemos || !g.IsDemo);

            string title = "Alle Spiele", empty = "Keine Spiele gefunden";
            switch (nav)
            {
                case "riot": items = items.Where(g => g.Platform == Platform.Riot); title = "Riot Games"; break;
                case "steam": items = items.Where(g => g.Platform == Platform.Steam); title = "Steam"; break;
                case "epic": items = items.Where(g => g.Platform == Platform.Epic); title = "Epic Games"; break;
                case "fav":
                    items = items.Where(g => g.IsFavorite); title = "Favoriten";
                    empty = "Noch keine Favoriten – öffne ein Spiel und tippe auf „Merken“";
                    break;
                case "recent":
                    items = items.Where(g => g.LastPlayed.HasValue && (DateTime.UtcNow - g.LastPlayed.Value).TotalDays <= 30);
                    title = "Zuletzt gespielt"; empty = "In den letzten 30 Tagen nichts gespielt";
                    break;
                default:
                    if (nav.StartsWith("col:"))
                    {
                        var col = Store.Data.Collections.FirstOrDefault(c => "col:" + c.Name == nav);
                        var ids = col == null ? new List<string>() : col.GameIds;
                        items = items.Where(g => ids.Contains(g.Id));
                        title = col == null ? "Sammlung" : col.Name;
                        empty = "Diese Sammlung ist leer – füge Spiele über die Detailansicht hinzu";
                    }
                    break;
            }
            if (q.Length > 0)
            {
                items = items.Where(g => g.Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                title = "Suche: „" + q + "“";
                empty = "Keine Treffer für „" + q + "“";
            }

            var effectiveSort = nav == "recent" ? "recent" : sort;
            IOrderedEnumerable<Game> ordered;
            switch (effectiveSort)
            {
                case "name": ordered = items.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase); break;
                case "size": ordered = items.OrderByDescending(g => g.SizeBytes); break;
                default:
                    // Favoriten sind angepinnt und stehen immer vorne.
                    ordered = items.OrderByDescending(g => g.IsRunning)
                                   .ThenByDescending(g => g.IsFavorite)
                                   .ThenByDescending(g => g.LastPlayed ?? DateTime.MinValue)
                                   .ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase);
                    break;
            }

            var list = ordered.ToList();
            if (!list.SequenceEqual(visible))
            {
                visible.Clear();
                foreach (var g in list) visible.Add(g);
            }

            F<TextBlock>("ListTitle").Text = title;
            F<TextBlock>("ListCount").Text = list.Count == 1 ? "1 Spiel" : list.Count + " Spiele";
            F<TextBlock>("EmptyText").Text = empty;
            F<StackPanel>("EmptyState").Visibility = list.Count == 0 && all.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            // Hero: laufendes oder zuletzt gespieltes Spiel der aktuellen Ansicht.
            var pool = list.Count > 0 ? list : all;
            var hero = pool.FirstOrDefault(g => g.IsRunning)
                       ?? pool.OrderByDescending(g => g.LastPlayed ?? DateTime.MinValue).FirstOrDefault();
            heroGame = hero;
            var heroGrid = F<Grid>("HeroSection");
            heroGrid.Visibility = hero == null || q.Length > 0 || list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (heroGrid.DataContext != hero) { heroGrid.DataContext = hero; if (hero != null) FadeIn(heroGrid); }
            if (hero != null)
                F<TextBlock>("HeroLabel").Text = hero.IsRunning ? "LÄUFT GERADE" : (hero.LastPlayed.HasValue ? "WEITERSPIELEN" : "EMPFOHLEN");
            UpdateAmbient();
        }

        void UpdateAmbient()
        {
            Color c = Color.FromRgb(0x6C, 0x7B, 0xFF);
            if (S.DynamicColors && IsLibraryNav(nav) && heroGame != null) c = heroGame.AccentColor;
            var target = Color.FromArgb(0x66, c.R, c.G, c.B);
            var stop = ((RadialGradientBrush)F<Border>("Ambient").Background).GradientStops[0];
            if (stop.IsFrozen) return;
            stop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(target, TimeSpan.FromMilliseconds(600)) { EasingFunction = new CubicEase() });
        }

        void Play(Game g)
        {
            if (g.IsRunning) { Toast("", g.Title + " läuft bereits"); return; }
            try
            {
                Actions.Launch(g);
                Toast("", g.Title + (g.UpdateAvailable ? " wird aktualisiert und gestartet …" : " wird gestartet …"));
            }
            catch (Exception ex) { Toast("", "Start fehlgeschlagen: " + ex.Message); }
        }

        void RunUpdates()
        {
            var steam = all.Where(g => g.UpdateAvailable && g.Platform == Platform.Steam).ToList();
            var riot = all.Where(g => g.UpdateAvailable && g.Platform == Platform.Riot).ToList();
            var lines = new List<string>();
            if (steam.Count > 0) lines.Add("Steam: " + string.Join(", ", steam.Select(g => g.Title)) + "\n→ Steam öffnet die Download-Seite, dort laufen die Updates automatisch an.");
            if (riot.Count > 0) lines.Add("Riot: " + string.Join(", ", riot.Select(g => g.Title)) + "\n→ Riot-Spiele aktualisieren sich beim nächsten Start über „Spielen“.");
            ShowDialog(new DialogSpec
            {
                Glyph = "", IconColor = "#FFC977", IconBg = "#26FFB547",
                Title = (steam.Count + riot.Count) + " Updates verfügbar",
                Text = string.Join("\n\n", lines),
                OkText = steam.Count > 0 ? "Steam-Downloads öffnen" : "OK",
                Ok = () => { if (steam.Count > 0) Try(() => Actions.Shell("steam://open/downloads")); },
            });
        }

        // ====================================================== Auswahl (Controller)

        void Select(Game g)
        {
            if (selectedGame != null) selectedGame.IsSelected = false;
            selectedGame = g;
            if (g == null) return;
            g.IsSelected = true;
            var list = F<ItemsControl>("GameList");
            var c = list.ItemContainerGenerator.ContainerFromItem(g) as FrameworkElement;
            if (c != null) c.BringIntoView(new Rect(-20, -40, c.ActualWidth + 40, c.ActualHeight + 80));
        }

        void MoveSelection(int dx, int dy)
        {
            if (drawerGame != null || !IsLibraryNav(nav) || visible.Count == 0) return;
            if (selectedGame == null || !visible.Contains(selectedGame)) { Select(visible[0]); return; }

            var list = F<ItemsControl>("GameList");
            int cols = Math.Max(1, (int)((list.ActualWidth + 1) / 200));
            int i = visible.IndexOf(selectedGame) + dx + dy * cols;
            if (i < 0)
            {
                // Ganz oben: zur Hero-Kachel scrollen.
                F<ScrollViewer>("LibraryPage").ScrollToTop();
                return;
            }
            Select(visible[Math.Min(visible.Count - 1, i)]);
        }

        void Confirm()
        {
            if (dialog != null) { DialogConfirm(); return; }
            if (drawerGame != null) { Play(drawerGame); return; }
            if (selectedGame != null) OpenDrawer(selectedGame);
        }

        void SetupController()
        {
            padTimer = new DispatcherTimer(DispatcherPriority.Input, w.Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
            ushort prev = 0;
            DateTime nextRepeat = DateTime.MinValue;
            padTimer.Tick += (s, e) =>
            {
                if (!S.Controller || !w.IsActive) { prev = 0; return; }
                ushort b = XInput.Read();
                ushort pressed = (ushort)(b & ~prev);
                const ushort dirs = XInput.Up | XInput.Down | XInput.Left | XInput.Right;

                // Richtungen: sofort, dann mit Wiederholung beim Halten.
                if ((b & dirs) != 0 && ((pressed & dirs) != 0 || DateTime.Now >= nextRepeat))
                {
                    nextRepeat = DateTime.Now.AddMilliseconds((pressed & dirs) != 0 ? 380 : 110);
                    if ((b & XInput.Left) != 0) MoveSelection(-1, 0);
                    else if ((b & XInput.Right) != 0) MoveSelection(1, 0);
                    else if ((b & XInput.Up) != 0) MoveSelection(0, -1);
                    else if ((b & XInput.Down) != 0) MoveSelection(0, 1);
                }
                if ((pressed & XInput.A) != 0) Confirm();
                if ((pressed & XInput.B) != 0) Back();
                if ((pressed & (XInput.X | XInput.Start)) != 0)
                {
                    var g = drawerGame ?? selectedGame ?? heroGame;
                    if (g != null && dialog == null) Play(g);
                }
                if ((pressed & XInput.Y) != 0)
                {
                    var g = drawerGame ?? selectedGame;
                    if (g != null) ToggleFavorite(g);
                }
                if ((pressed & (XInput.LB | XInput.RB)) != 0 && dialog == null)
                {
                    if (drawerGame != null) CloseDrawer();
                    int idx = Array.IndexOf(MainNavs, nav);
                    if (idx < 0) idx = 0;
                    idx = (idx + ((pressed & XInput.RB) != 0 ? 1 : MainNavs.Length - 1)) % MainNavs.Length;
                    SelectNav(MainNavs[idx]);
                }
                prev = b;
            };
            padTimer.Start();
        }

        // ================================================================ Drawer

        void WireDrawer()
        {
            var drawer = F<Border>("Drawer");
            drawer.RenderTransform = new TranslateTransform(520, 0);
            F<Border>("DrawerDim").MouseLeftButtonDown += (s, e) => CloseDrawer();
            WindowChrome.SetIsHitTestVisibleInChrome(F<Border>("DrawerDim"), true);
            F<Button>("DrawerClose").Click += (s, e) => CloseDrawer();
            F<Button>("DrawerPlay").Click += (s, e) => { if (drawerGame != null) Play(drawerGame); };
            F<Button>("DrawerFolder").Click += (s, e) => { if (drawerGame != null) Try(() => Actions.OpenFolder(drawerGame)); };
            F<Button>("DrawerPlatform").Click += (s, e) => { if (drawerGame != null) Try(() => Actions.OpenPlatform(drawerGame)); };
            F<Button>("DrawerUninstall").Click += (s, e) => { if (drawerGame != null) AskUninstall(drawerGame); };
            F<Button>("DrawerFav").Click += (s, e) => { if (drawerGame != null) ToggleFavorite(drawerGame); };
            F<Button>("DrawerCollect").Click += (s, e) => { if (drawerGame != null) ChooseCollections(drawerGame); };
            F<Button>("DrawerCover").Click += (s, e) => { if (drawerGame != null) ChangeCover(drawerGame); };
            F<Button>("DrawerMove").Click += (s, e) => { if (drawerGame != null) AskMove(drawerGame); };
        }

        void OpenDrawer(Game g)
        {
            drawerGame = g;
            g.RefreshPlaytime();
            var layer = F<Grid>("DrawerLayer");
            var drawer = F<Border>("Drawer");
            drawer.DataContext = g;
            layer.Visibility = Visibility.Visible;
            Animate(F<Border>("DrawerDim"), UIElement.OpacityProperty, 1, 200);
            Animate(drawer.RenderTransform, TranslateTransform.XProperty, 0, 280);
        }

        void CloseDrawer()
        {
            drawerGame = null;
            var layer = F<Grid>("DrawerLayer");
            var drawer = F<Border>("Drawer");
            Animate(F<Border>("DrawerDim"), UIElement.OpacityProperty, 0, 180);
            Animate(drawer.RenderTransform, TranslateTransform.XProperty, 520, 220, () =>
            {
                if (drawerGame == null) layer.Visibility = Visibility.Collapsed;
            });
        }

        void ToggleFavorite(Game g)
        {
            g.IsFavorite = !g.IsFavorite;
            Store.Data.Favorites.Remove(g.Id);
            if (g.IsFavorite) Store.Data.Favorites.Add(g.Id);
            Store.Save();
            UpdateCounts();
            ApplyFilter();
            Toast(g.IsFavorite ? "" : "", g.IsFavorite ? g.Title + " ist jetzt ein Favorit" : g.Title + " ist kein Favorit mehr");
        }

        // ============================================================ Sammlungen

        void RefreshCollectionsNav()
        {
            var cols = Store.Data.Collections.Select(c => new NavCollection
            {
                Name = c.Name,
                Count = c.GameIds.Count(id => all.Any(g => g.Id == id && (S.ShowDemos || !g.IsDemo))),
            }).ToList();
            var ic = F<ItemsControl>("CollectionNav");
            ic.ItemsSource = cols;
            F<TextBlock>("CollectionHint").Visibility = cols.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // Aktive Sammlung nach dem Neuaufbau wieder markieren.
            if (nav.StartsWith("col:"))
                ic.Dispatcher.BeginInvoke(new Action(() => SelectNav(nav)), DispatcherPriority.Loaded);
        }

        void NewCollection(Game addTo)
        {
            ShowDialog(new DialogSpec
            {
                Glyph = "", Title = "Neue Sammlung", Text = "Gib der Sammlung einen Namen, z. B. „Mit Freunden“ oder „Story-Spiele“.",
                Input = true, InputText = "", OkText = "Anlegen",
                Ok = () =>
                {
                    var name = F<TextBox>("DialogInput").Text.Trim();
                    if (name.Length == 0) return;
                    var col = Store.Data.Collections.FirstOrDefault(c => c.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
                    if (col == null) { col = new Collection { Name = name }; Store.Data.Collections.Add(col); }
                    if (addTo != null && !col.GameIds.Contains(addTo.Id)) { col.GameIds.Add(addTo.Id); addTo.RefreshPlaytime(); }
                    Store.Save();
                    RefreshCollectionsNav();
                    Toast("", addTo != null ? addTo.Title + " → „" + name + "“" : "Sammlung „" + name + "“ angelegt");
                },
            });
        }

        void ChooseCollections(Game g)
        {
            if (Store.Data.Collections.Count == 0) { NewCollection(g); return; }
            var choices = Store.Data.Collections.Select(c => new ChoiceItem
            {
                Text = c.Name, Detail = c.GameIds.Count + (c.GameIds.Count == 1 ? " Spiel" : " Spiele"),
                Value = c, IsChosen = c.GameIds.Contains(g.Id),
            }).ToList();
            ShowDialog(new DialogSpec
            {
                Glyph = "", Title = g.Title + " in Sammlungen", Text = "Wähle, in welchen Sammlungen das Spiel erscheinen soll.",
                Choices = choices, OkText = "Speichern", AltText = "Neue Sammlung",
                Alt = () => NewCollection(g),
                Ok = () =>
                {
                    foreach (var ch in choices)
                    {
                        var c = (Collection)ch.Value;
                        c.GameIds.Remove(g.Id);
                        if (ch.IsChosen) c.GameIds.Add(g.Id);
                    }
                    Store.Save();
                    g.RefreshPlaytime();
                    RefreshCollectionsNav();
                    ApplyFilter();
                },
            });
        }

        void EditCollection(string name)
        {
            var col = Store.Data.Collections.FirstOrDefault(c => c.Name == name);
            if (col == null) return;
            ShowDialog(new DialogSpec
            {
                Glyph = "", Title = "Sammlung bearbeiten", Text = "Neuer Name für „" + name + "“ – oder die Sammlung löschen (die Spiele bleiben installiert).",
                Input = true, InputText = name, OkText = "Umbenennen", AltText = "Löschen",
                Ok = () =>
                {
                    var n = F<TextBox>("DialogInput").Text.Trim();
                    if (n.Length == 0) return;
                    bool wasActive = nav == "col:" + col.Name;
                    col.Name = n;
                    Store.Save();
                    if (wasActive) nav = "col:" + n;
                    RefreshCollectionsNav();
                    ApplyFilter();
                },
                Alt = () =>
                {
                    Store.Data.Collections.Remove(col);
                    Store.Save();
                    RefreshCollectionsNav();
                    if (nav == "col:" + col.Name) SelectNav("all");
                    Toast("", "Sammlung „" + col.Name + "“ gelöscht");
                },
            });
        }

        // ================================================================ Cover

        void ChangeCover(Game g)
        {
            Action pick = () =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Cover für " + g.Title + " wählen (am besten hochkant, z. B. 600×900)",
                    Filter = "Bilder|*.jpg;*.jpeg;*.png;*.bmp;*.webp|Alle Dateien|*.*",
                };
                if (dlg.ShowDialog(w) != true) return;
                try
                {
                    Directory.CreateDirectory(Store.CoverDir);
                    var safe = string.Join("_", g.Id.Split(System.IO.Path.GetInvalidFileNameChars()));
                    var target = System.IO.Path.Combine(Store.CoverDir, safe + "-" + DateTime.Now.Ticks + System.IO.Path.GetExtension(dlg.FileName));
                    File.Copy(dlg.FileName, target, true);
                    string oldCustom;
                    if (Store.Data.CustomCovers.TryGetValue(g.Id, out oldCustom)) { try { File.Delete(oldCustom); } catch { } }
                    Store.Data.CustomCovers[g.Id] = target;
                    Store.Save();
                    ApplyCover(g, target);
                    Toast("", "Neues Cover für " + g.Title);
                }
                catch (Exception ex) { Toast("", "Bild konnte nicht übernommen werden: " + ex.Message); }
            };

            if (!Store.Data.CustomCovers.ContainsKey(g.Id)) { pick(); return; }
            ShowDialog(new DialogSpec
            {
                Glyph = "", Title = "Cover von " + g.Title, Text = "Du hast für dieses Spiel ein eigenes Cover festgelegt.",
                OkText = "Anderes Bild wählen", AltText = "Original wiederherstellen",
                Ok = pick,
                Alt = () =>
                {
                    string custom = Store.Data.CustomCovers[g.Id];
                    Store.Data.CustomCovers.Remove(g.Id);
                    Store.Save();
                    try { File.Delete(custom); } catch { }
                    lastScan = DateTime.MinValue;
                    g.CoverImage = null;
                    Rescan();
                },
            });
        }

        void ApplyCover(Game g, string path)
        {
            g.CoverPath = path;
            Task.Run(() =>
            {
                var img = ImageLoader.Load(path, 360);
                var accent = ColorUtil.Dominant(img as BitmapSource);
                w.Dispatcher.BeginInvoke(new Action(() =>
                {
                    g.CoverImage = img;
                    if (accent.HasValue) g.SetAccent(ColorUtil.Hex(accent.Value));
                    UpdateAmbient();
                }));
            });
        }

        // ============================================================ Verschieben

        void AskMove(Game g)
        {
            if (g.Platform != Platform.Steam) return;
            var current = SteamMover.LibraryOf(g);
            var targets = SteamMover.Libraries().Where(l => !l.Equals(current, StringComparison.OrdinalIgnoreCase)).ToList();
            if (targets.Count == 0)
            {
                ShowDialog(new DialogSpec
                {
                    Glyph = "", Title = "Keine zweite Steam-Bibliothek", HideCancel = true,
                    Text = "Lege in Steam unter Einstellungen → Speicher eine Bibliothek auf einem anderen Laufwerk an, dann kannst du Spiele hierher verschieben.",
                });
                return;
            }

            var choices = targets.Select(t =>
            {
                long free = 0;
                try { free = new DriveInfo(System.IO.Path.GetPathRoot(t)).AvailableFreeSpace; } catch { }
                return new ChoiceItem { Text = t, Detail = Game.FormatBytes(free) + " frei", Value = t };
            }).ToList();
            choices[0].IsChosen = true;

            ShowDialog(new DialogSpec
            {
                Glyph = "", Title = g.Title + " verschieben",
                Text = "Aktuell: " + current + "  (" + g.SizeText + ")\nWohin soll das Spiel? Steam wird dafür kurz beendet. Erst nach erfolgreicher Kopie wird das Original gelöscht.",
                Choices = choices, SingleChoice = true, OkText = "Verschieben",
                Ok = () =>
                {
                    var target = choices.FirstOrDefault(c => c.IsChosen);
                    if (target != null) StartMove(g, (string)target.Value);
                },
            });
        }

        void StartMove(Game g, string targetLib)
        {
            dialogCts = new CancellationTokenSource();
            var ct = dialogCts.Token;
            ShowDialog(new DialogSpec
            {
                Glyph = "", Title = g.Title + " wird verschoben …",
                Text = "Nach " + targetLib + ". Du kannst Nexus währenddessen weiter benutzen – nur nicht schließen.",
                OkText = null, CancelText = "Abbrechen",
            });
            F<StackPanel>("DialogProgress").Visibility = Visibility.Visible;
            F<ProgressBar>("DialogBar").Value = 0;

            Task.Run(() =>
            {
                if (SteamMover.SteamRunning())
                {
                    w.Dispatcher.BeginInvoke(new Action(() => F<TextBlock>("DialogProgressFile").Text = "Steam wird beendet …"));
                    Actions.Shell("steam://exit");
                    for (int i = 0; i < 60 && SteamMover.SteamRunning(); i++) { ct.ThrowIfCancellationRequested(); Thread.Sleep(500); }
                    if (SteamMover.SteamRunning()) throw new InvalidOperationException("Steam ließ sich nicht beenden. Bitte Steam schließen und erneut versuchen.");
                }
                DateTime lastUi = DateTime.MinValue;
                SteamMover.Move(g, targetLib, (p, file) =>
                {
                    if ((DateTime.Now - lastUi).TotalMilliseconds < 100 && p < 1) return;
                    lastUi = DateTime.Now;
                    w.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        F<ProgressBar>("DialogBar").Value = p * 100;
                        F<TextBlock>("DialogProgressPct").Text = (p * 100).ToString("N0") + " %";
                        F<TextBlock>("DialogProgressFile").Text = file;
                    }));
                }, ct);
            }, ct).ContinueWith(t =>
            {
                dialogCts = null;
                HideDialog();
                if (t.IsCanceled || (t.Exception != null && t.Exception.InnerException is OperationCanceledException))
                    Toast("", "Verschieben abgebrochen – das Original ist unverändert");
                else if (t.IsFaulted)
                    ShowDialog(new DialogSpec
                    {
                        Glyph = "", IconColor = "#FF8A95", IconBg = "#26FF5C6C", HideCancel = true,
                        Title = "Verschieben fehlgeschlagen", Text = t.Exception.InnerException.Message + "\n\nDas Original ist unverändert.",
                    });
                else
                {
                    Toast("", g.Title + " liegt jetzt in " + targetLib + " – Steam erkennt es beim nächsten Start");
                    CloseDrawer();
                    lastScan = DateTime.MinValue;
                    Rescan();
                    LoadSystem();
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        // ================================================================ Dialog

        void WireDialog()
        {
            F<Button>("DialogCancel").Click += (s, e) => DialogCancel();
            F<Button>("DialogOk").Click += (s, e) => DialogConfirm();
            F<Button>("DialogAlt").Click += (s, e) =>
            {
                var a = dialog == null ? null : dialog.Alt;
                HideDialog();
                if (a != null) a();
            };
            F<ItemsControl>("DialogChoices").AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((s, e) =>
            {
                // Einfachauswahl: nur ein Haken gleichzeitig.
                if (dialog == null || !dialog.SingleChoice) return;
                var cb = e.OriginalSource as CheckBox;
                var chosen = cb == null ? null : cb.DataContext as ChoiceItem;
                if (chosen == null) return;
                foreach (var c in dialog.Choices) if (c != chosen) c.IsChosen = false;
            }));
        }

        void ShowDialog(DialogSpec d)
        {
            dialog = d;
            F<TextBlock>("DialogIcon").Text = d.Glyph;
            F<TextBlock>("DialogIcon").Foreground = Game.Frozen(d.IconColor);
            F<Border>("DialogIconBg").Background = Game.Frozen(d.IconBg);
            F<TextBlock>("DialogTitle").Text = d.Title;
            F<TextBlock>("DialogText").Text = d.Text ?? "";
            F<TextBlock>("DialogText").Visibility = string.IsNullOrEmpty(d.Text) ? Visibility.Collapsed : Visibility.Visible;

            var input = F<TextBox>("DialogInput");
            input.Visibility = d.Input ? Visibility.Visible : Visibility.Collapsed;
            input.Text = d.InputText ?? "";

            F<ScrollViewer>("DialogChoicesHost").Visibility = d.Choices != null ? Visibility.Visible : Visibility.Collapsed;
            F<ItemsControl>("DialogChoices").ItemsSource = d.Choices;
            F<StackPanel>("DialogProgress").Visibility = Visibility.Collapsed;
            F<TextBlock>("DialogProgressFile").Text = "";
            F<TextBlock>("DialogProgressPct").Text = "";

            var ok = F<Button>("DialogOk");
            ok.Visibility = d.OkText == null ? Visibility.Collapsed : Visibility.Visible;
            ok.Content = d.OkText;
            ok.Style = (Style)w.FindResource(d.Danger ? "DangerSolidBtn" : "PrimaryBtn");
            ok.Height = 42; ok.FontSize = 14; ok.Padding = new Thickness(20, 0, 20, 0);

            var cancel = F<Button>("DialogCancel");
            cancel.Visibility = d.HideCancel ? Visibility.Collapsed : Visibility.Visible;
            cancel.Content = d.CancelText;
            if (d.HideCancel && d.OkText == "OK") ok.Content = "Verstanden";

            var alt = F<Button>("DialogAlt");
            alt.Visibility = d.AltText == null ? Visibility.Collapsed : Visibility.Visible;
            alt.Content = d.AltText;

            var layer = F<Grid>("DialogLayer");
            layer.Visibility = Visibility.Visible;
            FadeIn(layer);
            if (d.Input) layer.Dispatcher.BeginInvoke(new Action(() => { input.Focus(); input.SelectAll(); }), DispatcherPriority.Input);
        }

        void DialogConfirm()
        {
            if (dialog == null || dialog.OkText == null) return;
            var a = dialog.Ok;
            HideDialog();
            if (a != null) a();
        }

        void DialogCancel()
        {
            if (dialogCts != null) { dialogCts.Cancel(); return; }
            HideDialog();
        }

        void HideDialog()
        {
            dialog = null;
            F<Grid>("DialogLayer").Visibility = Visibility.Collapsed;
        }

        void AskUninstall(Game g)
        {
            string how;
            switch (g.Platform)
            {
                case Platform.Riot: how = "Der Riot Client öffnet sich und fragt noch einmal nach – bestätige dort mit „Deinstallieren“."; break;
                case Platform.Steam: how = "Steam öffnet sich und fragt noch einmal nach – bestätige dort mit „Deinstallieren“."; break;
                default: how = "Der Epic Games Launcher öffnet sich – entferne das Spiel dort über die Bibliothek."; break;
            }
            ShowDialog(new DialogSpec
            {
                Glyph = "", IconColor = "#FF8A95", IconBg = "#26FF5C6C", Danger = true,
                Title = g.Title + " entfernen?",
                Text = "Die Spieldateien (" + g.SizeText + ") werden von deinem PC gelöscht. Dein Account und dein Fortschritt bleiben erhalten.\n\n" + how,
                OkText = "Entfernen",
                Ok = () =>
                {
                    if (Try(() => Actions.Uninstall(g)))
                    {
                        CloseDrawer();
                        Toast("", "Deinstallation von " + g.Title + " gestartet");
                    }
                },
            });
        }

        // ================================================================ System

        void WireSystem()
        {
            F<Button>("DriverBtn").Click += (s, e) => Try(() => Actions.CheckDriverUpdates(sys));
            F<Button>("CleanMgrBtn").Click += (s, e) => Try(() => Actions.Shell("cleanmgr.exe"));
            F<ItemsControl>("CleanList").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                var b = e.OriginalSource as Button;
                var item = b == null ? null : b.DataContext as CleanItem;
                if (item != null) AskClean(item);
            }));
        }

        void LoadSystem()
        {
            Task.Run(() => SystemInfo.Read()).ContinueWith(t =>
            {
                if (t.IsFaulted) return;
                sys = t.Result;
                RenderSidebarGpu();
                RenderDriveWarning();
                if (nav == "system") RenderSystem();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>Bewertet den Treiber nach Alter: unter 60 Tagen aktuell, über 120 Tagen veraltet.</summary>
        static void DriverRating(SystemSnapshot s, out string text, out string color)
        {
            if (s.DriverAgeDays < 0) { text = "Unbekannt"; color = "#9AA3B5"; }
            else if (s.DriverAgeDays <= 60) { text = "Aktuell"; color = "#3DDC97"; }
            else if (s.DriverAgeDays <= 120) { text = "Update empfohlen"; color = "#FFB547"; }
            else { text = "Veraltet"; color = "#FF5C6C"; }
        }

        void RenderSidebarGpu()
        {
            if (sys == null) return;
            string text, color;
            DriverRating(sys, out text, out color);
            F<TextBlock>("SideGpuName").Text = sys.GpuName.Replace("NVIDIA ", "");
            F<TextBlock>("SideGpuStatus").Text = "Treiber " + sys.DriverVersion + " · " + text;
            F<Ellipse>("SideGpuDot").Fill = Game.Frozen(color);
        }

        void RenderDriveWarning()
        {
            if (sys == null) return;
            DriveInfo worst = null;
            foreach (var d in sys.Drives)
            {
                try
                {
                    bool low = d.AvailableFreeSpace < 10L * 1073741824 || d.AvailableFreeSpace < d.TotalSize / 20;
                    if (low && (worst == null || d.AvailableFreeSpace < worst.AvailableFreeSpace)) worst = d;
                }
                catch { }
            }
            var banner = F<Border>("DriveWarning");
            banner.Visibility = worst != null ? Visibility.Visible : Visibility.Collapsed;
            F<Ellipse>("SystemWarnDot").Visibility = banner.Visibility;
            if (worst != null)
                F<TextBlock>("DriveWarningTitle").Text = "Laufwerk " + worst.Name.TrimEnd('\\') + " ist fast voll – nur noch " + Game.FormatBytes(worst.AvailableFreeSpace) + " frei";
        }

        void RenderSystem()
        {
            if (sys != null)
            {
                string text, color;
                DriverRating(sys, out text, out color);
                F<TextBlock>("GpuName").Text = sys.GpuName;
                F<TextBlock>("GpuVram").Text = sys.GpuVram;
                F<TextBlock>("DriverVersion").Text = sys.DriverVersion;
                F<TextBlock>("DriverDate").Text = sys.DriverAgeDays < 0 ? "" :
                    "vom " + sys.DriverDateText + " · " + (sys.DriverAgeDays == 1 ? "1 Tag" : sys.DriverAgeDays + " Tage") + " alt";
                F<TextBlock>("DriverStatus").Text = text;
                F<TextBlock>("DriverStatus").Foreground = Game.Frozen(color);
                F<Ellipse>("DriverDot").Fill = Game.Frozen(color);
                F<Border>("DriverPill").Background = Game.Frozen("#22" + color.Substring(1));

                F<TextBlock>("CpuName").Text = sys.CpuName;
                F<TextBlock>("CpuDetail").Text = sys.CpuDetail;
                F<TextBlock>("RamTotal").Text = sys.RamTotal;
                F<TextBlock>("RamDetail").Text = sys.RamDetail;
                F<ProgressBar>("RamBar").Value = sys.RamPercent * 100;
                F<TextBlock>("OsName").Text = sys.OsName;
                F<TextBlock>("OsDetail").Text = sys.OsDetail;
                F<TextBlock>("VgState").Text = sys.VanguardState;
                F<TextBlock>("VgDetail").Text = sys.VanguardDetail.Length > 0 ? sys.VanguardDetail : "Wird nur für VALORANT benötigt.";
                F<Ellipse>("VgDot").Fill = Game.Frozen(sys.VanguardOk ? "#3DDC97" : (sys.VanguardState == "Nicht installiert" ? "#646D80" : "#FFB547"));

                F<ItemsControl>("DriveList").ItemsSource = sys.Drives.Select(d =>
                {
                    long used = d.TotalSize - d.TotalFreeSpace;
                    double pct = d.TotalSize > 0 ? used * 100.0 / d.TotalSize : 0;
                    var root = d.RootDirectory.FullName;
                    var onDrive = all.Where(g => g.InstallPath != null && g.InstallPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)).ToList();
                    long gameBytes = onDrive.Where(g => g.SizeBytes > 0).Sum(g => g.SizeBytes);
                    return new DriveItem
                    {
                        Name = d.Name.TrimEnd('\\'),
                        Label = string.IsNullOrEmpty(d.VolumeLabel) ? "Lokaler Datenträger" : d.VolumeLabel,
                        Percent = pct,
                        FreeText = Game.FormatBytes(d.TotalFreeSpace) + " frei",
                        UsedText = Game.FormatBytes(used) + " von " + Game.FormatBytes(d.TotalSize) + " belegt",
                        GamesText = onDrive.Count == 0 ? "" : onDrive.Count + (onDrive.Count == 1 ? " Spiel" : " Spiele") + " · " + Game.FormatBytes(gameBytes),
                        BarBrush = Game.Frozen(pct > 90 ? "#FF5C6C" : pct > 75 ? "#FFB547" : "#6C7BFF"),
                    };
                }).ToList();
            }

            var sized = all.Where(g => g.SizeBytes > 0).OrderByDescending(g => g.SizeBytes).ToList();
            long max = sized.Count > 0 ? sized[0].SizeBytes : 1;
            F<ItemsControl>("StorageList").ItemsSource = sized.Take(8).Select(g => new StorageItem
            {
                Title = g.Title,
                SizeText = g.SizeText,
                Percent = g.SizeBytes * 100.0 / max,
                AccentBrush = g.AccentBrush,
                PlatformName = g.PlatformName,
            }).ToList();
            F<TextBlock>("StorageTotal").Text = sized.Count > 0 ? "· insgesamt " + Game.FormatBytes(sized.Sum(g => g.SizeBytes)) : "";
        }

        void LoadCleaner()
        {
            Task.Run(() =>
            {
                var items = Cleaner.Candidates();
                foreach (var i in items) i.SizeBytes = Cleaner.Measure(i);
                return items.Where(i => i.SizeBytes > 20L * 1048576).OrderByDescending(i => i.SizeBytes).ToList();
            }).ContinueWith(t =>
            {
                if (t.IsFaulted) return;
                cleanItems = t.Result;
                F<ItemsControl>("CleanList").ItemsSource = cleanItems;
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        void AskClean(CleanItem item)
        {
            ShowDialog(new DialogSpec
            {
                Glyph = item.Glyph, IconColor = "#FF8A95", IconBg = "#26FF5C6C", Danger = true,
                Title = item.Title + " löschen?",
                Text = item.SizeText + " werden endgültig gelöscht (nicht über den Papierkorb, damit der Platz wirklich frei wird).\n\n" + item.Description,
                OkText = "Endgültig löschen",
                Ok = () =>
                {
                    Toast("", item.Title + " wird gelöscht …");
                    Task.Run(() => Cleaner.Clean(item)).ContinueWith(t =>
                    {
                        int failed = t.IsFaulted ? 1 : t.Result;
                        if (failed > 0 && item.Protected)
                        {
                            var folder = item.Folders.FirstOrDefault(f => Directory.Exists(f) && Directory.EnumerateFileSystemEntries(f).Any());
                            if (folder != null) Try(() => Actions.Shell("explorer.exe", "\"" + folder + "\""));
                            ShowDialog(new DialogSpec
                            {
                                Glyph = "", HideCancel = true, Title = "Windows schützt diesen Ordner",
                                Text = "Der „Überwachte Ordnerzugriff“ von Windows Defender lässt nur den Explorer im Videos-Ordner löschen. Ich habe ihn dir geöffnet:\n\nStrg + A  →  Umschalt + Entf  →  „Ja“",
                            });
                        }
                        else if (failed > 0) Toast("", "Aufgeräumt – " + failed + " Dateien waren gerade in Benutzung und bleiben");
                        else Toast("", item.Title + " gelöscht");
                        LoadCleaner();
                        LoadSystem();
                    }, TaskScheduler.FromCurrentSynchronizationContext());
                },
            });
        }

        // ============================================================ Statistiken

        void RenderStats()
        {
            FlushPlaytime();
            var today = DateTime.Today;
            var weekStart = today.AddDays(-6);
            var ids = Store.Data.Playtime.Keys.ToList();
            Func<string, Game> find = id => all.FirstOrDefault(g => g.Id == id);

            int weekTotal = ids.Sum(id => Store.SecondsSince(id, weekStart));
            int todayTotal = ids.Sum(id => Store.SecondsOn(id, today));
            int prevWeek = 0;
            for (var d = weekStart.AddDays(-7); d < weekStart; d = d.AddDays(1)) prevWeek += ids.Sum(id => Store.SecondsOn(id, d));

            F<TextBlock>("StatWeek").Text = Store.FormatDuration(weekTotal);
            F<TextBlock>("StatWeekSub").Text = prevWeek > 0
                ? (weekTotal >= prevWeek ? "▲ " : "▼ ") + Store.FormatDuration(Math.Abs(weekTotal - prevWeek)) + " gegenüber der Vorwoche"
                : "Letzte 7 Tage";
            F<TextBlock>("StatToday").Text = Store.FormatDuration(todayTotal);
            var running = all.Where(g => g.IsRunning).Select(g => g.Title).ToList();
            F<TextBlock>("StatTodaySub").Text = running.Count > 0 ? "Läuft gerade: " + string.Join(", ", running) : today.ToString("dddd, d. MMMM", Game.De);

            var weekByGame = ids.Select(id => new { Id = id, Secs = Store.SecondsSince(id, weekStart) })
                                .Where(x => x.Secs > 0).OrderByDescending(x => x.Secs).ToList();
            if (weekByGame.Count > 0)
            {
                var top = find(weekByGame[0].Id);
                F<TextBlock>("StatTop").Text = top != null ? top.Title : "Entferntes Spiel";
                F<TextBlock>("StatTopSub").Text = Store.FormatDuration(weekByGame[0].Secs) + " in 7 Tagen";
            }
            else { F<TextBlock>("StatTop").Text = "–"; F<TextBlock>("StatTopSub").Text = "Noch keine Daten"; }

            // 7-Tage-Balken
            var days = Enumerable.Range(0, 7).Select(i => weekStart.AddDays(i)).ToList();
            var perDay = days.Select(d => ids.Sum(id => Store.SecondsOn(id, d))).ToList();
            int maxDay = Math.Max(1, perDay.Max());
            F<ItemsControl>("WeekChart").ItemsSource = days.Select((d, i) => new DayBar
            {
                Label = d == today ? "Heute" : d.ToString("ddd", Game.De).TrimEnd('.'),
                ValueText = perDay[i] > 0 ? (perDay[i] / 3600.0).ToString(perDay[i] >= 36000 ? "N0" : "N1", Game.De) + " h" : "",
                BarHeight = perDay[i] == 0 ? 0 : Math.Max(6, perDay[i] * 150.0 / maxDay),
                BarBrush = Game.Frozen(d == today ? "#8E9AFF" : "#4A55B8"),
                LabelWeight = d == today ? FontWeights.Bold : FontWeights.Normal,
            }).ToList();

            int maxWeek = weekByGame.Count > 0 ? weekByGame[0].Secs : 1;
            F<ItemsControl>("WeekGames").ItemsSource = weekByGame.Take(8).Select(x =>
            {
                var g = find(x.Id);
                return new StorageItem
                {
                    Title = g != null ? g.Title : "Entferntes Spiel",
                    SizeText = Store.FormatDuration(x.Secs),
                    Percent = x.Secs * 100.0 / maxWeek,
                    AccentBrush = g != null ? g.AccentBrush : Game.Frozen("#646D80"),
                };
            }).ToList();
            F<TextBlock>("WeekGamesEmpty").Visibility = weekByGame.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var allTime = all.Select(g => new { G = g, Secs = Math.Max(Store.SecondsTotal(g.Id), g.SteamMinutes * 60) })
                             .Where(x => x.Secs > 0).OrderByDescending(x => x.Secs).Take(10).ToList();
            int maxAll = allTime.Count > 0 ? allTime[0].Secs : 1;
            F<ItemsControl>("AllTimeGames").ItemsSource = allTime.Select(x => new StorageItem
            {
                Title = x.G.Title,
                SizeText = Store.FormatDuration(x.Secs),
                Percent = x.Secs * 100.0 / maxAll,
                AccentBrush = x.G.AccentBrush,
            }).ToList();
        }

        // ============================================================ Einstellungen

        void WireSettings()
        {
            F<TextBlock>("DataPathText").Text = Store.Dir;
            Bind("SetAutostart", () => S.Autostart, v =>
            {
                S.Autostart = v;
                if (!Try(() => Store.SetAutostart(v))) S.Autostart = !v;
            });
            Bind("SetTray", () => S.CloseToTray, v => S.CloseToTray = v);
            Bind("SetDemos", () => S.ShowDemos, v => { S.ShowDemos = v; UpdateCounts(); });
            Bind("SetColors", () => S.DynamicColors, v => { S.DynamicColors = v; UpdateAmbient(); });
            Bind("SetController", () => S.Controller, v => { S.Controller = v; if (!v) Select(null); });
            Bind("SetDiscord", () => S.DiscordEnabled, v =>
            {
                S.DiscordEnabled = v;
                discordShown = null;
                if (v && string.IsNullOrWhiteSpace(S.DiscordAppId)) Toast("", "Trage noch die Discord Application ID ein");
                UpdateDiscord();
            });
            // Beim Tippen/Einfügen speichern – nicht erst, wenn das Feld den Fokus verliert.
            var id = F<TextBox>("SetDiscordId");
            var saveId = new DispatcherTimerLite(w.Dispatcher, 600, () =>
            {
                var v = new string(id.Text.Where(char.IsDigit).ToArray());
                if (v == (S.DiscordAppId ?? "")) return;
                S.DiscordAppId = v;
                if (v.Length > 0 && !S.DiscordEnabled) { S.DiscordEnabled = true; F<CheckBox>("SetDiscord").IsChecked = true; }
                Store.Save();
                discordShown = null;
                UpdateDiscord();
                if (v.Length > 0) Toast("", "Discord-ID gespeichert – Status ist aktiv");
            });
            id.TextChanged += (s, e) => saveId.Kick();
            F<Button>("DiscordPortalBtn").Click += (s, e) => Try(() => Actions.Shell("https://discord.com/developers/applications"));
            F<Button>("OpenDataBtn").Click += (s, e) => { Directory.CreateDirectory(Store.Dir); Try(() => Actions.Shell("explorer.exe", "\"" + Store.Dir + "\"")); };
        }

        void Bind(string name, Func<bool> get, Action<bool> set)
        {
            var cb = F<CheckBox>(name);
            RoutedEventHandler h = (s, e) => { set(cb.IsChecked == true); Store.Save(); if (IsLibraryNav(nav)) ApplyFilter(); };
            cb.Checked += h;
            cb.Unchecked += h;
            cb.Tag = get;
        }

        void RenderSettings()
        {
            // Schalter auf die gespeicherten Werte setzen (der Handler schreibt dabei nur denselben Wert zurück).
            foreach (var n in new[] { "SetAutostart", "SetTray", "SetDemos", "SetColors", "SetController", "SetDiscord" })
            {
                var cb = F<CheckBox>(n);
                var get = cb.Tag as Func<bool>;
                if (get != null && cb.IsChecked != get()) cb.IsChecked = get();
            }
            F<TextBox>("SetDiscordId").Text = S.DiscordAppId ?? "";
        }

        // ======================================================= Laufende Spiele

        void PollRunning()
        {
            List<Game> snapshot = null;
            HashSet<string> running;
            try
            {
                w.Dispatcher.Invoke(new Action(() => snapshot = all.ToList()));
                if (snapshot == null || snapshot.Count == 0) return;
                running = ProcessMonitor.RunningGameIds(snapshot);
            }
            catch { return; }
            w.Dispatcher.BeginInvoke(new Action(() =>
            {
                bool changed = false;
                var now = DateTime.UtcNow;
                int elapsed = (int)Math.Min(30, (now - lastPoll).TotalSeconds);
                lastPoll = now;

                foreach (var g in all)
                {
                    bool r = running.Contains(g.Id);
                    if (r) Store.AddPlaytime(g.Id, elapsed);
                    if (g.IsRunning == r) continue;
                    g.IsRunning = r;
                    changed = true;
                    if (r) sessionStart[g.Id] = now;
                    else
                    {
                        DateTime start;
                        if (sessionStart.TryGetValue(g.Id, out start))
                        {
                            sessionStart.Remove(g.Id);
                            if (tray != null && (now - start).TotalMinutes >= 5)
                                tray.Balloon(g.Title + " beendet", "Gespielt: " + Store.FormatDuration((int)(now - start).TotalSeconds));
                        }
                        g.LastPlayed = now;
                    }
                    g.RefreshPlaytime();
                }
                if ((now - lastSave).TotalSeconds > 60) { Store.Save(); lastSave = now; }
                if (changed)
                {
                    ApplyFilter();
                    UpdateDiscord();
                    if (nav == "stats") RenderStats();
                }
            }));
        }

        void FlushPlaytime() { Store.Save(); lastSave = DateTime.UtcNow; }

        DateTime menuSince = DateTime.UtcNow;

        /// <summary>Discord: laufendes Spiel hat Vorrang, sonst „in der Bibliothek“, solange das Fenster offen ist.</summary>
        void UpdateDiscord()
        {
            if (snapshotMode) return;
            bool on = S.DiscordEnabled && !string.IsNullOrWhiteSpace(S.DiscordAppId);
            var g = all.FirstOrDefault(x => x.IsRunning);
            int count = all.Count(x => S.ShowDemos || !x.IsDemo);
            bool menuOpen = w.IsVisible;

            string want = !on ? "" : g != null ? g.Id : menuOpen ? "menu:" + count : "";
            if (want == discordShown) return;
            discordShown = want;

            if (want.Length == 0) discord.Update(S.DiscordEnabled ? S.DiscordAppId : null, null, null);
            else if (g != null)
            {
                DateTime start;
                discord.Update(S.DiscordAppId, g.Title, sessionStart.TryGetValue(g.Id, out start) ? start : DateTime.UtcNow, DiscordPresence.ExtrasFor(g));
            }
            else
            {
                var extras = new Dictionary<string, object>
                {
                    { "assets", new Dictionary<string, object> { { "large_image", "nexus" }, { "large_text", "Nexus Launcher" } } },
                };
                discord.Update(S.DiscordAppId, "Stöbert in der Bibliothek", menuSince, extras, count + " Spiele");
            }
        }

        // ========================================================== für die Taskleiste

        public List<Game> QuickGames()
        {
            return all.Where(g => S.ShowDemos || !g.IsDemo)
                      .OrderByDescending(g => g.IsFavorite)
                      .ThenByDescending(g => g.LastPlayed ?? DateTime.MinValue)
                      .Take(6).ToList();
        }

        public void PlayFromTray(Game g) { Play(g); }

        // ================================================================ Helfer

        bool Try(Action a)
        {
            try { a(); return true; }
            catch (Exception ex) { Toast("", ex.Message); return false; }
        }

        int toastId;
        void Toast(string glyph, string text)
        {
            var t = F<Border>("Toast");
            F<TextBlock>("ToastIcon").Text = glyph;
            F<TextBlock>("ToastText").Text = text;
            int id = ++toastId;
            Animate(t, UIElement.OpacityProperty, 1, 160);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (s, e) => { timer.Stop(); if (id == toastId) Animate(t, UIElement.OpacityProperty, 0, 300); };
            timer.Start();
        }

        static void Animate(DependencyObject target, DependencyProperty prop, double to, int ms, Action done = null)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            if (done != null) a.Completed += (s, e) => done();
            var ui = target as IAnimatable;
            if (ui != null) ui.BeginAnimation(prop, a);
        }

        static void FadeIn(UIElement el)
        {
            el.Opacity = 0;
            Animate(el, UIElement.OpacityProperty, 1, 260);
        }

        static ImageSource LoadAppIcon()
        {
            try
            {
                using (var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("Nexus.app.png"))
                {
                    if (st == null) return null;
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = st;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch { return null; }
        }

        // =============================================================== Snapshot

        /// <summary>Für Tests: rendert eine Ansicht als PNG und beendet sich (ohne Daten zu verändern).</summary>
        public void SnapshotThenExit(string file, string view)
        {
            w.Loaded += (s, e) =>
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
                bool prepared = false;
                t.Tick += (s2, e2) =>
                {
                    if (!prepared && view != "library")
                    {
                        prepared = true;
                        var first = all.OrderByDescending(g => g.LastPlayed ?? DateTime.MinValue).FirstOrDefault();
                        switch (view)
                        {
                            case "drawer": if (first != null) OpenDrawer(first); break;
                            case "dialog": if (first != null) ChooseCollections(first); break;
                            case "select": MoveSelection(0, 0); MoveSelection(1, 0); break;
                            default: SelectNav(view); break;
                        }
                        t.Interval = TimeSpan.FromSeconds(view == "system" ? 6 : 2);
                        return;
                    }
                    t.Stop();
                    var root = (FrameworkElement)w.Content;
                    var dpi = VisualTreeHelper.GetDpi(root);
                    var rtb = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
                                                     dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                    var bg = new DrawingVisual();
                    using (var dc = bg.RenderOpen())
                        dc.DrawRectangle(w.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                    rtb.Render(bg);
                    rtb.Render(root);
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(rtb));
                    using (var fs = File.Create(file)) enc.Save(fs);
                    Exit();
                };
                t.Start();
            };
        }
    }

    /// <summary>Kleiner Entpreller: führt die Aktion erst aus, wenn eine Weile Ruhe ist.</summary>
    public class DispatcherTimerLite
    {
        readonly DispatcherTimer timer;
        public DispatcherTimerLite(Dispatcher d, int ms, Action action)
        {
            timer = new DispatcherTimer(DispatcherPriority.Normal, d) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (s, e) => { timer.Stop(); action(); };
        }
        public void Kick() { timer.Stop(); timer.Start(); }
    }

    /// <summary>Symbol neben der Uhr mit Schnellstart-Menü.</summary>
    public class Tray : IDisposable
    {
        readonly System.Windows.Forms.NotifyIcon icon;
        readonly MainController ctl;

        public Tray(MainController controller)
        {
            ctl = controller;
            icon = new System.Windows.Forms.NotifyIcon
            {
                Text = "Nexus Launcher",
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location),
                Visible = true,
                ContextMenuStrip = new System.Windows.Forms.ContextMenuStrip(),
            };
            icon.ContextMenuStrip.Opening += (s, e) => BuildMenu();
            icon.MouseClick += (s, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) ctl.ShowFromTray(); };
            BuildMenu();
        }

        void BuildMenu()
        {
            var m = icon.ContextMenuStrip;
            m.Items.Clear();
            var open = new System.Windows.Forms.ToolStripMenuItem("Nexus öffnen", null, (s, e) => ctl.ShowFromTray());
            open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);
            m.Items.Add(open);
            m.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            var games = ctl.QuickGames();
            if (games.Count == 0) m.Items.Add(new System.Windows.Forms.ToolStripMenuItem("Keine Spiele gefunden") { Enabled = false });
            foreach (var g in games)
            {
                var game = g;
                m.Items.Add(new System.Windows.Forms.ToolStripMenuItem((game.IsFavorite ? "★  " : "▶  ") + game.Title + (game.IsRunning ? "  (läuft)" : ""), null,
                    (s, e) => ctl.PlayFromTray(game)));
            }
            m.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            m.Items.Add(new System.Windows.Forms.ToolStripMenuItem("Beenden", null, (s, e) => ctl.Exit()));
        }

        public void Balloon(string title, string text)
        {
            try { icon.ShowBalloonTip(4000, title, text, System.Windows.Forms.ToolTipIcon.None); } catch { }
        }

        public void Dispose()
        {
            icon.Visible = false;
            icon.Dispose();
        }
    }
}
