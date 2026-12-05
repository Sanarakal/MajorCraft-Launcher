using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using MajorCraftLauncher.Core;

namespace MajorCraftLauncher
{
    public partial class MainWindow : Window
    {
        private sealed class LogEntry
        {
            public string Text;
            public string Level; // "info" | "warn" | "error" | "launcher"
        }

        private readonly LauncherConfig config;
        private readonly FileLogger fileLogger;
        private readonly AuthService authService = new AuthService();
        private readonly ServerPingService pingService = new ServerPingService();
        private readonly UpdaterService updaterService = new UpdaterService();
        private readonly RuntimeManager runtimeManager;
        private readonly MinecraftInstaller installer;
        private readonly GameLauncher gameLauncher;
        private readonly TrayService trayService = new TrayService();
        private readonly DiscordRpcClient discordRpc = new DiscordRpcClient();
        private readonly NativeWindowHelper nativeWindow;

        private readonly ProtocolLaunchRequest startupProtocolRequest;
        private readonly string startupUpdateFailedMsg;
        private readonly GpuAdapterInfo primaryGpu;

        private readonly DispatcherTimer statusTimer;
        private readonly DispatcherTimer toastTimer;
        private readonly DispatcherTimer logFlushTimer;
        private readonly DispatcherTimer gameSessionTimer;
        private readonly ConcurrentQueue<LogEntry> pendingLogs = new ConcurrentQueue<LogEntry>();
        private readonly List<LogEntry> logHistory = new List<LogEntry>(1500);
        private readonly Paragraph consoleParagraph = new Paragraph();

        private CancellationTokenSource ipcCts;
        private CancellationTokenSource launchCts;
        private ServerProfile currentProfile;
        private ActiveAccount currentAccount;
        private List<ActiveAccount> savedAccounts = new List<ActiveAccount>();
        private UpdateCheckResult pendingUpdate;
        private RuntimeMirrorInfo latestRuntimeMirror;
        private CrashDiagnosis lastCrashDiagnosis;
        private Process runningGameProcess;
        private DateTime gameStartedUtc;

        private bool isBusy;
        private bool isUpdating;
        private bool isRefreshingStatus;
        private bool isCheckingUpdate;
        private bool isPasswordVisible;
        private bool isInitializingUi = true;
        private bool isAddingAccountMode;
        private bool isExitingApp;

        private static readonly Brush LogInfoBrush = FreezeBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
        private static readonly Brush LogWarnBrush = FreezeBrush(Color.FromRgb(0xFD, 0xE6, 0x8A));
        private static readonly Brush LogErrBrush = FreezeBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
        private static readonly Brush LogLauncherBrush = FreezeBrush(Color.FromRgb(0xC4, 0xB5, 0xFD));

        public MainWindow(LauncherConfig config, FileLogger logger, ProtocolLaunchRequest protocolRequest = null, string updateFailedMsg = null)
        {
            this.config = config ?? new LauncherConfig();
            this.fileLogger = logger ?? new FileLogger(this.config.LogsDir);
            startupProtocolRequest = protocolRequest;
            startupUpdateFailedMsg = updateFailedMsg;

            InitializeComponent();

            ConsoleRichBox.Document = new FlowDocument(consoleParagraph) { PageWidth = 2400 };
            nativeWindow = new NativeWindowHelper(this, () => MaximizeButton, ToggleMaximizeWindow);

            runtimeManager = new RuntimeManager(this.config, AppendLog);
            installer = new MinecraftInstaller(this.config, AppendLog);
            gameLauncher = new GameLauncher(this.config);
            primaryGpu = GpuService.DetectPrimaryGpu();
            discordRpc.Enabled = this.config.Preferences.DiscordRpc;

            InitializePresetCombos();
            currentProfile = this.config.GetSelectedProfile();
            PopulateProfileSelector();
            ApplyProfileToUi();
            ApplyPreferencesToUi();
            ApplyGpuInfoToUi();
            DataDirPathText.Text = this.config.DataDir;

            var sig = UpdaterService.InspectAuthenticode(UpdaterService.GetCurrentExecutablePath());
            LauncherVersionBadgeText.Text = sig.IsValid
                ? string.Format("Версия v{0} · Подписано ({1})", UpdaterService.GetCurrentVersionString(), sig.SignerDisplayName)
                : string.Format("Версия v{0} · Open Source (GitHub)", UpdaterService.GetCurrentVersionString());

            toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
            toastTimer.Tick += (s, e) => { ToastBanner.Visibility = Visibility.Collapsed; toastTimer.Stop(); };

            statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
            statusTimer.Tick += async (s, e) => await RefreshServerStatusAsync();

            logFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            logFlushTimer.Tick += (s, e) => FlushPendingLogs();
            logFlushTimer.Start();

            gameSessionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            gameSessionTimer.Tick += (s, e) => UpdateRunningGameTimerUi();

            trayService.Initialize(
                onRestore: () => Dispatcher.Invoke(RestoreFromTray),
                onKillGame: () => Dispatcher.Invoke(() => KillGame_Click(this, new RoutedEventArgs())),
                onExit: () => Dispatcher.Invoke(() => { isExitingApp = true; Close(); }));

            isInitializingUi = false;
            Loaded += MainWindow_Loaded;
            StateChanged += MainWindow_StateChanged;
            Closing += MainWindow_Closing;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            nativeWindow.Attach();
            if (nativeWindow.IsMicaActive)
            {
                // Let Windows 11 Mica Alt subtly glow through the obsidian glass shell
                RootShellBorder.Background = new SolidColorBrush(Color.FromArgb(0xC6, 0x07, 0x0B, 0x14));
            }
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            AppendLog("[MajorCraft] Лаунчер v" + UpdaterService.GetCurrentVersionString() + " запущен. GPU: " + primaryGpu.Name + " (" + primaryGpu.DedicatedVramMb + " МБ VRAM, пресет: " + primaryGpu.RecommendedPreset + ").");
            UpdateRingArc(0, 24);

            // Register HKCU majorcraft:// safely (never clobbers installed profile copy with Downloads copy)
            SystemIntegrationService.RegisterProtocolHandler(config, UpdaterService.GetCurrentExecutablePath());

            // Start Named Pipe IPC so majorcraft:// links work even when window is already open or in tray!
            ipcCts = SystemIntegrationService.StartSingleInstanceIpcServer(req =>
            {
                Dispatcher.Invoke(() => HandleProtocolRequest(req));
            });

            if (SystemIntegrationService.ShouldSuggestProfileInstall(config))
                InstallPromptBanner.Visibility = Visibility.Visible;

            if (!string.IsNullOrWhiteSpace(startupUpdateFailedMsg))
            {
                AppendLog("[Updater] Ошибка применения обновления: " + startupUpdateFailedMsg);
                ShowToast("Автообновление не применилось: " + startupUpdateFailedMsg, isError: true);
            }

            // Restore saved accounts (multi-account with automatic legacy session.json migration)
            savedAccounts = config.LoadAllAccounts(out string activeUuid);
            if (savedAccounts.Count > 0)
            {
                currentAccount = savedAccounts.FirstOrDefault(a => string.Equals(a.Uuid, activeUuid, StringComparison.OrdinalIgnoreCase))
                    ?? savedAccounts[0];
                UpdateAccountUi();
                _ = LoadSkinAndAvatarAsync(currentAccount, forceRefresh: false);
                _ = ValidateSavedSessionAsync(currentAccount);
            }

            RefreshDiskUsageAsync();

            // Parallel bootstrap network calls: catalog, server ping, launcher manifest (+ runtime mirror), news feed
            await Task.WhenAll(
                RefreshCatalogFromSiteAsync(silent: true),
                RefreshServerStatusAsync(),
                CheckForLauncherUpdateAsync(silent: true),
                RefreshNewsFeedAsync());

            statusTimer.Start();
            discordRpc.UpdatePresenceAsync("В лаунчере МайорКрафт", (currentProfile?.Name ?? "Лёгкий HiTech") + " · world404.ru");

            if (startupProtocolRequest != null)
                HandleProtocolRequest(startupProtocolRequest);
        }

        private void MainWindow_StateChanged(object sender, EventArgs e)
        {
            bool max = WindowState == WindowState.Maximized;
            MaximizeIconPath.Data = Geometry.Parse(max
                ? "M3.5,1.5 H10.5 V8.5 M1.5,3.5 H8.5 V10.5 H1.5 Z"
                : "M1.5,1.5 H10.5 V10.5 H1.5 Z");
            RootShellBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
            RootShellBorder.Padding = max ? new Thickness(6) : new Thickness(0);
        }

        private void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!isExitingApp && runningGameProcess != null && !runningGameProcess.HasExited && config.Preferences.MinimizeToTray)
            {
                e.Cancel = true;
                HideToTray("Minecraft работает. Лаунчер свёрнут в системный трей.");
                return;
            }

