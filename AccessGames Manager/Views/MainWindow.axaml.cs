using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AccessGamesManager.Misc;
using System.IO;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia;
using Avalonia.Layout;
using System.Linq;
using System.Collections.Generic;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Newtonsoft.Json.Linq;
using Localization = AccessGamesManager.Misc.Localization;

namespace AccessGames_Manager.Views
{
    public partial class MainWindow : Window
    {
        SteamData steamData = new SteamData();
        List<SteamUserEntry> usersList = new List<SteamUserEntry>();
        List<SteamGame> installedGames = new List<SteamGame>();

        private Button? _activeNav;
        private bool _langSyncing = false;
        private Avalonia.Threading.DispatcherTimer? _carouselTimer;

        // ── CDN cover download ────────────────────────────────────────────────────
        private static readonly HttpClient _http = CreateCoverHttpClient();
        private static readonly SemaphoreSlim _coverSemaphore = new(6, 6);
        private static readonly ConcurrentDictionary<string, Task<string?>> _inflightCovers = new();
        private static readonly string _coverCacheDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                         "AccessGamesManager", "coverCache");

        private static HttpClient CreateCoverHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            return client;
        }

        private static bool IsValidImageBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 1024) return false;
            // JPEG: FF D8
            if (bytes[0] == 0xFF && bytes[1] == 0xD8) return true;
            // PNG: 89 50 4E 47
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true;
            // WEBP: RIFF....WEBP
            if (bytes.Length >= 12 &&
                bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
                bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') return true;
            return false;
        }

        private static bool IsValidCachedImage(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.Length < 1024) { File.Delete(path); return false; }
                byte[] header = new byte[12];
                using var fs = File.OpenRead(path);
                int read = fs.Read(header, 0, header.Length);
                if (read < 4) { File.Delete(path); return false; }
                bool ok =
                    (header[0] == 0xFF && header[1] == 0xD8) ||
                    (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47) ||
                    (read >= 12 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F' &&
                     header[8] == 'W' && header[9] == 'E' && header[10] == 'B' && header[11] == 'P');
                if (!ok) { File.Delete(path); return false; }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Downloads the Steam portrait cover (or wide header fallback) for <paramref name="appId"/>
        /// using modern shared.steamstatic.com CDNs and the Steam Store API as final fallback.
        /// Validates image magic bytes and writes atomically to avoid corrupt cache files.
        /// </summary>
        private static Task<string?> DownloadGameCoverAsync(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId))
                return Task.FromResult<string?>(null);

            return _inflightCovers.GetOrAdd(appId, id => FetchGameCoverCoreAsync(id));
        }

        private static async Task<string?> FetchGameCoverCoreAsync(string appId)
        {
            string dest = Path.Combine(_coverCacheDir, $"{appId}.jpg");
            try
            {
                Directory.CreateDirectory(_coverCacheDir);
                if (IsValidCachedImage(dest)) return dest;

                await _coverSemaphore.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (IsValidCachedImage(dest)) return dest;

                    string[] urls =
                    {
                        $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900.jpg",
                        $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900.jpg",
                        $"https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900.jpg",
                        $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/library_600x900.jpg",
                        $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg",
                        $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/header.jpg"
                    };

                    foreach (var url in urls)
                    {
                        if (await TrySaveImageAsync(url, dest).ConfigureAwait(false))
                            return dest;
                    }

                    // Final fallback: Steam Store API header_image (handles hashed/renamed asset URLs)
                    try
                    {
                        string json = await _http.GetStringAsync(
                            $"https://store.steampowered.com/api/appdetails?appids={appId}&filters=basic").ConfigureAwait(false);
                        var obj = JObject.Parse(json);
                        var data = obj[appId]?["data"];
                        string? apiImg = data?["header_image"]?.ToString() ?? data?["capsule_image"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(apiImg) &&
                            await TrySaveImageAsync(apiImg, dest).ConfigureAwait(false))
                        {
                            return dest;
                        }
                    }
                    catch { /* ignore API fallback error */ }
                }
                finally
                {
                    _coverSemaphore.Release();
                }
            }
            catch { /* ignore download failures silently */ }
            finally
            {
                _inflightCovers.TryRemove(appId, out _);
            }
            return null;
        }

        private static async Task<bool> TrySaveImageAsync(string url, string dest)
        {
            try
            {
                byte[] bytes = await _http.GetByteArrayAsync(url).ConfigureAwait(false);
                if (!IsValidImageBytes(bytes)) return false;

                string tmp = dest + $".{Guid.NewGuid():N}.tmp";
                await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
                File.Move(tmp, dest, overwrite: true);
                return true;
            }
            catch { return false; }
        }

        public MainWindow()
        {
            InitializeComponent();
            steamData.mainWindow = this;

            var savedLang = AccountConfigManager.GetLanguage();
            Localization.SetLanguage(savedLang);

            SetNav(NavGames, PageGames);
            RefreshFirewallStatus();
            SyncSettingsToggles();
            SyncLanguageDropdowns();
            ApplyLanguage();
            LoadLauncherPaths();
            LoadGamesTab();

#if DEBUG
            NavDebug.IsVisible = true;
#endif
        }

        private void LoadLauncherPaths()
        {
            var paths = AccountConfigManager.GetLauncherPaths();
            bool changed = false;

            string ubi = LauncherNetworkManager.ResolveUbisoftFolder(paths.UbisoftConnectPath);
            if (!string.IsNullOrWhiteSpace(ubi) && !string.Equals(ubi, paths.UbisoftConnectPath, StringComparison.OrdinalIgnoreCase))
            {
                paths.UbisoftConnectPath = ubi;
                changed = true;
            }

            string epic = LauncherNetworkManager.ResolveEpicFolder(paths.EpicGamesPath);
            if (!string.IsNullOrWhiteSpace(epic) && !string.Equals(epic, paths.EpicGamesPath, StringComparison.OrdinalIgnoreCase))
            {
                paths.EpicGamesPath = epic;
                changed = true;
            }

            string ea = LauncherNetworkManager.ResolveEAFolder(paths.EAPlayPath);
            if (!string.IsNullOrWhiteSpace(ea) && !string.Equals(ea, paths.EAPlayPath, StringComparison.OrdinalIgnoreCase))
            {
                paths.EAPlayPath = ea;
                changed = true;
            }

            if (changed)
                AccountConfigManager.SaveLauncherPaths(paths);

            UbiPathBox.Text = paths.UbisoftConnectPath;
            EpicPathBox.Text = paths.EpicGamesPath;
            EaPathBox.Text = paths.EAPlayPath;
        }

        protected override void OnLoaded(RoutedEventArgs e)
        {
            base.OnLoaded(e);
            HandyControl.Controls.Growl.NotificationManager =
                new Avalonia.Controls.Notifications.WindowNotificationManager(this)
                {
                    Position = Avalonia.Controls.Notifications.NotificationPosition.BottomRight,
                    MaxItems = 4
                };

            // Check for updates in the background â€” never blocks startup
            _ = CheckForUpdatesAsync();
        }

        private async Task CheckForUpdatesAsync()
        {
            var update = await AccessGamesManager.Misc.AutoUpdater.CheckAsync();
            if (update == null) return;

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var dlg = new AccessGamesManager.Misc.UpdateDialog(update);
                await dlg.ShowDialog(this);
            });
        }

        // â”€â”€â”€ LANGUAGE â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private void SyncLanguageDropdowns()
        {
            _langSyncing = true;
            int idx = Localization.Current switch
            {
                AppLanguage.French  => 1,
                AppLanguage.Darija  => 2,
                AppLanguage.Arabic  => 3,
                _                   => 0
            };
            LanguageDropdown.SelectedIndex         = idx;
            LanguageDropdownSettings.SelectedIndex = idx;
            _langSyncing = false;
        }

        private void LanguageDropdown_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (_langSyncing) return;
            ApplyLanguageFromDropdown(LanguageDropdown.SelectedIndex);
        }

        private void LanguageDropdownSettings_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (_langSyncing) return;
            ApplyLanguageFromDropdown(LanguageDropdownSettings.SelectedIndex);
        }

        private void ApplyLanguageFromDropdown(int idx)
        {
            var lang = idx switch { 1 => AppLanguage.French, 2 => AppLanguage.Darija, 3 => AppLanguage.Arabic, _ => AppLanguage.English };
            Localization.SetLanguage(lang);
            AccountConfigManager.SetLanguage(lang);
            SyncLanguageDropdowns();
            ApplyLanguage();
            if (AccountsWrap.Children.Count > 0) LoadAccountCards();
            if (PageGames.IsVisible) LoadGamesTab();
        }

        private void ApplyLanguage()
        {
            var L   = Localization.Get;
            var rtl = Localization.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

            ShowLoginBTN.Content = L("AddNewAccount");
            NavGames.Content    = L("NavGames");
            NavAccounts.Content = L("NavAccounts");
            NavLaunchers.Content = L("NavLaunchers");
            NavSettings.Content = L("NavSettings");

            LibraryTitleTXT.Text    = L("Library");
            RefreshGamesBtn.Content = L("RefreshGames");

            AccountsTitleTXT.Text = L("Accounts");
            RefreshAccBtn.Content = L("RefreshAccounts");

            SettingsTitleTXT.Text     = L("SettingsTitle");
            LangSectionTXT.Text       = L("LanguageSection");
            LangLabelTXT.Text         = L("LanguageLabel");
            NetworkSectionTXT.Text    = L("NetworkSection");
            FirewallTitleTXT.Text     = L("FirewallControl");
            BlockBTN.Content          = L("BlockSteam");
            UnblockBTN.Content        = L("AllowSteam");
            LaunchModeSectionTXT.Text = L("LaunchModeSection");
            ForceLaunchTitleTXT.Text  = L("ForceLaunchMode");
            ForceLaunchDescTXT.Text   = L("ForceLaunchDesc");
            LaunchModeAuto.Content    = L("LaunchAuto");
            LaunchModeOnline.Content  = L("LaunchForceOnline");
            LaunchModeOffline.Content = L("LaunchForceOffline");
            AboutSectionTXT.Text      = L("AboutSection");
            AboutDescTXT.Text         = L("AboutDesc");

            bool blocked = steamData.IsSteamNetworkBlocked();
            NetworkTXT.Text        = blocked ? L("Offline")  : L("Online");
            FirewallStatusTXT.Text = blocked ? L("OFFLINE")  : L("ONLINE");
            FirewallDescTXT.Text   = blocked ? L("FirewallDescOff") : L("FirewallDescOn");

            // ── Launchers page ──────────────────────────────────────────────
            LaunchersTitleTXT.Text              = L("LaunchersTitle");
            LaunchersFirewallSectionTXT.Text    = L("FirewallControlHeader");
            LaunchersSettingsSectionTXT.Text    = L("SettingsHeader");
            PathsConfigTitleTXT.Text            = L("PathsConfigTitle");
            UbiWarningTXT.Text                  = L("LauncherNotDetected");
            EpicWarningTXT.Text                 = L("LauncherNotDetected");
            EaWarningTXT.Text                   = L("LauncherNotDetected");
            EpicPathFoundTXT.Text               = L("LauncherFoundDefault");
            EaPathFoundTXT.Text                 = L("LauncherFoundDefault");
            BlockUbiBTN.Content                 = L("BtnBlock");
            UnblockUbiBTN.Content               = L("BtnAllow");
            BlockEpicBTN.Content                = L("BtnBlock");
            UnblockEpicBTN.Content              = L("BtnAllow");
            BlockEaBTN.Content                  = L("BtnBlock");
            UnblockEaBTN.Content                = L("BtnAllow");
            UbiBlockedBadgeTXT.Text             = L("BadgeBlocked");
            UbiAllowedBadgeTXT.Text             = L("BadgeAllowed");
            EpicBlockedBadgeTXT.Text            = L("BadgeBlocked");
            EpicAllowedBadgeTXT.Text            = L("BadgeAllowed");
            EaBlockedBadgeTXT.Text              = L("BadgeBlocked");
            EaAllowedBadgeTXT.Text              = L("BadgeAllowed");
            UbiFolderLabelTXT.Text              = L("UbiFolderLabel");
            EpicFolderLabelTXT.Text             = L("EpicFolderLabel");
            EaFolderLabelTXT.Text               = L("EaFolderLabel");
            UbiStep1Text.Text                   = L("UbiStep1");
            UbiStep3Text.Text                   = L("UbiStep3");

            var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "2.7.0";
            AboutVersionTXT.Text = "v" + version;
            AppVersionTXT.Text = $"AccessGames Manager v{version}";

            ParentWindow.FlowDirection = rtl;
        }

        // ─── NAV ──────────────────────────────────────────────────────────────────
        private void SetNav(Button btn, Control page)
        {
            foreach (var b in new[] { NavGames, NavAccounts, NavSettings, NavLaunchers, NavDebug })
            {
                b.Classes.Remove("Active");
                if (!b.Classes.Contains("NavBtn")) b.Classes.Add("NavBtn");
            }
            if (!btn.Classes.Contains("NavBtn")) btn.Classes.Add("NavBtn");
            if (!btn.Classes.Contains("Active")) btn.Classes.Add("Active");
            _activeNav = btn;

            PageGames.IsVisible     = page == PageGames;
            PageAccounts.IsVisible  = page == PageAccounts;
            PageSettings.IsVisible  = page == PageSettings;
            PageLaunchers.IsVisible = page == PageLaunchers;
            PageDebug.IsVisible     = page == PageDebug;

            // Subtle smooth page fade-in animation
            page.Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(220) }
            };
            page.Opacity = 0.0;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => page.Opacity = 1.0,
                Avalonia.Threading.DispatcherPriority.Render);
        }

        private void NavGames_Click(object? sender, RoutedEventArgs e)    => SetNav(NavGames, PageGames);
        private void NavAccounts_Click(object? sender, RoutedEventArgs e)
        {
            SetNav(NavAccounts, PageAccounts);
            if (AccountsWrap.Children.Count == 0) LoadAccountCards();
        }
        private void NavLaunchers_Click(object? sender, RoutedEventArgs e)
        {
            SetNav(NavLaunchers, PageLaunchers);
            RefreshLaunchersUI();
        }
        private void NavSettings_Click(object? sender, RoutedEventArgs e) => SetNav(NavSettings, PageSettings);
        private void NavDebug_Click(object? sender, RoutedEventArgs e) => SetNav(NavDebug, PageDebug);

        private void DebugFindGameBtn_Click(object? sender, RoutedEventArgs e)
        {
            string appId = DebugAppIdBox.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(appId))
            {
                DebugGameDirResult.Text = "Please enter an AppID.";
                return;
            }

            string? dir = steamData.GetGameDirectory(appId);
            if (!string.IsNullOrEmpty(dir))
            {
                DebugGameDirResult.Text = $"Found: {dir}";
            }
            else
            {
                DebugGameDirResult.Text = "Not found.";
            }
        }

        // â”€â”€â”€ NETWORK STATUS â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        public void CheckSteamNetworkStatus(string status) { }

        public void RefreshFirewallStatus()
        {
            bool blocked = steamData.IsSteamNetworkBlocked();
            var onColor  = Color.FromRgb(68, 255, 136);
            var offColor = Color.FromRgb(255, 80, 80);
            var c = blocked ? offColor : onColor;

            NetworkDot.Fill       = new SolidColorBrush(c);
            NetworkTXT.Text       = blocked ? Localization.Get("Offline") : Localization.Get("Online");
            NetworkTXT.Foreground = new SolidColorBrush(c);
            SidebarNetCard.Background  = blocked
                ? new SolidColorBrush(Color.FromRgb(32, 13, 22))
                : new SolidColorBrush(Color.FromRgb(13, 29, 23));
            SidebarNetCard.BorderBrush = blocked
                ? new SolidColorBrush(Color.FromRgb(84, 31, 62))
                : new SolidColorBrush(Color.FromRgb(27, 69, 51));

            BadgeDot.Fill                = new SolidColorBrush(c);
            FirewallStatusTXT.Text       = blocked ? Localization.Get("OFFLINE") : Localization.Get("ONLINE");
            FirewallStatusTXT.Foreground = new SolidColorBrush(c);
            BadgeBorder.Background       = blocked
                ? new SolidColorBrush(Color.FromRgb(44, 17, 36))
                : new SolidColorBrush(Color.FromRgb(11, 44, 32));
            BadgeBorder.BorderBrush      = blocked
                ? new SolidColorBrush(Color.FromRgb(84, 31, 62))
                : new SolidColorBrush(Color.FromRgb(27, 87, 60));
            FirewallDescTXT.Text = blocked ? Localization.Get("FirewallDescOff") : Localization.Get("FirewallDescOn");
            SetStatus(blocked ? Localization.Get("StatusBlocked") : Localization.Get("StatusOpen"));
        }

        private void SetStatus(string msg) => StatusTXT.Text = msg;

        // â”€â”€â”€ GAMES TAB â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private void LoadGamesTab()
        {
            SetStatus(Localization.Get("StatusLoadingGames"));
            GamesWraper.Children.Clear();
            installedGames = steamData.GetInstalledGames().Where(g => g.isInstalled).OrderBy(g => g.Name).ToList();

            if (usersList.Count == 0)
                usersList = steamData.GetSteamUsers();

            var personalIds = usersList
                .Where(u => AccountConfigManager.IsPersonal(u.AccountID ?? ""))
                .Select(u => u.AccountID)
                .ToHashSet();

            foreach (var game in installedGames)
            {
                string ownerId = steamData.GetGameOwner(game.AppID);
                if (!string.IsNullOrEmpty(ownerId) && personalIds.Contains(ownerId)) continue;
                var card = BuildGameCard(game);
                if (card != null) GamesWraper.Children.Add(card);
            }

            int count = GamesWraper.Children.Count;
            GamesCountLBL.Text = $"{count} {Localization.Get("GamesCount")}";
            GamesEmptyState.IsVisible = count == 0;
            SetStatus(Localization.GetF("StatusLoadedGames", count));
        }

        // â”€â”€â”€ BUILD GAME CARD â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private Control? BuildGameCard(SteamGame game)
        {
            try
            {
                var accessAccounts = usersList
                    .Where(u => !AccountConfigManager.IsPersonal(u.AccountID ?? ""))
                    .ToList();

                string? savedOverrideId  = AccountConfigManager.GetGameOwnerOverride(game.AppID);
                string  aclOwnerId       = steamData.GetGameOwner(game.AppID);
                string  activeOwnerId    = savedOverrideId ?? aclOwnerId;

                SteamUserEntry? activeOwner = accessAccounts.FirstOrDefault(u => u.AccountID == activeOwnerId)
                                           ?? accessAccounts.FirstOrDefault();

                bool multipleOwners = accessAccounts.Count >= 2;

                string coverPath  = steamData.GetGameImages(game.AppID, 5);
                string headerPath = steamData.GetGameImages(game.AppID, 1);
                string? imagePath = File.Exists(coverPath) ? coverPath
                                  : File.Exists(headerPath) ? headerPath : null;

                var card = new Border
                {
                    Width = 166, Margin = new Thickness(9),
                    CornerRadius    = new CornerRadius(14),
                    Background      = new SolidColorBrush(Color.FromRgb(18, 18, 34)),
                    BorderBrush     = new SolidColorBrush(Color.FromRgb(38, 38, 68)),
                    BorderThickness = new Thickness(1),
                    ClipToBounds    = true,
                    FlowDirection   = FlowDirection.LeftToRight,
                    RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                    RenderTransform = TransformOperations.Identity,
                    BoxShadow       = new BoxShadows(new BoxShadow
                    {
                        OffsetY = 8, Blur = 22, Color = Color.FromArgb(90, 0, 0, 0)
                    }),
                    Transitions = new Transitions
                    {
                        new BrushTransition { Property = Border.BorderBrushProperty, Duration = TimeSpan.FromMilliseconds(180) },
                        new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(200) }
                    },
                    Cursor          = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                    [ToolTip.TipProperty] = $"AppID: {game.AppID}\n{Localization.Get("GameTooltipOwner")}: {activeOwner?.PersonaName ?? Localization.Get("UnknownOwner")}\n{Localization.Get("GameTooltipLaunch")}"
                };

                // Use Image control inside explicit LTR Grid so covers are NEVER mirrored in RTL mode
                var coverImg = new Image
                {
                    Stretch = Stretch.UniformToFill,
                    FlowDirection = FlowDirection.LeftToRight,
                    Opacity = 1.0,
                    Transitions = new Transitions
                    {
                        new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(320) }
                    }
                };
                RenderOptions.SetBitmapInterpolationMode(coverImg, BitmapInterpolationMode.HighQuality);

                var coverBackdrop = new Border
                {
                    Background = BuildPlaceholderBrush()
                };

                var coverScrim = new Border
                {
                    Height = 64,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    IsHitTestVisible = false,
                    Background = new LinearGradientBrush
                    {
                        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                        EndPoint   = new RelativePoint(0, 1, RelativeUnit.Relative),
                        GradientStops = new GradientStops
                        {
                            new GradientStop(Color.FromArgb(0, 18, 18, 34), 0),
                            new GradientStop(Color.FromArgb(245, 18, 18, 34), 1)
                        }
                    }
                };

                var ownerPill = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(8),
                    Padding = new Thickness(8, 3, 8, 3),
                    CornerRadius = new CornerRadius(999),
                    Background = new SolidColorBrush(Color.FromArgb(190, 10, 10, 20)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(90, 155, 123, 255)),
                    BorderThickness = new Thickness(1),
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = activeOwner?.PersonaName ?? Localization.Get("UnknownOwner"),
                        Foreground = new SolidColorBrush(Color.FromRgb(220, 210, 255)),
                        FontSize = 9.5,
                        FontWeight = FontWeight.SemiBold,
                        MaxWidth = 110,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };

                var coverPlaceholder = new TextBlock
                {
                    Text = game.Name, Foreground = Brushes.White, FontSize = 12,
                    FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment   = VerticalAlignment.Center,
                    Margin = new Thickness(12)
                };

                var coverBorder = new Grid
                {
                    Height = 222,
                    ClipToBounds = true,
                    FlowDirection = FlowDirection.LeftToRight
                };
                coverBorder.Children.Add(coverBackdrop);
                coverBorder.Children.Add(coverImg);
                coverBorder.Children.Add(coverScrim);
                coverBorder.Children.Add(ownerPill);

                bool loadedLocal = false;
                if (imagePath != null)
                {
                    try
                    {
                        coverImg.Source = new Bitmap(imagePath);
                        loadedLocal = true;
                    }
                    catch { loadedLocal = false; }
                }

                if (!loadedLocal)
                {
                    coverBorder.Children.Insert(2, coverPlaceholder);
                    _ = Task.Run(async () =>
                    {
                        string? cdnPath = await DownloadGameCoverAsync(game.AppID);
                        if (cdnPath == null) return;
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            try
                            {
                                var bmp = new Bitmap(cdnPath);
                                coverImg.Opacity = 0.0;
                                coverImg.Source = bmp;
                                coverBorder.Children.Remove(coverPlaceholder);
                                Avalonia.Threading.Dispatcher.UIThread.Post(() => coverImg.Opacity = 1.0,
                                    Avalonia.Threading.DispatcherPriority.Render);
                            }
                            catch
                            {
                                try { File.Delete(cdnPath); } catch { }
                            }
                        });
                    });
                }

                var info = new StackPanel
                {
                    Background = new SolidColorBrush(Color.FromRgb(18, 18, 34)),
                    FlowDirection = Localization.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
                };

                info.Children.Add(new TextBlock
                {
                    Text = game.Name, Foreground = Brushes.White, FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                    Margin = new Thickness(10, 6, 10, 8),
                    [ToolTip.TipProperty] = game.Name
                });

                // ── Action row: [▶ Play] [⋯] ────────────────────────────────────
                var playBtn = new Button
                {
                    Content                    = Localization.Get("PlayBtn"),
                    FontSize                   = 11.5,
                    Height                     = 32,
                    Padding                    = new Thickness(0),
                    CornerRadius               = new CornerRadius(8),
                    HorizontalAlignment        = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    Margin                     = new Thickness(0, 0, 6, 0)
                };
                playBtn.Classes.Add("PrimaryBtn");
                playBtn.Click += async (s, e) =>
                {
                    e.Handled = true;
                    string? overrideId = AccountConfigManager.GetGameOwnerOverride(game.AppID);
                    string  resolvedId = overrideId ?? steamData.GetGameOwner(game.AppID);
                    SteamUserEntry? owner = accessAccounts.FirstOrDefault(u => u.AccountID == resolvedId)
                                         ?? accessAccounts.FirstOrDefault();
                    await OnGameCardClick(game, owner, resolvedId);
                };

                // ── Options flyout: account selector + actions ─────────────────
                // Default account label
                string defaultName = steamData.GetGameOwner(game.AppID) is string defId && !string.IsNullOrEmpty(defId)
                    ? (accessAccounts.FirstOrDefault(u => u.AccountID == defId)?.PersonaName ?? defId)
                    : Localization.Get("UnknownOwner");

                var flyoutDefaultLbl = new TextBlock
                {
                    Text       = Localization.GetF("DefaultAccount", defaultName),
                    Foreground = new SolidColorBrush(Color.FromRgb(90, 90, 130)),
                    FontSize   = 9,
                    Margin     = new Thickness(10, 6, 10, 4),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };

                // Account selector label
                var flyoutAccLabel = new TextBlock
                {
                    Text       = Localization.Get("ChangeAccount"),
                    Foreground = new SolidColorBrush(Color.FromRgb(140, 140, 180)),
                    FontSize   = 9,
                    FontWeight = FontWeight.SemiBold,
                    Margin     = new Thickness(10, 4, 10, 2)
                };

                // Account picker ComboBox
                var flyoutAccPicker = new ComboBox
                {
                    FontSize            = 10,
                    Margin              = new Thickness(6, 0, 6, 6),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    [ToolTip.TipProperty] = Localization.Get("ChangeAccount")
                };
                int flyoutSelIdx = 0;
                for (int i = 0; i < accessAccounts.Count; i++)
                {
                    var acc = accessAccounts[i];
                    flyoutAccPicker.Items.Add(acc.PersonaName ?? acc.AccountName ?? acc.AccountID ?? "?");
                    if (acc.AccountID == activeOwnerId) flyoutSelIdx = i;
                }
                flyoutAccPicker.SelectedIndex = flyoutSelIdx;
                flyoutAccPicker.SelectionChanged += (s, e) =>
                {
                    int idx = flyoutAccPicker.SelectedIndex;
                    if (idx < 0 || idx >= accessAccounts.Count) return;
                    var chosen = accessAccounts[idx];
                    AccountConfigManager.SetGameOwnerOverride(game.AppID, chosen.AccountID ?? "");
                    card[ToolTip.TipProperty] = $"AppID: {game.AppID}\n{Localization.Get("GameTooltipOwner")}: {chosen.PersonaName ?? Localization.Get("UnknownOwner")}\n{Localization.Get("GameTooltipLaunch")}";
                };
                flyoutAccPicker.PointerPressed += (s, e) => e.Handled = true;

                // Separator
                var flyoutSep = new Border
                {
                    Height     = 1,
                    Background = new SolidColorBrush(Color.FromRgb(40, 40, 65)),
                    Margin     = new Thickness(6, 4, 6, 4)
                };

                // Reset Playtime button
                var flyoutResetTime = new Button
                {
                    Content    = Localization.Get("ResetPlaytime"),
                    FontSize   = 11,
                    Foreground = Brushes.White,
                    Background = new SolidColorBrush(Color.FromRgb(35, 35, 55)),
                    HorizontalAlignment        = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding    = new Thickness(10, 7, 10, 7),
                    CornerRadius = new CornerRadius(6)
                };

                // Reset Achievements button
                var flyoutResetAchv = new Button
                {
                    Content    = Localization.Get("ResetAchievements"),
                    FontSize   = 11,
                    Foreground = Brushes.White,
                    Background = new SolidColorBrush(Color.FromRgb(35, 35, 55)),
                    HorizontalAlignment        = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding    = new Thickness(10, 7, 10, 7),
                    CornerRadius = new CornerRadius(6)
                };

                var flyoutPanel = new StackPanel
                {
                    Spacing  = 2,
                    Margin   = new Thickness(4),
                    MinWidth = 175
                };
                if (accessAccounts.Count >= 1) flyoutPanel.Children.Add(flyoutDefaultLbl);
                if (accessAccounts.Count >= 2)
                {
                    flyoutPanel.Children.Add(flyoutAccLabel);
                    flyoutPanel.Children.Add(flyoutAccPicker);
                }
                flyoutPanel.Children.Add(flyoutSep);
                flyoutPanel.Children.Add(flyoutResetTime);
                flyoutPanel.Children.Add(flyoutResetAchv);

                var optionsFlyout = new Avalonia.Controls.Flyout
                {
                    Content     = flyoutPanel,
                    Placement   = Avalonia.Controls.PlacementMode.Top
                };

                flyoutResetTime.Click += (s, e) =>
                {
                    e.Handled = true;
                    optionsFlyout.Hide();
                    steamData.ResetGameTime(game.AppID);
                };
                flyoutResetAchv.Click += (s, e) =>
                {
                    e.Handled = true;
                    optionsFlyout.Hide();
                    steamData.ResetAchievementsWithSAM(game.AppID);
                };

                // Options (⋯) button
                var optionsBtn = new Button
                {
                    Content      = "⋯",
                    FontSize     = 14,
                    Width        = 32,
                    Height       = 32,
                    CornerRadius = new CornerRadius(8),
                    Padding      = new Thickness(0),
                    [ToolTip.TipProperty] = "Options"
                };
                optionsBtn.Classes.Add("SecondaryBtn");
                Avalonia.Controls.Primitives.FlyoutBase.SetAttachedFlyout(optionsBtn, optionsFlyout);
                optionsBtn.Click += (s, e) =>
                {
                    e.Handled = true;
                    Avalonia.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(optionsBtn);
                };

                // Row container
                var actionRow = new Grid { Margin = new Thickness(8, 0, 8, 8) };
                actionRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                actionRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

                Grid.SetColumn(playBtn,    0);
                Grid.SetColumn(optionsBtn, 1);
                actionRow.Children.Add(playBtn);
                actionRow.Children.Add(optionsBtn);

                // ── Hover lift + glow effect on card ─────────────────────────────
                card.PointerEntered += (s, e) =>
                {
                    card.BorderBrush = new SolidColorBrush(Color.FromRgb(124, 92, 255));
                    card.RenderTransform = TransformOperations.Parse("translateY(-4px) scale(1.025)");
                };
                card.PointerExited  += (s, e) =>
                {
                    card.BorderBrush = new SolidColorBrush(Color.FromRgb(38, 38, 66));
                    card.RenderTransform = TransformOperations.Identity;
                };

                // Clicking the cover also plays
                coverBorder.PointerPressed += async (s, e) =>
                {
                    string? overrideId = AccountConfigManager.GetGameOwnerOverride(game.AppID);
                    string  resolvedId = overrideId ?? steamData.GetGameOwner(game.AppID);
                    SteamUserEntry? owner = accessAccounts.FirstOrDefault(u => u.AccountID == resolvedId)
                                         ?? accessAccounts.FirstOrDefault();
                    await OnGameCardClick(game, owner, resolvedId);
                };

                var stack = new StackPanel();
                stack.Children.Add(coverBorder);
                stack.Children.Add(info);
                stack.Children.Add(actionRow);
                card.Child = stack;
                return card;
            }
            catch { return null; }
        }

        // â”€â”€â”€ GAME CARD CLICK â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private async Task OnGameCardClick(SteamGame game, SteamUserEntry? registeredOwner, string? ownerId)
        {
            SteamUserEntry? account = registeredOwner;
            if (account == null)
            {
                account = usersList.FirstOrDefault(u => !AccountConfigManager.IsPersonal(u.AccountID ?? ""));
                if (account == null)
                {
                    HandyControl.Controls.Growl.Warning(Localization.GetF("NoAccountToLaunch", game.Name));
                    return;
                }
            }

            string? currentLogin = steamData.GetAutoLoginUser();
            bool alreadySignedIn = !string.IsNullOrEmpty(currentLogin)
                && !string.IsNullOrEmpty(account.AccountName)
                && string.Equals(currentLogin, account.AccountName, StringComparison.OrdinalIgnoreCase);

            if (alreadySignedIn)
            {
                string title   = Localization.Get("AlreadySignedInTitle");
                string message = Localization.GetF("AlreadySignedInMsg", account.PersonaName ?? account.AccountName ?? "?");
                string reboot  = Localization.Get("AlreadySignedInReboot");
                string launch  = Localization.Get("AlreadySignedInLaunch");
                string cancel  = Localization.Get("AlreadySignedInCancel");

                var dlg = new AccessGamesManager.Misc.AlreadySignedInDialog(title, message, reboot, launch, cancel);
                await dlg.ShowDialog(this);

                switch (dlg.Result)
                {
                    case AccessGamesManager.Misc.AlreadySignedInResult.Reboot:
                        break;
                    case AccessGamesManager.Misc.AlreadySignedInResult.LaunchOnly:
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                            { FileName = $"steam://rungameid/{game.AppID}", UseShellExecute = true });
                        SetStatus(Localization.GetF("StatusLaunching", game.Name, account.PersonaName ?? "", Localization.Get("Online")));
                        return;
                    default:
                        return;
                }
            }

            bool offline   = AccountConfigManager.ShouldLaunchOffline(account.AccountID ?? "");
            string modeStr = offline ? Localization.Get("Offline") : Localization.Get("Online");
            SetStatus(Localization.GetF("StatusLaunching", game.Name, account.PersonaName ?? "", modeStr));
            steamData.LaunchGame(account, game.AppID, offline);
        }

        private static Brush BuildPlaceholderBrush() =>
            new LinearGradientBrush
            {
                StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
                EndPoint   = new Avalonia.RelativePoint(1, 1, Avalonia.RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromRgb(25, 25, 45), 0),
                    new GradientStop(Color.FromRgb(40, 30, 70), 1)
                }
            };

        private void GamesSearchBox_TextChanged(object? sender, Avalonia.Controls.TextChangedEventArgs e)
        {
            string query = (GamesSearchBox.Text ?? "").Trim().ToLower();
            GamesWraper.Children.Clear();

            var personalIds = usersList
                .Where(u => AccountConfigManager.IsPersonal(u.AccountID ?? ""))
                .Select(u => u.AccountID)
                .ToHashSet();

            var filtered = (string.IsNullOrEmpty(query)
                ? installedGames
                : installedGames.Where(g => g.Name.ToLower().Contains(query)).ToList())
                .Where(g =>
                {
                    string oid = steamData.GetGameOwner(g.AppID);
                    return string.IsNullOrEmpty(oid) || !personalIds.Contains(oid);
                });

            foreach (var game in filtered)
            {
                var card = BuildGameCard(game);
                if (card != null) GamesWraper.Children.Add(card);
            }
            GamesCountLBL.Text = $"{GamesWraper.Children.Count} {Localization.Get("GamesCount")}";
            GamesEmptyState.IsVisible = GamesWraper.Children.Count == 0;
        }

        private void RefreshGamesBtn_Click(object? sender, RoutedEventArgs e) => LoadGamesTab();

        // â”€â”€â”€ ACCOUNTS TAB â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private void LoadAccountCards()
        {
            SetStatus(Localization.Get("StatusLoadingAccs"));
            usersList = steamData.GetSteamUsers();
            AccountsWrap.Children.Clear();
            foreach (var user in usersList)
                AccountsWrap.Children.Add(BuildAccountCard(user));
            int count = usersList.Count;
            AccountsCountLBL.Text = $"{count} {Localization.Get("AccountsCount")}";
            SetStatus(Localization.GetF("StatusLoadedAccs", count));
        }

        private Control BuildAccountCard(SteamUserEntry user)
        {
            var role = AccountConfigManager.GetRole(user.AccountID ?? "");
            bool isPersonal = role == AccountRole.Personal;
            var accentColor = isPersonal ? Color.FromRgb(251, 191, 36) : Color.FromRgb(124, 92, 255);
            var borderAccent = isPersonal ? Color.FromArgb(140, 251, 191, 36) : Color.FromRgb(38, 38, 68);

            // Avatar ring + actual Image control in explicit LTR so avatars never mirror
            var avatarHost = new Border
            {
                Width = 64, Height = 64, CornerRadius = new CornerRadius(32),
                ClipToBounds = true,
                FlowDirection = FlowDirection.LeftToRight,
                BorderBrush = new SolidColorBrush(Color.FromArgb(180, accentColor.R, accentColor.G, accentColor.B)),
                BorderThickness = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 10),
                Background = new SolidColorBrush(Color.FromRgb(40, 32, 82))
            };
            bool avatarLoaded = false;
            if (!string.IsNullOrEmpty(user.AvatarImage) && File.Exists(user.AvatarImage))
            {
                try
                {
                    var img = new Image { Stretch = Stretch.UniformToFill, FlowDirection = FlowDirection.LeftToRight };
                    RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
                    img.Source = new Bitmap(user.AvatarImage);
                    avatarHost.Child = img;
                    avatarLoaded = true;
                }
                catch { avatarLoaded = false; }
            }
            if (!avatarLoaded)
            {
                string initials = !string.IsNullOrEmpty(user.PersonaName) ? user.PersonaName[0].ToString().ToUpper() : "?";
                avatarHost.Child = new TextBlock
                {
                    Text = initials, Foreground = Brushes.White, FontSize = 24, FontWeight = FontWeight.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
            }

            string badgeKey = isPersonal ? "RolePersonal" : "RoleAccess";
            var roleBadge = new Border
            {
                Background      = new SolidColorBrush(Color.FromArgb(40, accentColor.R, accentColor.G, accentColor.B)),
                BorderBrush     = new SolidColorBrush(Color.FromArgb(120, accentColor.R, accentColor.G, accentColor.B)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(999),
                Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 0, 10),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new TextBlock
                {
                    Text = Localization.Get(badgeKey),
                    Foreground = new SolidColorBrush(accentColor),
                    FontSize = 10.5, FontWeight = FontWeight.Bold
                }
            };

            var rolePicker = new ComboBox
            {
                Margin = new Thickness(0, 0, 0, 8), FontSize = 11.5,
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            rolePicker.Items.Add(AccountRole.Access.ToString());
            rolePicker.Items.Add(AccountRole.Personal.ToString());
            rolePicker.SelectedItem = role.ToString();
            rolePicker.SelectionChanged += (s, e) =>
            {
                if (rolePicker.SelectedItem is string sel && Enum.TryParse<AccountRole>(sel, out var newRole))
                {
                    AccountConfigManager.SetRole(user.AccountID ?? "", newRole);
                    LoadAccountCards();
                    if (PageGames.IsVisible) LoadGamesTab();
                }
            };

            bool isOnlineBtn = AccountConfigManager.IsNormalLogin(user.AccountID ?? "");
            string btnLabel = isOnlineBtn
                ? Localization.Get("SwitchBtnOnline")
                : Localization.Get("SwitchBtnOffline");

            var switchBtn = new Button
            {
                Content = btnLabel,
                Height = 34,
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                [ToolTip.TipProperty] = $"{Localization.Get("SwitchTooltip")} {user.AccountName}"
            };
            switchBtn.Classes.Add(isOnlineBtn ? "SuccessBtn" : "PrimaryBtn");
            switchBtn.Click += (s, e) =>
            {
                SetStatus(Localization.GetF("StatusSwitching", user.PersonaName ?? ""));
                steamData.SwitchAccount(user);
                RefreshFirewallStatus();
            };

            var body = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(14, 14, 14, 14)
            };
            body.Children.Add(avatarHost);
            body.Children.Add(roleBadge);
            body.Children.Add(new TextBlock
            {
                Text = user.PersonaName, Foreground = Brushes.White, FontWeight = FontWeight.Bold,
                FontSize = 13.5, TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
                Margin = new Thickness(0, 0, 0, 2),
                [ToolTip.TipProperty] = user.PersonaName
            });
            body.Children.Add(new TextBlock
            {
                Text = "@" + (user.AccountName ?? ""),
                Foreground = new SolidColorBrush(Color.FromRgb(128, 132, 174)),
                FontSize = 11, TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = new Thickness(0, 0, 0, 12)
            });
            body.Children.Add(rolePicker);
            body.Children.Add(switchBtn);

            var topStrip = new Border
            {
                Height = 3,
                Background = new SolidColorBrush(accentColor),
                CornerRadius = new CornerRadius(14, 14, 0, 0)
            };

            var wrapper = new StackPanel();
            wrapper.Children.Add(topStrip);
            wrapper.Children.Add(body);

            var card = new Border
            {
                Width = 214, CornerRadius = new CornerRadius(14),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromRgb(18, 18, 34)),
                BorderBrush = new SolidColorBrush(borderAccent),
                BorderThickness = new Thickness(1), Margin = new Thickness(9),
                RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RenderTransform = TransformOperations.Identity,
                BoxShadow = new BoxShadows(new BoxShadow
                {
                    OffsetY = 8, Blur = 22, Color = Color.FromArgb(80, 0, 0, 0)
                }),
                Transitions = new Transitions
                {
                    new BrushTransition { Property = Border.BorderBrushProperty, Duration = TimeSpan.FromMilliseconds(180) },
                    new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(200) }
                },
                Child = wrapper
            };
            card.PointerEntered += (s, e) =>
            {
                card.BorderBrush = new SolidColorBrush(Color.FromRgb(124, 92, 255));
                card.RenderTransform = TransformOperations.Parse("translateY(-3px)");
            };
            card.PointerExited  += (s, e) =>
            {
                card.BorderBrush = new SolidColorBrush(borderAccent);
                card.RenderTransform = TransformOperations.Identity;
            };
            return card;
        }

        // â”€â”€â”€ FIX INFINITE LOOP BUTTON â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private async void FixLoopBTN_Click(object? sender, RoutedEventArgs e)
        {
            //FixLoopBTN.IsEnabled = false;
            SetStatus("Fixing Steam infinite loading loopâ€¦");
            HandyControl.Controls.Growl.Info("Running infinite-loop fix. Steam will restart automatically.");

            await steamData.FixInfiniteLoadingLoop(waitCallback: async () =>
            {
                var dlg = new AccessGamesManager.Misc.SteamCountdownDialog(totalSeconds: 20);
                await dlg.ShowDialog(this);
            });

            RefreshFirewallStatus();
           // FixLoopBTN.IsEnabled = true;
        }

        // â”€â”€â”€ ADD ACCOUNT BUTTON â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private void ShowLoginBTN_Click(object? sender, RoutedEventArgs e)
        {
            if (steamData.IsSteamNetworkBlocked())
            {
                steamData.UnblockSteamNetwork();
                RefreshFirewallStatus();
                HandyControl.Controls.Growl.Info("Steam internet access restored for login.");
            }

            steamData.ForceLoginPage();
            SetStatus(Localization.Get("StatusSteamRestart"));
        }

        private void RefreshAccBtn_Click(object? sender, RoutedEventArgs e) => LoadAccountCards();

        private void AnalyticsBTN_Click(object? sender, RoutedEventArgs e)
        {
            string report = AccessGames_Manager.Views.AnalyticsDisplay.GetAnalyticsReport();
            Console.WriteLine(report);

            // Copy to clipboard and notify
            SetStatus("📊 Analytics displayed in console output");
            HandyControl.Controls.Growl.Info("Analytics report copied to console. Check the output window.");
        }


        // ─── SETTINGS ────────────────────────────────────────────────────────────────
        private void BlockBTN_Click(object? sender, RoutedEventArgs e)
        {
            steamData.BlockSteamNetwork();
            RefreshFirewallStatus();
            HandyControl.Controls.Growl.Success(Localization.Get("GrowlBlocked"));
        }

        private void UnblockBTN_Click(object? sender, RoutedEventArgs e)
        {
            steamData.UnblockSteamNetwork();
            RefreshFirewallStatus();
            HandyControl.Controls.Growl.Success(Localization.Get("GrowlUnblocked"));
        }

        private bool _syncing = false;

        private void SyncSettingsToggles()
        {
            _syncing = true;
            var mode = AccountConfigManager.GetLaunchMode();
            LaunchModeAuto.IsChecked    = mode == ForceLaunchMode.Auto;
            LaunchModeOnline.IsChecked  = mode == ForceLaunchMode.ForceOnline;
            LaunchModeOffline.IsChecked = mode == ForceLaunchMode.ForceOffline;
            _syncing = false;
        }

        private void LaunchModeAuto_Checked(object? sender, RoutedEventArgs e)
        {
            if (_syncing || LaunchModeAuto.IsChecked != true) return;
            AccountConfigManager.SetLaunchMode(ForceLaunchMode.Auto);
            SetStatus(Localization.Get("StatusLaunchModeAuto"));
        }

        private void LaunchModeOnline_Checked(object? sender, RoutedEventArgs e)
        {
            if (_syncing || LaunchModeOnline.IsChecked != true) return;
            AccountConfigManager.SetLaunchMode(ForceLaunchMode.ForceOnline);
            SetStatus(Localization.Get("StatusLaunchOnline"));
        }

        private void LaunchModeOffline_Checked(object? sender, RoutedEventArgs e)
        {
            if (_syncing || LaunchModeOffline.IsChecked != true) return;
            AccountConfigManager.SetLaunchMode(ForceLaunchMode.ForceOffline);
            SetStatus(Localization.Get("StatusLaunchOffline"));
        }

        // ─── LAUNCHERS PAGE ──────────────────────────────────────────────────────────
        private void RefreshLaunchersUI()
        {
            var paths = AccountConfigManager.GetLauncherPaths();
            bool pathsChanged = false;

            // Ubisoft (Registry + fallback auto-detection)
            string resolvedUbiPath = LauncherNetworkManager.ResolveUbisoftFolder(paths.UbisoftConnectPath);
            bool ubiFound = LauncherNetworkManager.CheckUbisoftFound(resolvedUbiPath);
            if (ubiFound && !string.Equals(resolvedUbiPath, paths.UbisoftConnectPath, StringComparison.OrdinalIgnoreCase))
            {
                UbiPathBox.Text = resolvedUbiPath;
                paths.UbisoftConnectPath = resolvedUbiPath;
                pathsChanged = true;
            }
            UbiWarningTXT.IsVisible = !ubiFound;
            BlockUbiBTN.IsEnabled = ubiFound;
            UnblockUbiBTN.IsEnabled = ubiFound;

            bool ubiBlocked = LauncherNetworkManager.IsUbisoftBlocked();
            UbiBlockedBadge.IsVisible = ubiFound && ubiBlocked;
            UbiAllowedBadge.IsVisible = ubiFound && !ubiBlocked;

            // Epic (Registry + fallback auto-detection)
            string resolvedEpicPath = LauncherNetworkManager.ResolveEpicFolder(paths.EpicGamesPath);
            bool epicFound = LauncherNetworkManager.CheckEpicFound(resolvedEpicPath);
            if (epicFound && !string.Equals(resolvedEpicPath, paths.EpicGamesPath, StringComparison.OrdinalIgnoreCase))
            {
                EpicPathBox.Text = resolvedEpicPath;
                paths.EpicGamesPath = resolvedEpicPath;
                pathsChanged = true;
            }
            EpicWarningTXT.IsVisible = !epicFound;
            EpicPathFoundTXT.IsVisible = epicFound;
            EpicPathFoundTXT.Text = epicFound ? resolvedEpicPath : Localization.Get("LauncherNotDetected");
            BlockEpicBTN.IsEnabled = epicFound;
            UnblockEpicBTN.IsEnabled = epicFound;

            bool epicBlocked = LauncherNetworkManager.IsEpicBlocked();
            EpicBlockedBadge.IsVisible = epicFound && epicBlocked;
            EpicAllowedBadge.IsVisible = epicFound && !epicBlocked;

            // EA Desktop (Registry + fallback auto-detection)
            string resolvedEaPath = LauncherNetworkManager.ResolveEAFolder(paths.EAPlayPath);
            bool eaFound = LauncherNetworkManager.CheckEAFound(resolvedEaPath);
            if (eaFound && !string.Equals(resolvedEaPath, paths.EAPlayPath, StringComparison.OrdinalIgnoreCase))
            {
                EaPathBox.Text = resolvedEaPath;
                paths.EAPlayPath = resolvedEaPath;
                pathsChanged = true;
            }
            EaWarningTXT.IsVisible = !eaFound;
            EaPathFoundTXT.IsVisible = eaFound;
            EaPathFoundTXT.Text = eaFound ? resolvedEaPath : Localization.Get("LauncherNotDetected");
            BlockEaBTN.IsEnabled = eaFound;
            UnblockEaBTN.IsEnabled = eaFound;

            bool eaBlocked = LauncherNetworkManager.IsEABlocked();
            EaBlockedBadge.IsVisible = eaFound && eaBlocked;
            EaAllowedBadge.IsVisible = eaFound && !eaBlocked;

            if (pathsChanged)
                AccountConfigManager.SaveLauncherPaths(paths);
        }

        private async void BlockUbiBTN_Click(object? sender, RoutedEventArgs e)
        {
            var L = Localization.Get;
            var paths = AccountConfigManager.GetLauncherPaths();
            string ubiFolder = LauncherNetworkManager.ResolveUbisoftFolder(paths.UbisoftConnectPath);

            // Disable buttons to prevent duplicate clicks
            BlockUbiBTN.IsEnabled = false;
            UnblockUbiBTN.IsEnabled = false;

            // Reset and Show progress panel
            UbiProgressPanel.IsVisible = true;
            UbiProgressBar.Value = 0;
            UbiProgressStatusTXT.Text = L("UbiStatusPrepBlock");

            // Set localized step labels
            UbiStep1Text.Text = L("UbiStep1");
            UbiStep2Text.Text = L("UbiStep2Block");
            UbiStep3Text.Text = L("UbiStep3");
            UbiStep4Text.Text = L("UbiStep4Block");

            // Reset steps to pending state
            UpdateUbiStep(1, "Step 1", "○", "#FF555577");
            UpdateUbiStep(2, "Step 2", "○", "#FF555577");
            UpdateUbiStep(3, "Step 3", "○", "#FF555577");
            UpdateUbiStep(4, "Step 4", "○", "#FF555577");

            try
            {
                // ─── STEP 1: Close running Ubisoft processes (drops active sockets safely) ───
                UpdateUbiStep(1, "Step 1", "▶", "#FF6C47FF");
                UbiProgressStatusTXT.Text = L("UbiStatusStep1");
                UbiProgressBar.Value = 15;

                int closed = await Task.Run(() => LauncherNetworkManager.TerminateUbisoftProcesses());
                if (closed > 0)
                    await Task.Delay(300);

                UpdateUbiStep(1, "Step 1", "✓", "#FF44FF88");
                UbiProgressBar.Value = 35;

                // ─── STEP 2: Apply outbound/inbound firewall block rules ───
                UpdateUbiStep(2, "Step 2", "▶", "#FF6C47FF");
                UbiProgressStatusTXT.Text = L("UbiStatusStep2Block");
                UbiProgressBar.Value = 50;

                var (ok, err) = await Task.Run(() => LauncherNetworkManager.BlockUbisoft(ubiFolder));
                if (!ok)
                {
                    UpdateUbiStep(2, "Step 2", "✕", "#FFFF6060");
                    UbiProgressStatusTXT.Text = err;
                    HandyControl.Controls.Growl.Error($"Error blocking Ubisoft: {err}");
                    await Task.Delay(1500);
                    return;
                }

                UpdateUbiStep(2, "Step 2", "✓", "#FF44FF88");
                UbiProgressBar.Value = 70;

                // ─── STEP 3: Verify rule active & Windows Firewall state ───
                UpdateUbiStep(3, "Step 3", "▶", "#FF6C47FF");
                UbiProgressStatusTXT.Text = L("UbiStatusStep3");
                UbiProgressBar.Value = 85;

                bool ruleActive = await Task.Run(() => LauncherNetworkManager.IsUbisoftBlocked());
                bool fwEnabled = await Task.Run(() => LauncherNetworkManager.IsWindowsFirewallEnabled());

                if (!ruleActive)
                {
                    UpdateUbiStep(3, "Step 3", "✕", "#FFFF6060");
                    UbiProgressStatusTXT.Text = "Firewall rule could not be verified.";
                    HandyControl.Controls.Growl.Error("Firewall rule could not be verified.");
                    await Task.Delay(1500);
                    return;
                }

                if (!fwEnabled)
                {
                    HandyControl.Controls.Growl.Warning("Windows Firewall is disabled — block rule will not take effect until it is enabled.");
                }

                UpdateUbiStep(3, "Step 3", "✓", "#FF44FF88");
                UbiProgressBar.Value = 95;

                // ─── STEP 4: Done ───
                UpdateUbiStep(4, "Step 4", "✓", "#FF44FF88");
                UbiProgressStatusTXT.Text = L("UbiStatusSuccessBlock");
                UbiProgressBar.Value = 100;

                HandyControl.Controls.Growl.Success(L("GrowlBlockedUbi"));
                await Task.Delay(1500);
            }
            catch (Exception ex)
            {
                HandyControl.Controls.Growl.Error($"Error blocking Ubisoft: {ex.Message}");
            }
            finally
            {
                UbiProgressPanel.IsVisible = false;
                RefreshLaunchersUI();
            }
        }

        private async void UnblockUbiBTN_Click(object? sender, RoutedEventArgs e)
        {
            var L = Localization.Get;
            // Disable buttons to prevent duplicate clicks
            BlockUbiBTN.IsEnabled = false;
            UnblockUbiBTN.IsEnabled = false;

            // Reset and Show progress panel
            UbiProgressPanel.IsVisible = true;
            UbiProgressBar.Value = 0;
            UbiProgressStatusTXT.Text = L("UbiStatusPrepAllow");

            // Set localized step labels
            UbiStep1Text.Text = L("UbiStep1");
            UbiStep2Text.Text = L("UbiStep2Allow");
            UbiStep3Text.Text = L("UbiStep3");
            UbiStep4Text.Text = L("UbiStep4Allow");

            // Reset steps to pending state
            UpdateUbiStep(1, "Step 1", "○", "#FF555577");
            UpdateUbiStep(2, "Step 2", "○", "#FF555577");
            UpdateUbiStep(3, "Step 3", "○", "#FF555577");
            UpdateUbiStep(4, "Step 4", "○", "#FF555577");

            try
            {
                // ─── STEP 1: Close running Ubisoft processes ───
                UpdateUbiStep(1, "Step 1", "▶", "#FF6C47FF");
                UbiProgressStatusTXT.Text = L("UbiStatusStep1");
                UbiProgressBar.Value = 15;

                int closed = await Task.Run(() => LauncherNetworkManager.TerminateUbisoftProcesses());
                if (closed > 0)
                    await Task.Delay(300);

                UpdateUbiStep(1, "Step 1", "✓", "#FF44FF88");
                UbiProgressBar.Value = 35;

                // ─── STEP 2: Remove firewall block rules ───
                UpdateUbiStep(2, "Step 2", "▶", "#FF6C47FF");
                UbiProgressStatusTXT.Text = L("UbiStatusStep2Allow");
                UbiProgressBar.Value = 50;

                var (ok, err) = await Task.Run(() => LauncherNetworkManager.UnblockRule(LauncherNetworkManager.RuleUbisoft));
                if (!ok)
                {
                    UpdateUbiStep(2, "Step 2", "✕", "#FFFF6060");
                    UbiProgressStatusTXT.Text = err;
                    HandyControl.Controls.Growl.Error($"Error unblocking Ubisoft: {err}");
                    await Task.Delay(1500);
                    return;
                }

                UpdateUbiStep(2, "Step 2", "✓", "#FF44FF88");
                UbiProgressBar.Value = 70;

                // ─── STEP 3: Verify rule removed ───
                UpdateUbiStep(3, "Step 3", "▶", "#FF6C47FF");
                UbiProgressStatusTXT.Text = L("UbiStatusStep3");
                UbiProgressBar.Value = 85;

                bool stillBlocked = await Task.Run(() => LauncherNetworkManager.IsUbisoftBlocked());
                if (stillBlocked)
                {
                    UpdateUbiStep(3, "Step 3", "✕", "#FFFF6060");
                    UbiProgressStatusTXT.Text = "Firewall rule is still active.";
                    HandyControl.Controls.Growl.Error("Firewall rule is still active.");
                    await Task.Delay(1500);
                    return;
                }

                UpdateUbiStep(3, "Step 3", "✓", "#FF44FF88");
                UbiProgressBar.Value = 95;

                // ─── STEP 4: Done ───
                UpdateUbiStep(4, "Step 4", "✓", "#FF44FF88");
                UbiProgressStatusTXT.Text = L("UbiStatusSuccessAllow");
                UbiProgressBar.Value = 100;

                HandyControl.Controls.Growl.Success(L("GrowlAllowedUbi"));
                await Task.Delay(1500);
            }
            catch (Exception ex)
            {
                HandyControl.Controls.Growl.Error($"Error unblocking Ubisoft: {ex.Message}");
            }
            finally
            {
                UbiProgressPanel.IsVisible = false;
                RefreshLaunchersUI();
            }
        }

        private void UpdateUbiStep(int stepNumber, string status, string icon, string colorHex)
        {
            var brush = Avalonia.Media.Brush.Parse(colorHex);
            if (stepNumber == 1)
            {
                UbiStep1Text.Foreground = brush;
                UbiStep1Icon.Text = icon;
                UbiStep1Icon.Foreground = brush;
            }
            else if (stepNumber == 2)
            {
                UbiStep2Text.Foreground = brush;
                UbiStep2Icon.Text = icon;
                UbiStep2Icon.Foreground = brush;
            }
            else if (stepNumber == 3)
            {
                UbiStep3Text.Foreground = brush;
                UbiStep3Icon.Text = icon;
                UbiStep3Icon.Foreground = brush;
            }
            else if (stepNumber == 4)
            {
                UbiStep4Text.Foreground = brush;
                UbiStep4Icon.Text = icon;
                UbiStep4Icon.Foreground = brush;
            }
        }

        private void BlockEpicBTN_Click(object? sender, RoutedEventArgs e)
        {
            var paths = AccountConfigManager.GetLauncherPaths();
            string resolved = LauncherNetworkManager.ResolveEpicFolder(paths.EpicGamesPath);
            LauncherNetworkManager.BlockEpic(resolved);
            HandyControl.Controls.Growl.Success(Localization.Get("GrowlBlockedEpic"));
            RefreshLaunchersUI();
        }

        private void UnblockEpicBTN_Click(object? sender, RoutedEventArgs e)
        {
            LauncherNetworkManager.UnblockRule(LauncherNetworkManager.RuleEpic);
            HandyControl.Controls.Growl.Success(Localization.Get("GrowlAllowedEpic"));
            RefreshLaunchersUI();
        }

        private void BlockEaBTN_Click(object? sender, RoutedEventArgs e)
        {
            var paths = AccountConfigManager.GetLauncherPaths();
            string resolved = LauncherNetworkManager.ResolveEAFolder(paths.EAPlayPath);
            LauncherNetworkManager.BlockEA(resolved);
            HandyControl.Controls.Growl.Success(Localization.Get("GrowlBlockedEa"));
            RefreshLaunchersUI();
        }

        private void UnblockEaBTN_Click(object? sender, RoutedEventArgs e)
        {
            LauncherNetworkManager.UnblockRule(LauncherNetworkManager.RuleEA);
            HandyControl.Controls.Growl.Success(Localization.Get("GrowlAllowedEa"));
            RefreshLaunchersUI();
        }

        private void AutoDetectPathsBTN_Click(object? sender, RoutedEventArgs e)
        {
            var paths = new LauncherPaths
            {
                UbisoftConnectPath = LauncherNetworkManager.ResolveUbisoftFolder(""),
                EpicGamesPath      = LauncherNetworkManager.ResolveEpicFolder(""),
                EAPlayPath         = LauncherNetworkManager.ResolveEAFolder("")
            };
            UbiPathBox.Text  = paths.UbisoftConnectPath;
            EpicPathBox.Text = paths.EpicGamesPath;
            EaPathBox.Text   = paths.EAPlayPath;
            AccountConfigManager.SaveLauncherPaths(paths);
            HandyControl.Controls.Growl.Success("Auto-detected launcher paths from registry");
            RefreshLaunchersUI();
        }

        private void SaveLauncherPathsBTN_Click(object? sender, RoutedEventArgs e)
        {
            var paths = new LauncherPaths
            {
                UbisoftConnectPath = UbiPathBox.Text ?? "",
                EpicGamesPath = EpicPathBox.Text ?? "",
                EAPlayPath = EaPathBox.Text ?? ""
            };
            AccountConfigManager.SaveLauncherPaths(paths);
            HandyControl.Controls.Growl.Success("Saved Launcher Paths");
            RefreshLaunchersUI();
        }
    }
}