            try { ipcCts?.Cancel(); ipcCts?.Dispose(); } catch { }
            try { launchCts?.Cancel(); launchCts?.Dispose(); } catch { }
            statusTimer.Stop();
            logFlushTimer.Stop();
            gameSessionTimer.Stop();
            discordRpc.ClearPresenceAsync();
            discordRpc.Dispose();
            trayService.Dispose();
        }

        private void HandleProtocolRequest(ProtocolLaunchRequest req)
        {
            if (req == null) return;
            RestoreFromTray();
            AppendLog("[Protocol] Команда majorcraft://" + req.Action + (string.IsNullOrWhiteSpace(req.ProfileId) ? "" : ("?profile=" + req.ProfileId)));

            if (!string.IsNullOrWhiteSpace(req.ProfileId) && config.Catalog?.Profiles != null)
            {
                var found = config.Catalog.Profiles.FirstOrDefault(p => string.Equals(p.Id, req.ProfileId, StringComparison.OrdinalIgnoreCase));
                if (found != null && found != currentProfile)
                {
                    currentProfile = found;
                    config.Preferences.SelectedProfileId = found.Id;
                    config.SavePreferences();
                    SyncProfileSelectorSelection();
                    ApplyProfileToUi();
                    _ = RefreshServerStatusAsync();
                }
            }

            if (req.Action == "mods")
            {
                NavMods.IsChecked = true;
            }
            else if (req.Action == "settings")
            {
                NavSettings.IsChecked = true;
            }
            else if (req.Action == "play")
            {
                NavHome.IsChecked = true;
                if (currentAccount != null && !(pendingUpdate?.IsMandatory == true))
                {
                    ShowToast("Запуск игры по ссылке с world404.ru…");
                    PlayButton_Click(this, new RoutedEventArgs());
                }
                else if (currentAccount == null)
                {
                    ShowToast("Войди в аккаунт справа, чтобы начать игру →");
                    LoginUsernameBox.Focus();
                }
            }
        }

        // ==================== INIT & PROFILE / GPU UI ====================

        private void InitializePresetCombos()
        {
            var items = new[]
            {
                new ComboBoxItem { Tag = GpuService.PresetAuto, Content = GpuService.GetPresetDisplayName(GpuService.PresetAuto, primaryGpu) },
                new ComboBoxItem { Tag = GpuService.PresetUltra, Content = "✨ Ультра · Complementary" },
                new ComboBoxItem { Tag = GpuService.PresetFast, Content = "⚡ Баланс · MakeUp Fast" },
                new ComboBoxItem { Tag = GpuService.PresetOff, Content = "🚀 Макс FPS · Без шейдеров" }
            };
            HeroGraphicsPresetCombo.Items.Clear();
            SettingsGraphicsPresetCombo.Items.Clear();
            foreach (var it in items)
            {
                HeroGraphicsPresetCombo.Items.Add(new ComboBoxItem { Tag = it.Tag, Content = it.Content });
                SettingsGraphicsPresetCombo.Items.Add(new ComboBoxItem { Tag = it.Tag, Content = it.Content });
            }
        }

        private void SyncPresetComboSelections()
        {
            string cur = config.Preferences.GraphicsPreset ?? GpuService.PresetAuto;
            bool prevInit = isInitializingUi;
            isInitializingUi = true;
            SelectComboByTag(HeroGraphicsPresetCombo, cur);
            SelectComboByTag(SettingsGraphicsPresetCombo, cur);
            isInitializingUi = prevInit;
        }

        private static void SelectComboByTag(ComboBox combo, string tag)
        {
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
            if (combo.Items.Count > 0) combo.SelectedIndex = 0;
        }

        private void PopulateProfileSelector()
        {
            bool prevInit = isInitializingUi;
            isInitializingUi = true;
            ProfileSelectorCombo.Items.Clear();
            if (config.Catalog?.Profiles != null)
            {
                foreach (var p in config.Catalog.Profiles)
                {
                    ProfileSelectorCombo.Items.Add(new ComboBoxItem
                    {
                        Tag = p.Id,
                        Content = p.Name + " (" + (p.Minecraft ?? "1.21.1") + ")"
                    });
                }
            }
            SyncProfileSelectorSelection();
            isInitializingUi = prevInit;
        }

        private void SyncProfileSelectorSelection()
        {
            if (currentProfile == null) return;
            bool prevInit = isInitializingUi;
            isInitializingUi = true;
            SelectComboByTag(ProfileSelectorCombo, currentProfile.Id);
            isInitializingUi = prevInit;
        }

        private void ApplyGpuInfoToUi()
        {
            HeroGpuBadgeText.Text = primaryGpu.ShortBadge;
            string tierDesc = primaryGpu.IsDiscrete
                ? string.Format("{0} ({1:0.#} ГБ VRAM, дискретная · рекомендуем {2})", primaryGpu.Name, primaryGpu.DedicatedVramMb / 1024.0, GpuService.GetPresetShortName(primaryGpu.RecommendedPreset))
                : string.Format("{0} (встроенная · рекомендуем {1})", primaryGpu.Name, GpuService.GetPresetShortName(primaryGpu.RecommendedPreset));
            SettingsGpuDescText.Text = tierDesc;
        }

        private void ApplyProfileToUi()
        {
            if (currentProfile == null) return;
            HeroProfileName.Text = currentProfile.Name ?? "Лёгкий HiTech";
            HeroProfileDesc.Text = currentProfile.Description ?? "";
            BadgeMcVersion.Text = (currentProfile.Minecraft ?? "1.21.1") + " " + (currentProfile.Loader ?? "Fabric").Split(' ')[0];
            BadgePackVersion.Text = "Сборка " + (currentProfile.PackVersion ?? "0.2.5");
            string addr = config.GetEffectiveServerAddress(currentProfile);
            HeroIpText.Text = addr;
            MonitorCopyBtn.Content = "IP: " + addr;
            MonitorServerName.Text = currentProfile.Name ?? "Лёгкий HiTech";
            MonitorMcVersion.Text = currentProfile.Minecraft ?? "1.21.1";
            ModsHeaderTitle.Text = "СБОРКА «" + (currentProfile.Name ?? "Лёгкий HiTech").ToUpperInvariant() + "»";
            ModsMetaSummary.Text = string.Format("Minecraft {0} · {1} · Версия сборки {2} · {3} модулей",
                currentProfile.Minecraft, currentProfile.Loader, currentProfile.PackVersion, currentProfile.Mods?.Length ?? 0);
            AutoConnectCheck.Content = "Автоподключение к " + addr + " при запуске";
            RebuildModsCards();
        }

        private void RebuildModsCards()
        {
            ModsCardsPanel.Children.Clear();
            if (currentProfile?.Mods == null) return;

            string query = (ModSearchBox?.Text ?? "").Trim();
            string selectedCat = GetSelectedModCategory();

            foreach (var mod in currentProfile.Mods)
            {
                string cat = string.IsNullOrWhiteSpace(mod.Category) ? "Утилиты" : mod.Category;
                if (selectedCat != null && !string.Equals(cat, selectedCat, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(query))
                {
                    bool hit = (mod.Name ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                        || (mod.Summary ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                        || cat.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!hit) continue;
                }
                ModsCardsPanel.Children.Add(BuildModCard(mod, cat));
            }
        }

        private string GetSelectedModCategory()
        {
            if (ModCatContent?.IsChecked == true) return "Контент";
            if (ModCatFps?.IsChecked == true) return "FPS и графика";
            if (ModCatShaders?.IsChecked == true) return "Шейдеры";
            if (ModCatSocial?.IsChecked == true) return "Карта и чат";
            if (ModCatUtils?.IsChecked == true) return "Утилиты";
            return null;
        }

        private double ComputeModCardWidth()
        {
            double avail = ModsScrollViewer != null && ModsScrollViewer.ViewportWidth > 120
                ? ModsScrollViewer.ViewportWidth - 6
                : 1020;
            int cols = avail >= 920 ? 3 : 2;
            return Math.Max(260, Math.Floor((avail - (cols * 10)) / cols));
        }

        private void ModsScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (ModsCardsPanel == null || ModsCardsPanel.Children.Count == 0) return;
            double w = ComputeModCardWidth();
            foreach (UIElement child in ModsCardsPanel.Children)
            {
                if (child is Border b) b.Width = w;
            }
        }

        private UIElement BuildModCard(ModInfo mod, string category)
        {
            var card = new Border
            {
                Width = ComputeModCardWidth(),
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(14, 12, 14, 12),
                CornerRadius = new CornerRadius(12),
                Background = (Brush)FindResource("GlassCardBrush"),
                BorderBrush = (Brush)FindResource("LineBrush"),
                BorderThickness = new Thickness(1),
                Cursor = string.IsNullOrWhiteSpace(mod.Url) ? Cursors.Arrow : Cursors.Hand
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            string initials = "MD";
            if (!string.IsNullOrWhiteSpace(mod.Name))
            {
                var parts = mod.Name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                initials = parts.Length >= 2
                    ? (parts[0].Substring(0, 1) + parts[1].Substring(0, 1)).ToUpperInvariant()
                    : mod.Name.Substring(0, Math.Min(2, mod.Name.Length)).ToUpperInvariant();
            }

            var badge = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Top,
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0x6B, 0x2B)),
                Background = new LinearGradientBrush(Color.FromArgb(0x38, 0xFF, 0x6B, 0x2B), Color.FromArgb(0x38, 0x8B, 0x5C, 0xF6), 45),
                Child = new TextBlock
                {
                    Text = initials,
                    FontWeight = FontWeights.ExtraBold,
                    FontSize = 12.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xFE, 0xD7, 0xAA)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(badge, 0);
            grid.Children.Add(badge);

            var stack = new StackPanel();
            var topRow = new Grid();
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var nameBlock = new TextBlock
            {
                Text = mod.Name,
                FontSize = 13.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(nameBlock, 0);
            topRow.Children.Add(nameBlock);
            var catPill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(0x28, 0x8B, 0x5C, 0xF6)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                Child = new TextBlock { Text = category, FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0xDD, 0xD6, 0xFE)) }
            };
            Grid.SetColumn(catPill, 1);
            topRow.Children.Add(catPill);
            stack.Children.Add(topRow);
            stack.Children.Add(new TextBlock
            {
                Text = "v" + mod.Version,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC)),
                Margin = new Thickness(0, 2, 0, 0)
            });
            if (!string.IsNullOrWhiteSpace(mod.Summary))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = mod.Summary,
                    FontSize = 11.5,
                    Foreground = (Brush)FindResource("MutedBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }
            Grid.SetColumn(stack, 1);
            grid.Children.Add(stack);

            card.Child = grid;
            if (!string.IsNullOrWhiteSpace(mod.Url))
            {
                card.MouseLeftButtonUp += (s, e) => OpenUrl(mod.Url);
                card.MouseEnter += (s, e) => card.BorderBrush = (Brush)FindResource("VioletBrush");
                card.MouseLeave += (s, e) => card.BorderBrush = (Brush)FindResource("LineBrush");
            }
            return card;
        }

        private void ApplyPreferencesToUi()
        {
            var p = config.Preferences;
            ulong totalRam = LauncherConfig.GetTotalPhysicalMemoryMb();
            RamSlider.Maximum = Math.Min(12288, Math.Max(4096, ((int)(totalRam / 1024) - 1) * 1024));
            RamSlider.Value = Math.Min(RamSlider.Maximum, Math.Max(0, p.RamMb));
            UpdateRamLabels();
            RamSystemHint.Text = string.Format("Всего ОЗУ на ПК: {0:F1} ГБ · 0 = авто ({1} МБ)", totalRam / 1024.0, config.GetRecommendedRamMb());

            AutoConnectCheck.IsChecked = p.AutoConnect;
            HighPerfGpuCheck.IsChecked = p.HighPerfGpu;
            FullscreenCheck.IsChecked = p.Fullscreen;
            HideOnLaunchCheck.IsChecked = p.HideOnLaunch;
            MinimizeToTrayCheck.IsChecked = p.MinimizeToTray;
            UseZgcCheck.IsChecked = p.UseZgc;
            DiscordRpcCheck.IsChecked = p.DiscordRpc;
            WinWidthBox.Text = p.WindowWidth.ToString();
            WinHeightBox.Text = p.WindowHeight.ToString();
            CustomServerBox.Text = p.CustomServerAddress ?? "";
            CustomJavaBox.Text = p.CustomJavaPath ?? "";
            SyncPresetComboSelections();
        }

        private void UpdateRamLabels()
        {
            int val = (int)RamSlider.Value;
            ulong totalRam = LauncherConfig.GetTotalPhysicalMemoryMb();
            int effective = val < 1024 ? config.GetRecommendedRamMb() : val;
            if (val < 1024)
            {
                RamValueLabel.Text = "Авто (" + effective + " МБ)";
                HeroRamText.Text = "RAM: Авто (" + (effective / 1024.0).ToString("0.#") + " ГБ)";
            }
            else
            {
                RamValueLabel.Text = val + " МБ";
                HeroRamText.Text = "RAM: " + (val / 1024.0).ToString("0.#") + " ГБ";
            }

            string zone = LauncherConfig.EvaluateRamZone(effective, totalRam);
            if (zone == "danger")
            {
                RamZoneText.Text = "Риск свопа / OOM";
                RamZoneText.Foreground = new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
                RamZonePill.Background = new SolidColorBrush(Color.FromArgb(0x28, 0xEF, 0x44, 0x44));
                RamZonePill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x77, 0xEF, 0x44, 0x44));
            }
            else if (zone == "warn")
            {
                RamZoneText.Text = "Впритык";
                RamZoneText.Foreground = new SolidColorBrush(Color.FromRgb(0xFD, 0xE6, 0x8A));
                RamZonePill.Background = new SolidColorBrush(Color.FromArgb(0x28, 0xFA, 0xCC, 0x15));
                RamZonePill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x77, 0xFA, 0xCC, 0x15));
            }
            else
            {
                RamZoneText.Text = "Оптимально";
                RamZoneText.Foreground = new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC));
                RamZonePill.Background = new SolidColorBrush(Color.FromArgb(0x24, 0x22, 0xC5, 0x5E));
                RamZonePill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x22, 0xC5, 0x5E));
            }
        }

        // ==================== ACCOUNTS & 3D SKIN ====================

        private void UpdateAccountUi()
        {
            bool showProfile = currentAccount != null && !isAddingAccountMode;
            LoginFormPanel.Visibility = showProfile ? Visibility.Collapsed : Visibility.Visible;
            LoggedInPanel.Visibility = showProfile ? Visibility.Visible : Visibility.Collapsed;
            RefreshSkinBtn.Visibility = showProfile ? Visibility.Visible : Visibility.Collapsed;
            AddAccountBtn.Visibility = showProfile ? Visibility.Visible : Visibility.Collapsed;
            CancelAddAccountBtn.Visibility = (!showProfile && savedAccounts.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
            AuthCardTitle.Text = showProfile ? "ПРОФИЛЬ ИГРОКА" : (isAddingAccountMode ? "ДОБАВИТЬ АККАУНТ" : "АВТОРИЗАЦИЯ");

            if (showProfile)
            {
                ProfileUsernameText.Text = currentAccount.Username;
                bool multi = savedAccounts.Count > 1;
                AccountSwitcherCombo.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
                ProfileUsernameText.Visibility = multi ? Visibility.Collapsed : Visibility.Visible;
                LoginErrorText.Visibility = Visibility.Collapsed;
                AccountSubLabel.Text = string.Equals(currentAccount.SkinModel, "slim", StringComparison.OrdinalIgnoreCase)
                    ? "world404.ru · Slim" : "world404.ru · Classic";

                bool prevInit = isInitializingUi;
                isInitializingUi = true;
                AccountSwitcherCombo.Items.Clear();
                foreach (var acc in savedAccounts)
                {
                    AccountSwitcherCombo.Items.Add(new ComboBoxItem { Tag = acc.Uuid, Content = acc.Username });
                }
                SelectComboByTag(AccountSwitcherCombo, currentAccount.Uuid);
                isInitializingUi = prevInit;
            }
        }

        private async Task ValidateSavedSessionAsync(ActiveAccount acc)
        {
            bool ok = await authService.ValidateOrRefreshAsync(acc);
            if (!ok)
            {
                Dispatcher.Invoke(() =>
                {
                    // Guard against race condition if user already switched account or logged out
                    if (!ReferenceEquals(currentAccount, acc)) return;
                    AppendLog("[Auth] Сохранённая сессия " + acc.Username + " истекла, требуется повторный вход.");
                    savedAccounts.RemoveAll(a => string.Equals(a.Uuid, acc.Uuid, StringComparison.OrdinalIgnoreCase));
                    config.RemoveAccount(acc.Uuid);
                    currentAccount = savedAccounts.FirstOrDefault();
                    UpdateAccountUi();
                    if (currentAccount != null) _ = LoadSkinAndAvatarAsync(currentAccount, false);
                    ShowToast("Сессия " + acc.Username + " истекла — войди заново", isError: true);
                });
                return;
            }
            config.SaveSession(acc);
            await LoadSkinAndAvatarAsync(acc, forceRefresh: false);
        }

        private async Task LoadSkinAndAvatarAsync(ActiveAccount acc, bool forceRefresh)
        {
            if (acc == null) return;
            byte[] skinBytes = await authService.DownloadSkinBytesAsync(acc, forceRefresh);
            byte[] capeBytes = await authService.DownloadCapeBytesAsync(acc, forceRefresh);
            var headBmp = await authService.LoadAvatarHeadAsync(acc, skinBytes);
            Dispatcher.Invoke(() =>
            {
                if (!ReferenceEquals(currentAccount, acc)) return;
                ProfileAvatarImg.Source = headBmp;
                Skin3DViewer.SetSkin(skinBytes, acc.SkinModel, capeBytes);
                AccountSubLabel.Text = string.Equals(acc.SkinModel, "slim", StringComparison.OrdinalIgnoreCase)
                    ? "world404.ru · Slim" : "world404.ru · Classic";
            });
        }

        private async void RefreshSkin_Click(object sender, RoutedEventArgs e)
        {
            if (currentAccount == null) return;
            ShowToast("Обновляем 3D-скин с world404.ru…");
            await LoadSkinAndAvatarAsync(currentAccount, forceRefresh: true);
            config.SaveSession(currentAccount);
            ShowToast("Скин обновлён!");
        }

        private void AddAccount_Click(object sender, RoutedEventArgs e)
        {
            isAddingAccountMode = true;
            LoginUsernameBox.Clear();
            LoginPasswordBox.Clear();
            LoginPasswordPlain.Clear();
            UpdateAccountUi();
            LoginUsernameBox.Focus();
        }

        private void CancelAddAccount_Click(object sender, RoutedEventArgs e)
        {
            isAddingAccountMode = false;
            UpdateAccountUi();
        }

        private void AccountSwitcher_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializingUi) return;
            if (AccountSwitcherCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string uuid)
            {
                var next = savedAccounts.FirstOrDefault(a => string.Equals(a.Uuid, uuid, StringComparison.OrdinalIgnoreCase));
                if (next != null && !ReferenceEquals(next, currentAccount))
                {
                    currentAccount = next;
                    config.SaveAllAccounts(savedAccounts, next.Uuid);
                    UpdateAccountUi();
                    _ = LoadSkinAndAvatarAsync(next, false);
                    ShowToast("Активный аккаунт: " + next.Username);
                }
            }
        }

        // ==================== CATALOG, NEWS & SERVER STATUS ====================

        private async Task RefreshCatalogFromSiteAsync(bool silent)
        {
            var fetched = await pingService.FetchCatalogAsync(config.Bootstrap.CatalogUrl);
            if (fetched != null)
            {
                config.UpdateCatalog(fetched.Item1, fetched.Item2);
                currentProfile = config.GetSelectedProfile();
                Dispatcher.Invoke(() =>
                {
                    PopulateProfileSelector();
                    ApplyProfileToUi();
                    if (!silent) ShowToast("Каталог обновлён с world404.ru");
                });
            }
            else if (!silent)
            {
                Dispatcher.Invoke(() => ShowToast("Не удалось связаться с world404.ru — используется кэш", isError: true));
            }
        }

        private async Task RefreshNewsFeedAsync()
        {
            var feed = await pingService.FetchNewsAsync(config.Bootstrap.NewsUrl);
            if (feed?.Items == null || feed.Items.Length == 0) return;

            Dispatcher.Invoke(() =>
            {
                var items = feed.Items.Take(2).ToArray();
                NewsFeedGrid.Children.Clear();
                for (int i = 0; i < items.Length; i++)
                {
                    var item = items[i];
                    Color accentColor = ParseHexColor(item.Accent, i == 0 ? Color.FromRgb(0xFF, 0x6B, 0x2B) : Color.FromRgb(0x8B, 0x5C, 0xF6));
                    var card = new Border
                    {
                        Background = (Brush)FindResource("GlassCardBrush"),
                        BorderBrush = (Brush)FindResource("LineBrush"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(14),
                        Padding = new Thickness(13, 11, 13, 11),
                        Cursor = string.IsNullOrWhiteSpace(item.Url) ? Cursors.Arrow : Cursors.Hand
                    };
                    var sp = new StackPanel();
                    var header = new Grid { Margin = new Thickness(0, 0, 0, 5) };
                    header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var tagPill = new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Background = new SolidColorBrush(Color.FromArgb(0x2A, accentColor.R, accentColor.G, accentColor.B)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, accentColor.R, accentColor.G, accentColor.B)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(7, 1, 7, 1),
                        Margin = new Thickness(0, 0, 8, 0),
                        Child = new TextBlock { Text = item.Tag ?? "НОВОСТЬ", FontSize = 9.5, FontWeight = FontWeights.ExtraBold, Foreground = new SolidColorBrush(accentColor), TextTrimming = TextTrimming.CharacterEllipsis }
                    };
                    Grid.SetColumn(tagPill, 0);
                    header.Children.Add(tagPill);
                    if (!string.IsNullOrWhiteSpace(item.Date))
                    {
                        var dateBlock = new TextBlock
                        {
                            HorizontalAlignment = HorizontalAlignment.Right,
                            VerticalAlignment = VerticalAlignment.Center,
                            Text = item.Date,
                            FontSize = 10.5,
                            Foreground = (Brush)FindResource("MutedBrush")
                        };
                        Grid.SetColumn(dateBlock, 1);
                        header.Children.Add(dateBlock);
                    }
                    sp.Children.Add(header);
                    sp.Children.Add(new TextBlock
                    {
                        Text = item.Title ?? "",
                        FontSize = 12.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = Brushes.White,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    sp.Children.Add(new TextBlock
                    {
                        Text = item.Summary ?? "",
                        FontSize = 11.2,
                        LineHeight = 16,
                        Foreground = (Brush)FindResource("MutedBrush"),
                        TextWrapping = TextWrapping.Wrap,
                        MaxHeight = 34,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(0, 3, 0, 0)
                    });
                    card.Child = sp;

                    if (!string.IsNullOrWhiteSpace(item.Url))
                    {
                        string link = item.Url;
                        card.MouseLeftButtonUp += (s, e) => OpenUrl(link);
                        card.MouseEnter += (s, e) => card.BorderBrush = new SolidColorBrush(accentColor);
                        card.MouseLeave += (s, e) => card.BorderBrush = (Brush)FindResource("LineBrush");
                    }

                    Grid.SetColumn(card, i == 0 ? 0 : 2);
                    NewsFeedGrid.Children.Add(card);
                }
            });
        }

        private async Task RefreshServerStatusAsync()
        {
            if (isRefreshingStatus) return;
            isRefreshingStatus = true;
            try
            {
                string addr = config.GetEffectiveServerAddress(currentProfile);
                var status = await pingService.FetchStatusAsync(config.Bootstrap.SiteUrl, addr);
                Dispatcher.Invoke(() =>
                {
                    if (status.Online)
                    {
                        NavOnlineDot.Fill = (Brush)FindResource("EmeraldBrush");
                        NavOnlinePill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x58, 0x22, 0xC5, 0x5E));
                        NavOnlineText.Text = string.Format("Онлайн: {0} / {1}", status.Players, status.MaxPlayers);
                        MonitorTotalText.Text = string.Format("{0} / {1}", status.Players, status.MaxPlayers);
                        MonitorTotalText.Foreground = new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC));
                        MonitorTotalBadge.Background = new SolidColorBrush(Color.FromArgb(0x24, 0x22, 0xC5, 0x5E));
                        MonitorTotalBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x22, 0xC5, 0x5E));
                        MonitorRingCount.Text = status.Players.ToString();
                        MonitorStatusLine.Text = status.LatencyMs > 0 ? ("Онлайн · " + status.LatencyMs + " мс") : "Сервер онлайн";
                        MonitorStatusLine.Foreground = (Brush)FindResource("EmeraldBrush");
                        MonitorRingArc.Stroke = (Brush)FindResource("EmeraldBrush");
                        UpdateRingArc(status.Players, Math.Max(1, status.MaxPlayers));

                        RexStatusLine.Text = status.Players > 0
                            ? string.Format("На посту · в мире {0} из {1}", status.Players, status.MaxPlayers)
                            : "На посту · периметр чист";
                        RexStatusLine.Foreground = new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC));
                        RexGuardBorder.Background = new SolidColorBrush(Color.FromArgb(0x14, 0x22, 0xC5, 0x5E));
                        RexGuardBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x48, 0x22, 0xC5, 0x5E));
                        RexAvatarFrame.BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, 0x22, 0xC5, 0x5E));

                        double trackW = MonitorBarTrack != null && MonitorBarTrack.ActualWidth > 40 ? MonitorBarTrack.ActualWidth : 264.0;
                        double ratio = Math.Max(0.05, Math.Min(1.0, (double)status.Players / Math.Max(1, status.MaxPlayers)));
                        MonitorBarFill.Width = Math.Round(trackW * ratio);

                        PlayerChipsPanel.Children.Clear();
                        if (status.PlayerNames != null && status.PlayerNames.Count > 0)
                        {
                            foreach (string nick in status.PlayerNames)
                            {
                                PlayerChipsPanel.Children.Add(new Border
                                {
                                    Background = new SolidColorBrush(Color.FromArgb(0x22, 0x22, 0xC5, 0x5E)),
                                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x22, 0xC5, 0x5E)),
                                    BorderThickness = new Thickness(1),
                                    CornerRadius = new CornerRadius(99),
                                    Padding = new Thickness(8, 2, 8, 2),
                                    Margin = new Thickness(0, 0, 5, 4),
                                    Child = new TextBlock { Text = nick, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0xBB, 0xF7, 0xD0)) }
                                });
                            }
                            PlayerChipsPanel.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            PlayerChipsPanel.Visibility = Visibility.Collapsed;
                        }
                    }
                    else
                    {
                        NavOnlineDot.Fill = (Brush)FindResource("DangerBrush");
                        NavOnlinePill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x58, 0xF8, 0x71, 0x71));
                        NavOnlineText.Text = "Сервер офлайн";
                        MonitorTotalText.Text = "Офлайн";
                        MonitorTotalText.Foreground = new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
                        MonitorTotalBadge.Background = new SolidColorBrush(Color.FromArgb(0x24, 0xF8, 0x71, 0x71));
                        MonitorTotalBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(0x58, 0xF8, 0x71, 0x71));
                        MonitorRingCount.Text = "0";
                        MonitorStatusLine.Text = "Не отвечает";
                        MonitorStatusLine.Foreground = (Brush)FindResource("DangerBrush");
                        MonitorRingArc.Stroke = (Brush)FindResource("DangerBrush");
                        UpdateRingArc(0, 24);
                        MonitorBarFill.Width = 0;
                        PlayerChipsPanel.Visibility = Visibility.Collapsed;

                        RexStatusLine.Text = "Проверяет связь с сервером…";
                        RexStatusLine.Foreground = new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
                        RexGuardBorder.Background = new SolidColorBrush(Color.FromArgb(0x16, 0xF8, 0x71, 0x71));
                        RexGuardBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x4E, 0xF8, 0x71, 0x71));
                        RexAvatarFrame.BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, 0xF8, 0x71, 0x71));
                    }
                });
            }
            finally
            {
                isRefreshingStatus = false;
            }
        }

        private void UpdateRingArc(int players, int max)
        {
            double frac = max <= 0 ? 0 : Math.Max(0.0, Math.Min(0.999, (double)players / max));
            if (frac <= 0.001)
            {
                MonitorRingArc.Data = null;
                return;
            }
            double angle = frac * 360.0;
            double rad = (angle - 90.0) * Math.PI / 180.0;
            double cx = 22.0, cy = 22.0, r = 18.0;
            double endX = cx + r * Math.Cos(rad);
            double endY = cy + r * Math.Sin(rad);
            bool isLarge = angle > 180.0;

            var fig = new PathFigure { StartPoint = new Point(cx, cy - r) };
            fig.Segments.Add(new ArcSegment(new Point(endX, endY), new Size(r, r), 0, isLarge, SweepDirection.Clockwise, true));
            MonitorRingArc.Data = new PathGeometry(new[] { fig });
        }

        // ==================== AUTH HANDLERS ====================

        private async void LoginSubmit_Click(object sender, RoutedEventArgs e) => await DoLoginAsync();

        private async void LoginInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await DoLoginAsync();
            }
        }

        private async Task DoLoginAsync()
        {
            string user = LoginUsernameBox.Text.Trim();
            string pass = isPasswordVisible ? LoginPasswordPlain.Text : LoginPasswordBox.Password;
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
            {
                ShowLoginError("Введи никнейм (или e-mail) и пароль.");
                return;
            }

            LoginSubmitBtn.IsEnabled = false;
            LoginSubmitBtn.Content = "Входим…";
            LoginErrorText.Visibility = Visibility.Collapsed;

            try
            {
                string authUrl = config.GetAuthlibUrl(currentProfile);
                AppendLog("[Auth] Авторизация на " + authUrl + "…");
                var acc = await authService.AuthenticateAsync(authUrl, user, pass);
                currentAccount = acc;
                isAddingAccountMode = false;
                config.SaveSession(acc);
                savedAccounts = config.LoadAllAccounts(out _);
                LoginPasswordBox.Clear();
                LoginPasswordPlain.Clear();
                UpdateAccountUi();
                _ = LoadSkinAndAvatarAsync(acc, forceRefresh: false);
                AppendLog("[Auth] Успешный вход как " + acc.Username + ".");
                ShowToast("Добро пожаловать, " + acc.Username + "!");
            }
            catch (Exception ex)
            {
                AppendLog("[Auth] Ошибка: " + ex.Message);
                ShowLoginError(ex.Message);
            }
            finally
            {
                LoginSubmitBtn.IsEnabled = true;
                LoginSubmitBtn.Content = "Войти в аккаунт";
            }
        }

        private void ShowLoginError(string msg)
        {
            LoginErrorText.Text = msg;
            LoginErrorText.Visibility = Visibility.Visible;
        }

        private void TogglePassword_Click(object sender, RoutedEventArgs e)
        {
            isPasswordVisible = !isPasswordVisible;
            PasswordEyePath.Data = Geometry.Parse(isPasswordVisible
                ? "M3,3 L21,21 M10.6,10.6 A2.5,2.5 0 0,0 13.4,13.4 M9.9,5.2 C10.6,5.1 11.3,5 12,5 C17,5 20.5,9 22,12 C21.2,13.6 19.9,15.3 18.2,16.5 M14.1,18.8 C13.4,18.9 12.7,19 12,19 C7,19 3.5,15 2,12 C2.8,10.4 4.1,8.7 5.8,7.5"
                : "M2,12 C5,6.5 19,6.5 22,12 C19,17.5 5,17.5 2,12 Z M12,9.2 A2.8,2.8 0 1,0 12,14.8 A2.8,2.8 0 1,0 12,9.2 Z");
            if (isPasswordVisible)
            {
                LoginPasswordPlain.Text = LoginPasswordBox.Password;
                LoginPasswordBox.Visibility = Visibility.Collapsed;
                LoginPasswordPlain.Visibility = Visibility.Visible;
                LoginPasswordPlain.Focus();
                LoginPasswordPlain.CaretIndex = LoginPasswordPlain.Text.Length;
            }
            else
            {
                LoginPasswordBox.Password = LoginPasswordPlain.Text;
                LoginPasswordPlain.Visibility = Visibility.Collapsed;
                LoginPasswordBox.Visibility = Visibility.Visible;
                LoginPasswordBox.Focus();
            }
        }

        private async void Logout_Click(object sender, RoutedEventArgs e)
        {
            var old = currentAccount;
            if (old != null)
            {
                config.RemoveAccount(old.Uuid);
                savedAccounts = config.LoadAllAccounts(out _);
                currentAccount = savedAccounts.FirstOrDefault();
                isAddingAccountMode = false;
                UpdateAccountUi();
                if (currentAccount != null) _ = LoadSkinAndAvatarAsync(currentAccount, false);
                ShowToast("Аккаунт " + old.Username + " удалён с этого ПК");
                await authService.InvalidateAsync(old);
            }
        }

        // ==================== LAUNCH & REPAIR PIPELINE ====================

        private async void PlayButton_Click(object sender, RoutedEventArgs e)
        {
            await StartLaunchPipelineAsync(forceRepair: false);
        }

        private async void RepairClient_Click(object sender, RoutedEventArgs e)
        {
            NavHome.IsChecked = true;
            await StartLaunchPipelineAsync(forceRepair: true);
        }

        private async Task StartLaunchPipelineAsync(bool forceRepair)
        {
            if (isBusy || isUpdating) return;
            if (pendingUpdate != null && pendingUpdate.IsMandatory)
            {
                ShowToast("Требуется обновление лаунчера — нажми «Обновить» выше ↑", isError: true);
                return;
            }
            if (runningGameProcess != null && !runningGameProcess.HasExited)
            {
                ShowToast("Minecraft уже запущен!");
                return;
            }
            if (!forceRepair && currentAccount == null)
            {
                ShowToast("Сначала войди в аккаунт МайорКрафт справа →", isError: true);
                LoginUsernameBox.Focus();
                return;
            }

            CrashBanner.Visibility = Visibility.Collapsed;
            lastCrashDiagnosis = null;
            SetLaunchBusy(true, forceRepair ? "ПРОВЕРКА ФАЙЛОВ…" : "ПОДГОТОВКА…");
            launchCts = new CancellationTokenSource();
            var ct = launchCts.Token;

            var progress = new Progress<ProgressUpdate>(u =>
            {
                ProgressCard.Visibility = Visibility.Visible;
                ProgressStageText.Text = u.StageTitle ?? "Подготовка…";
                ProgressDetailText.Text = u.Detail ?? "";
                ProgressSpeedText.Text = FormatSpeedAndEta(u.SpeedBytesPerSec, u.EtaSeconds);
                double containerWidth = Math.Max(100, ProgressBarTrack.ActualWidth > 0 ? ProgressBarTrack.ActualWidth : 400);
                double pct = u.Percent < 0 ? 35 : Math.Max(2, Math.Min(100, u.Percent));
                ProgressFill.Width = containerWidth * pct / 100.0;
            });

            try
            {
                if (!forceRepair)
                {
                    bool valid = await authService.ValidateOrRefreshAsync(currentAccount, ct);
                    if (!valid)
                    {
                        var expired = currentAccount;
                        config.RemoveAccount(expired.Uuid);
                        savedAccounts = config.LoadAllAccounts(out _);
                        currentAccount = savedAccounts.FirstOrDefault();
                        UpdateAccountUi();
                        throw new InvalidOperationException("Сессия истекла. Войди в аккаунт справа заново.");
                    }
                    config.SaveSession(currentAccount);
                }

                // Step 1: Verified authlib-injector + Temurin Java 21 (with Adoptium SHA-256 + world404.ru mirror + Range resume)
                string authlibJar = await runtimeManager.EnsureAuthlibInjectorAsync(progress, ct);
                JavaInstallation java = await runtimeManager.EnsureJava21Async(latestRuntimeMirror, progress, ct);

                // Step 2-4: Minecraft + Fabric + Assets + Modpack Dual-Mirror CDN + Versioned Config Migration + Iris GPU Preset
                var gameCtx = await installer.PrepareAllAsync(currentProfile, primaryGpu, progress, ct, forceRepair: forceRepair);

                if (forceRepair)
                {
                    ProgressCard.Visibility = Visibility.Collapsed;
                    SetLaunchBusy(false);
                    RefreshDiskUsageAsync();
                    ShowToast("Файлы клиента проверены и восстановлены!");
                    return;
                }

                // Step 5: Launch Minecraft!
                ((IProgress<ProgressUpdate>)progress).Report(new ProgressUpdate
                {
                    StageTitle = "Шаг 5/5 · Запуск Minecraft",
                    Detail = "Стартуем Fabric " + gameCtx.MinecraftVersion + "…",
                    Percent = 100
                });

                gameStartedUtc = DateTime.UtcNow;
                runningGameProcess = gameLauncher.StartMinecraft(
                    java,
                    authlibJar,
                    gameCtx,
                    currentProfile,
                    currentAccount,
                    primaryGpu,
                    AppendLog,
                    code => Dispatcher.Invoke(() => OnGameExited(code))
                );

                PlayButtonText.Text = "В ИГРЕ · 00:00";
                PlayButtonIcon.Text = "●";
                PlayButton.IsEnabled = false;
                CancelLaunchButton.Visibility = Visibility.Collapsed;
                StopGameButton.Visibility = Visibility.Visible;
                gameSessionTimer.Start();

                trayService.UpdateGameState(true, "МайорКрафт · " + (currentProfile?.Name ?? "HiTech"));
                discordRpc.UpdatePresenceAsync(
                    "Играет на МайорКрафт · " + (currentProfile?.Name ?? "Лёгкий HiTech"),
                    "world404.ru · Fabric " + gameCtx.MinecraftVersion,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds());

                ShowToast("Minecraft запускается — приятной игры!");
                RefreshDiskUsageAsync();

                if (config.Preferences.HideOnLaunch)
                {
                    await Task.Delay(1800);
                    if (runningGameProcess != null && !runningGameProcess.HasExited)
                    {
                        if (config.Preferences.MinimizeToTray)
                            HideToTray("Minecraft запущен. Лаунчер ждёт в трее.");
                        else
                            WindowState = WindowState.Minimized;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                AppendLog("[Launch] Операция отменена пользователем.");
                ShowToast("Операция отменена");
                ProgressCard.Visibility = Visibility.Collapsed;
                SetLaunchBusy(false);
            }
            catch (Exception ex)
            {
                AppendLog("[ERROR] " + ex);
                ShowToast("Ошибка: " + ex.Message, isError: true);
                ProgressStageText.Text = "Ошибка запуска";
                ProgressDetailText.Text = ex.Message;
                ProgressSpeedText.Text = "";
                SetLaunchBusy(false);
            }
        }

        private void OnGameExited(int exitCode)
        {
            TimeSpan uptime = DateTime.UtcNow - gameStartedUtc;
            bool earlyCrash = uptime.TotalSeconds <= 45.0;
            AppendLog(string.Format("[Launch] Процесс Minecraft завершился с кодом {0} (время работы: {1:mm\\:ss}).", exitCode, uptime));

            gameSessionTimer.Stop();
            runningGameProcess = null;
            ProgressCard.Visibility = Visibility.Collapsed;
            StopGameButton.Visibility = Visibility.Collapsed;
            SetLaunchBusy(false);

            trayService.UpdateGameState(false, "МайорКрафт — Лаунчер");
            discordRpc.UpdatePresenceAsync("В лаунчере МайорКрафт", (currentProfile?.Name ?? "Лёгкий HiTech") + " · world404.ru");
            RestoreFromTray();

            // Analyze EVERY non-zero exit code including -1 (GLFW/OpenGL/Fabric early crash)!
            if (exitCode != 0)
            {
                string logSnapshot = string.Join("\n", logHistory.Skip(Math.Max(0, logHistory.Count - 250)).Select(x => x.Text));
                var diag = CrashAnalyzer.Analyze(exitCode, logSnapshot, config.GetInstanceDir(currentProfile), config.GetEffectiveRamMb(), earlyCrash);
                lastCrashDiagnosis = diag;
                CrashTitleText.Text = diag.Title;
                CrashAdviceText.Text = diag.Advice;
                CrashSafeShadersBtn.Visibility = diag.SuggestDisableShaders ? Visibility.Visible : Visibility.Collapsed;
                CrashSafeG1Btn.Visibility = diag.SuggestG1Gc ? Visibility.Visible : Visibility.Collapsed;
                CrashBanner.Visibility = Visibility.Visible;
                ShowToast("Игра закрылась с ошибкой (код " + exitCode + "). См. подсказку на главном экране.", isError: true);
            }
        }

        private void SafeLaunchNoShaders_Click(object sender, RoutedEventArgs e)
        {
            config.Preferences.GraphicsPreset = GpuService.PresetOff;
            config.SavePreferences();
            SyncPresetComboSelections();
            CrashBanner.Visibility = Visibility.Collapsed;
            ShowToast("Шейдеры отключены — запускаем в безопасном режиме…");
            PlayButton_Click(this, new RoutedEventArgs());
        }

        private void SafeLaunchG1Gc_Click(object sender, RoutedEventArgs e)
        {
            config.Preferences.UseZgc = false;
            config.SavePreferences();
            UseZgcCheck.IsChecked = false;
            CrashBanner.Visibility = Visibility.Collapsed;
            ShowToast("Переключено на G1GC — запускаем…");
            PlayButton_Click(this, new RoutedEventArgs());
        }

        private void KillGame_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (runningGameProcess != null && !runningGameProcess.HasExited)
                {
                    runningGameProcess.Kill();
                    AppendLog("[Launch] Процесс Minecraft завершён пользователем.");
                    ShowToast("Процесс Minecraft остановлен");
                }
            }
            catch { }
        }

        private void UpdateRunningGameTimerUi()
        {
            if (runningGameProcess == null || runningGameProcess.HasExited) return;
            TimeSpan elapsed = DateTime.UtcNow - gameStartedUtc;
            PlayButtonText.Text = elapsed.TotalHours >= 1
                ? string.Format("В ИГРЕ · {0:hh\\:mm\\:ss}", elapsed)
                : string.Format("В ИГРЕ · {0:mm\\:ss}", elapsed);
        }

        // ==================== UPDATER, PROFILE INSTALL & CRASH DIAGNOSTICS ====================

        private async Task CheckForLauncherUpdateAsync(bool silent)
        {
            if (isCheckingUpdate) return;
            isCheckingUpdate = true;
            try
            {
                var res = await updaterService.CheckForUpdateAsync(config);
                if (res.Manifest?.Runtime != null)
                    latestRuntimeMirror = res.Manifest.Runtime;

                Dispatcher.Invoke(() =>
                {
                    if (res.UpdateAvailable)
                    {
                        pendingUpdate = res;
                        string ver = res.LatestVersion != null ? res.LatestVersion.ToString(3) : (res.Manifest?.Version ?? "новая");
                        UpdateBannerTitle.Text = res.IsMandatory
                            ? "Обязательное обновление МайорКрафт v" + ver
                            : "Доступно обновление МайорКрафт v" + ver;
                        UpdateBannerNotes.Text = string.IsNullOrWhiteSpace(res.Manifest?.Notes)
                            ? "Нажми «Обновить» — проверка SHA-256 и перезапуск пройдут автоматически."
                            : res.Manifest.Notes;
                        DismissUpdateBtn.Visibility = res.IsMandatory ? Visibility.Collapsed : Visibility.Visible;
                        UpdateBanner.Visibility = Visibility.Visible;
                        RailUpdateDot.Visibility = Visibility.Visible;
                        AppendLog("[Updater] Найдено обновление v" + ver + (res.IsMandatory ? " (обязательное)" : "") + ".");
                    }
                    else if (!silent)
                    {
                        if (!string.IsNullOrWhiteSpace(res.ErrorMessage))
                            ShowToast("Проверка обновлений: " + res.ErrorMessage, isError: true);
                        else
                            ShowToast("У тебя установлена актуальная версия v" + UpdaterService.GetCurrentVersionString());
                    }
                });
            }
            finally
            {
                isCheckingUpdate = false;
            }
        }

        private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            ShowToast("Проверяем обновления на world404.ru…");
            await CheckForLauncherUpdateAsync(silent: false);
        }

        private async void CheckUpdates_MouseUp(object sender, MouseButtonEventArgs e)
        {
            NavHome.IsChecked = true;
            await CheckForLauncherUpdateAsync(silent: false);
        }

        private async void UpdateNow_Click(object sender, RoutedEventArgs e)
        {
            if (isUpdating || isBusy || pendingUpdate == null || !pendingUpdate.UpdateAvailable) return;
            if (runningGameProcess != null && !runningGameProcess.HasExited)
            {
                ShowToast("Сначала закрой Minecraft перед обновлением лаунчера.", isError: true);
                return;
            }

            isUpdating = true;
            UpdateNowBtn.IsEnabled = false;
            UpdateNowBtn.Content = "Загрузка…";
            PlayButton.IsEnabled = false;

            var progress = new Progress<ProgressUpdate>(u =>
            {
                ProgressCard.Visibility = Visibility.Visible;
                ProgressStageText.Text = u.StageTitle ?? "Обновление…";
                ProgressDetailText.Text = u.Detail ?? "";
                ProgressSpeedText.Text = FormatSpeedAndEta(u.SpeedBytesPerSec, u.EtaSeconds);
                double containerWidth = Math.Max(100, ProgressBarTrack.ActualWidth > 0 ? ProgressBarTrack.ActualWidth : 400);
                double pct = u.Percent < 0 ? 35 : Math.Max(4, Math.Min(100, u.Percent));
                ProgressFill.Width = containerWidth * pct / 100.0;
            });

            try
            {
                string readyExe = await updaterService.DownloadAndVerifyUpdateAsync(config, pendingUpdate, AppendLog, progress);
                ShowToast("Обновление проверено! Перезапускаем лаунчер…");
                isExitingApp = true;
                UpdaterService.LaunchApplyUpdateHelper(readyExe);
                await Task.Delay(250);
                Application.Current.Shutdown(0);
            }
            catch (Exception ex)
            {
                AppendLog("[Updater] Ошибка обновления: " + ex.Message);
                ShowToast("Ошибка обновления: " + ex.Message, isError: true);
                ProgressCard.Visibility = Visibility.Collapsed;
                isUpdating = false;
                UpdateNowBtn.IsEnabled = true;
                UpdateNowBtn.Content = "Обновить";
                PlayButton.IsEnabled = true;
            }
        }

        private void DismissUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (pendingUpdate?.IsMandatory == true) return;
            UpdateBanner.Visibility = Visibility.Collapsed;
        }

        private void InstallToProfile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string installedPath = SystemIntegrationService.InstallToProfileAndCreateShortcuts(config, true, true);
                config.Preferences.DismissInstallPrompt = true;
                config.SavePreferences();
                InstallPromptBanner.Visibility = Visibility.Collapsed;
                AppendLog("[Setup] Лаунчер установлен в " + installedPath + ", ярлыки и протокол majorcraft:// зарегистрированы.");
                ShowToast("Ярлык создан! Теперь можно запускать лаунчер с рабочего стола и world404.ru.");
            }
            catch (Exception ex)
            {
                AppendLog("[Setup] Не удалось создать ярлык: " + ex.Message);
                ShowToast("Ошибка установки ярлыка: " + ex.Message, isError: true);
            }
        }

        private void DismissInstallPrompt_Click(object sender, RoutedEventArgs e)
        {
            config.Preferences.DismissInstallPrompt = true;
            config.SavePreferences();
            InstallPromptBanner.Visibility = Visibility.Collapsed;
        }

        private void CopyCrashDiagnosis_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(BuildDiagnosticsReport());
                ShowToast("Диагностика (без токенов и имени пользователя) скопирована!");
            }
            catch { }
        }

        private void SaveDiagnosticsZip_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                FileName = "MajorCraft-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".zip",
                Filter = "Архив диагностики (*.zip)|*.zip"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                CrashAnalyzer.CreateDiagnosticsZip(
                    dlg.FileName,
                    BuildDiagnosticsReport(),
                    fileLogger.CurrentLogPath,
                    config.GetInstanceDir(currentProfile),
                    lastCrashDiagnosis?.CrashReportPath);
                ShowToast("ZIP-архив диагностики сохранён (секреты скрыты)!");
            }
            catch (Exception ex)
            {
                ShowToast("Ошибка сохранения ZIP: " + ex.Message, isError: true);
            }
        }

        private void OpenConsoleFromCrash_Click(object sender, RoutedEventArgs e) => NavConsole.IsChecked = true;
        private void DismissCrashBanner_Click(object sender, RoutedEventArgs e) => CrashBanner.Visibility = Visibility.Collapsed;

        private void SetLaunchBusy(bool busy, string busyLabel = "ПОДГОТОВКА…")
        {
            isBusy = busy;
            PlayButton.IsEnabled = !busy;
            PlayButtonText.Text = busy ? busyLabel : "ИГРАТЬ НА СЕРВЕРЕ";
            PlayButtonIcon.Text = busy ? "⏳" : "▶";
            CancelLaunchButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!busy && launchCts != null)
            {
                launchCts.Dispose();
                launchCts = null;
            }
        }

        private void CancelLaunch_Click(object sender, RoutedEventArgs e) => launchCts?.Cancel();

        // ==================== NAVIGATION, PARALLAX, WINDOW & TRAY ====================

        private void NavTab_Checked(object sender, RoutedEventArgs e)
        {
            if (isInitializingUi) return;
            UIElement activeView = ViewHome;
            if (NavMods.IsChecked == true) activeView = ViewMods;
            else if (NavSettings.IsChecked == true) activeView = ViewSettings;
            else if (NavConsole.IsChecked == true) activeView = ViewConsole;

            ViewHome.Visibility = ReferenceEquals(activeView, ViewHome) ? Visibility.Visible : Visibility.Collapsed;
            ViewMods.Visibility = ReferenceEquals(activeView, ViewMods) ? Visibility.Visible : Visibility.Collapsed;
            ViewSettings.Visibility = ReferenceEquals(activeView, ViewSettings) ? Visibility.Visible : Visibility.Collapsed;
            ViewConsole.Visibility = ReferenceEquals(activeView, ViewConsole) ? Visibility.Visible : Visibility.Collapsed;

            if (ReferenceEquals(activeView, ViewSettings))
                RefreshDiskUsageAsync();

            AnimateViewEnter(activeView);
        }

        private static void AnimateViewEnter(UIElement view)
        {
            if (!SystemParameters.ClientAreaAnimation || view == null) return;
            var tt = new TranslateTransform(0, 8);
            view.RenderTransform = tt;
            view.Opacity = 0.25;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            view.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
        }

        private void HeroCard_MouseMove(object sender, MouseEventArgs e)
        {
            if (!SystemParameters.ClientAreaAnimation || HeroCardBorder.ActualWidth <= 0) return;
            Point pos = e.GetPosition(HeroCardBorder);
            double nx = (pos.X / HeroCardBorder.ActualWidth) - 0.5;
            double ny = (pos.Y / HeroCardBorder.ActualHeight) - 0.5;
            HeroParallaxTransform.X = -nx * 10.0;
            HeroParallaxTransform.Y = -ny * 7.0;
        }

        private void HeroCard_MouseLeave(object sender, MouseEventArgs e)
        {
            HeroParallaxTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)));
            HeroParallaxTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)));
        }

        private void ToggleMaximizeWindow()
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximizeWindow();
        private void Close_Click(object sender, RoutedEventArgs e) => Close();
        private void BrandLogo_Click(object sender, MouseButtonEventArgs e) => NavHome.IsChecked = true;

        private void HideToTray(string balloon)
        {
            trayService.SetVisible(true, balloon);
            Hide();
        }

        private void RestoreFromTray()
        {
            trayService.SetVisible(false);
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }

        // ==================== SETTINGS & MISC HANDLERS ====================

        private void ProfileSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializingUi) return;
            if (ProfileSelectorCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string id && config.Catalog?.Profiles != null)
            {
                var found = config.Catalog.Profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
                if (found != null)
                {
                    currentProfile = found;
                    config.Preferences.SelectedProfileId = found.Id;
                    config.SavePreferences();
                    ApplyProfileToUi();
                    _ = RefreshServerStatusAsync();
                }
            }
        }

        private void GraphicsPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializingUi) return;
            var combo = sender as ComboBox;
            if (combo?.SelectedItem is ComboBoxItem ci && ci.Tag is string preset)
            {
                config.Preferences.GraphicsPreset = preset;
                config.SavePreferences();
                SyncPresetComboSelections();
                string eff = GpuService.ResolveEffectivePreset(preset, primaryGpu);
                ShowToast("Пресет графики: " + GpuService.GetPresetDisplayName(preset, primaryGpu) + " (" + GpuService.GetPresetShortName(eff) + ")");
            }
        }

        private void ModFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (!isInitializingUi) RebuildModsCards();
        }

        private void ModSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            ModSearchPlaceholder.Visibility = string.IsNullOrEmpty(ModSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (!isInitializingUi) RebuildModsCards();
        }

        private void RamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (isInitializingUi) return;
            config.Preferences.RamMb = (int)RamSlider.Value;
            UpdateRamLabels();
            // Do not write disk on every mouse-move tick; saved on DragCompleted or keyboard click!
            if (Mouse.LeftButton != MouseButtonState.Pressed)
                config.SavePreferences();
        }

        private void RamSlider_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (isInitializingUi) return;
            config.Preferences.RamMb = (int)RamSlider.Value;
            config.SavePreferences();
        }

        private void PreferenceChanged(object sender, RoutedEventArgs e)
        {
            if (isInitializingUi) return;
            config.Preferences.AutoConnect = AutoConnectCheck.IsChecked == true;
            config.Preferences.HighPerfGpu = HighPerfGpuCheck.IsChecked == true;
            config.Preferences.Fullscreen = FullscreenCheck.IsChecked == true;
            config.Preferences.HideOnLaunch = HideOnLaunchCheck.IsChecked == true;
            config.Preferences.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
            config.Preferences.UseZgc = UseZgcCheck.IsChecked == true;
            config.Preferences.DiscordRpc = DiscordRpcCheck.IsChecked == true;
            discordRpc.Enabled = config.Preferences.DiscordRpc;
            if (!discordRpc.Enabled) discordRpc.ClearPresenceAsync();
            config.SavePreferences();
        }

        private void BrowseJava_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Выбери javaw.exe (Java 21+ x64)",
                Filter = "Java Executable (javaw.exe;java.exe)|javaw.exe;java.exe|Все файлы (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) == true)
            {
                CustomJavaBox.Text = dlg.FileName;
                var probed = RuntimeManager.ProbeJava(dlg.FileName);
                if (probed == null || probed.MajorVersion < 21 || !probed.Is64Bit)
                    ShowToast("Внимание: выбранная Java не является 64-bit Java 21+!", isError: true);
                else
                    ShowToast("Выбрана Java " + probed.MajorVersion + " x64 — нажми «Применить параметры»");
            }
        }

        private void SaveAdvancedSettings_Click(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(WinWidthBox.Text, out int w) && w >= 854 && w <= 7680) config.Preferences.WindowWidth = w;
            if (int.TryParse(WinHeightBox.Text, out int h) && h >= 480 && h <= 4320) config.Preferences.WindowHeight = h;
            config.Preferences.CustomServerAddress = CustomServerBox.Text.Trim();
            config.Preferences.CustomJavaPath = CustomJavaBox.Text.Trim();
            config.SavePreferences();
            ApplyProfileToUi();
            ShowToast("Настройки сохранены");
            _ = RefreshServerStatusAsync();
        }

        private void ClearCache_Click(object sender, RoutedEventArgs e)
        {
            long freed = config.ClearTemporaryCaches();
            RefreshDiskUsageAsync();
            ShowToast(string.Format("Кэш загрузок очищен (освобождено {0:F1} МБ)", freed / 1048576.0));
        }

        private void RefreshDiskUsageAsync()
        {
            Task.Run(() =>
            {
                long bytes = config.CalculateDirectorySizeBytes(config.DataDir);
                Dispatcher.Invoke(() =>
                {
                    DiskUsageText.Text = string.Format("Занято на диске: {0:F0} МБ", bytes / 1048576.0);
                });
            });
        }

        private void ResetPrefs_Click(object sender, RoutedEventArgs e)
        {
            config.Preferences.RamMb = 0;
            config.Preferences.AutoConnect = true;
            config.Preferences.HighPerfGpu = true;
            config.Preferences.Fullscreen = false;
            config.Preferences.HideOnLaunch = true;
            config.Preferences.MinimizeToTray = true;
            config.Preferences.UseZgc = true;
            config.Preferences.DiscordRpc = true;
            config.Preferences.GraphicsPreset = GpuService.PresetAuto;
            config.Preferences.WindowWidth = 1280;
            config.Preferences.WindowHeight = 720;
            config.Preferences.CustomServerAddress = "";
            config.Preferences.CustomJavaPath = "";
            config.SavePreferences();
            isInitializingUi = true;
            ApplyPreferencesToUi();
            isInitializingUi = false;
            ApplyProfileToUi();
            ShowToast("Настройки сброшены на рекомендуемые");
        }

        private void OpenWebsite_Click(object sender, RoutedEventArgs e) => OpenUrl(config.Bootstrap.SiteUrl);
        private void OpenRegister_Click(object sender, MouseButtonEventArgs e) => OpenUrl(config.Bootstrap.RegisterUrl);
        private void OpenCabinet_Click(object sender, RoutedEventArgs e) => OpenUrl(config.Bootstrap.AccountUrl);
        private void OpenCabinet_Click(object sender, MouseButtonEventArgs e) => OpenUrl(config.Bootstrap.AccountUrl);
        private async void RefreshStatus_Click(object sender, MouseButtonEventArgs e)
        {
            NavOnlineText.Text = "Обновляем…";
            await RefreshServerStatusAsync();
        }
        private async void RefreshCatalog_Click(object sender, RoutedEventArgs e) => await RefreshCatalogFromSiteAsync(silent: false);
        private void CopyIp_Click(object sender, RoutedEventArgs e) => CopyServerIp();
        private void CopyIp_Click(object sender, MouseButtonEventArgs e) => CopyServerIp();
        private void CopyServerIp()
        {
            string addr = config.GetEffectiveServerAddress(currentProfile);
            try { Clipboard.SetText(addr); ShowToast("IP скопирован: " + addr); } catch { }
        }
        private void OpenDataDir_Click(object sender, RoutedEventArgs e) => OpenFolder(config.DataDir);
        private void OpenGameFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(config.GetInstanceDir(currentProfile));
        private void OpenModsFolder_Click(object sender, RoutedEventArgs e)
        {
            string dir = Path.Combine(config.GetInstanceDir(currentProfile), "mods");
            Directory.CreateDirectory(dir);
            OpenFolder(dir);
        }

        private async void ExportMrpack_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                FileName = "Hitech-" + (currentProfile.PackVersion ?? "0.2.5") + ".mrpack",
                Filter = "Сборка Modrinth (*.mrpack)|*.mrpack"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                string src = await installer.EnsureMrpackAsync(currentProfile, null, CancellationToken.None);
                File.Copy(src, dlg.FileName, true);
                ShowToast("Сборка .mrpack сохранена!");
            }
            catch (Exception ex)
            {
                ShowToast("Ошибка сохранения: " + ex.Message, isError: true);
            }
        }

        // ==================== BATCHED DEVTOOLS CONSOLE ====================

        private void AppendLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            fileLogger?.WriteLine(line);
            string stamped = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + line;
            pendingLogs.Enqueue(new LogEntry { Text = stamped, Level = ClassifyLogLevel(line) });
        }

        private static string ClassifyLogLevel(string line)
        {
            if (line.IndexOf("[ERROR]", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("[STDERR]", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("/ERROR]", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0)
                return "error";
            if (line.IndexOf("/WARN]", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("[WARN]", StringComparison.OrdinalIgnoreCase) >= 0)
                return "warn";
            if (line.StartsWith("[MajorCraft]", StringComparison.Ordinal)
                || line.StartsWith("[Launch]", StringComparison.Ordinal)
                || line.StartsWith("[GPU]", StringComparison.Ordinal)
                || line.StartsWith("[Java]", StringComparison.Ordinal)
                || line.StartsWith("[CDN]", StringComparison.Ordinal)
                || line.StartsWith("[Updater]", StringComparison.Ordinal)
                || line.StartsWith("[Auth]", StringComparison.Ordinal)
                || line.StartsWith("[Protocol]", StringComparison.Ordinal)
                || line.StartsWith("[Modpack]", StringComparison.Ordinal)
                || line.StartsWith("[Install]", StringComparison.Ordinal)
                || line.StartsWith("[Runtime]", StringComparison.Ordinal))
                return "launcher";
            return "info";
        }

        private void FlushPendingLogs()
        {
            if (pendingLogs.IsEmpty) return;
            bool appendedVisible = false;
            int batch = 0;
            while (batch < 200 && pendingLogs.TryDequeue(out var entry))
            {
                batch++;
                logHistory.Add(entry);
                if (logHistory.Count > 1400)
                {
                    logHistory.RemoveRange(0, 300);
                    RebuildConsoleDocument();
                    return;
                }
                if (MatchesConsoleFilter(entry))
                {
                    AppendConsoleRun(entry);
                    appendedVisible = true;
                }
            }
            if (appendedVisible && ConsoleAutoScrollCheck.IsChecked == true)
                ConsoleRichBox.ScrollToEnd();
        }

        private bool MatchesConsoleFilter(LogEntry entry)
        {
            if (LogFilterErr?.IsChecked == true && entry.Level != "error" && entry.Level != "warn") return false;
            if (LogFilterLauncher?.IsChecked == true && entry.Level != "launcher") return false;
            string q = (LogSearchBox?.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(q) && entry.Text.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }

        private void AppendConsoleRun(LogEntry entry)
        {
            Brush brush = entry.Level == "error" ? LogErrBrush
                : (entry.Level == "warn" ? LogWarnBrush
                : (entry.Level == "launcher" ? LogLauncherBrush : LogInfoBrush));
            consoleParagraph.Inlines.Add(new Run(entry.Text + Environment.NewLine) { Foreground = brush });
        }

        private void RebuildConsoleDocument()
        {
            consoleParagraph.Inlines.Clear();
            foreach (var entry in logHistory)
            {
                if (MatchesConsoleFilter(entry))
                    AppendConsoleRun(entry);
            }
            if (ConsoleAutoScrollCheck.IsChecked == true)
                ConsoleRichBox.ScrollToEnd();
        }

        private void LogFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (!isInitializingUi) RebuildConsoleDocument();
        }

        private void LogSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            LogSearchPlaceholder.Visibility = string.IsNullOrEmpty(LogSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (!isInitializingUi) RebuildConsoleDocument();
        }

        private void CopyConsole_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string all = string.Join(Environment.NewLine, logHistory.Select(x => x.Text));
                Clipboard.SetText(CrashAnalyzer.SanitizeText(all));
                ShowToast("Лог скопирован (токены и имя пользователя скрыты)");
            }
            catch { }
        }

        private void ClearConsole_Click(object sender, RoutedEventArgs e)
        {
            logHistory.Clear();
            consoleParagraph.Inlines.Clear();
        }

        private string BuildDiagnosticsReport()
        {
            var sig = UpdaterService.InspectAuthenticode(UpdaterService.GetCurrentExecutablePath());
            string tail = string.Join(Environment.NewLine, logHistory.Skip(Math.Max(0, logHistory.Count - 250)).Select(x => x.Text));
            string raw = string.Join(Environment.NewLine, new[]
            {
                "MajorCraft Launcher v" + UpdaterService.GetCurrentVersionString(),
                "Signed: " + (sig.IsValid ? ("Valid (" + sig.SignerDisplayName + ")") : "NotSigned"),
                "OS: " + Environment.OSVersion + " (64-bit=" + Environment.Is64BitProcess + ", Mica=" + nativeWindow.IsMicaActive + ")",
                "GPU: " + primaryGpu.Name + " (" + primaryGpu.DedicatedVramMb + " MB VRAM, discrete=" + primaryGpu.IsDiscrete + ", preset=" + config.Preferences.GraphicsPreset + ")",
                "Total RAM MB: " + LauncherConfig.GetTotalPhysicalMemoryMb() + ", Allocated MB: " + config.GetEffectiveRamMb(),
                "Profile: " + (currentProfile?.Id ?? "none") + " (pack " + (currentProfile?.PackVersion ?? "?") + ")",
                "Minecraft: " + (currentProfile?.Minecraft ?? "?") + " / " + (currentProfile?.Loader ?? "?"),
                "Account logged in: " + (currentAccount != null) + " (saved=" + savedAccounts.Count + ")",
                lastCrashDiagnosis != null ? ("Crash Diagnosis: " + lastCrashDiagnosis.Title + " | " + lastCrashDiagnosis.Advice) : "Crash Diagnosis: none",
                "--- Last Console Lines ---",
                tail
            });
            return CrashAnalyzer.SanitizeText(raw);
        }

        // ==================== HELPERS ====================

        private static string FormatSpeedAndEta(double bytesPerSec, double etaSec)
        {
            if (bytesPerSec < 1024) return "";
            string spd = bytesPerSec >= 1048576.0
                ? string.Format("{0:F1} МБ/с", bytesPerSec / 1048576.0)
                : string.Format("{0:F0} КБ/с", bytesPerSec / 1024.0);
            if (etaSec >= 1 && etaSec < 3600)
            {
                int sec = (int)Math.Ceiling(etaSec);
                string eta = sec >= 60 ? string.Format("~{0}м {1}с", sec / 60, sec % 60) : string.Format("~{0}с", sec);
                return spd + " · " + eta;
            }
            return spd;
        }

        private static Color ParseHexColor(string hex, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            try
            {
                object parsed = ColorConverter.ConvertFromString(hex.Trim());
                if (parsed is Color c) return c;
            }
            catch { }
            return fallback;
        }

        private static Brush FreezeBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private void ShowToast(string message, bool isError = false)
        {
            ToastText.Text = message;
            ToastText.Foreground = isError
                ? new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5))
                : new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC));
            ToastBanner.BorderBrush = isError ? (Brush)FindResource("DangerBrush") : (Brush)FindResource("EmeraldBrush");
            ToastBanner.Visibility = Visibility.Visible;
            toastTimer.Stop();
            toastTimer.Start();
        }

        private static void OpenUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        private static void OpenFolder(string path)
        {
            try { Directory.CreateDirectory(path); Process.Start("explorer.exe", path); } catch { }
        }
    }
}
