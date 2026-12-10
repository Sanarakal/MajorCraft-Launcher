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
        private readonly DispatcherTimer winterSnowTimer;
        private readonly Stopwatch winterSnowClock = Stopwatch.StartNew();
        private sealed class SnowParticle
        {
            public System.Windows.Shapes.Ellipse Shape;
            public TranslateTransform Transform;
            public double X, Y, Vx, Vy, Phase, Size;
        }
        private readonly List<SnowParticle> snowParticles = new List<SnowParticle>(28);
        private bool? serverWinterOverride;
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
        private AuthenticodeInfo cachedAuthenticodeInfo;
        private Process runningGameProcess;
        private DateTime gameStartedUtc;
        private ServerStatusInfo lastServerStatus;
        private PackStatusInfo currentPackStatus;
        private double lastMonitorRatio;
        private double lastProgressPct;
        private long lastDiskBytes = -1;

        private bool isBusy;
        private bool isUpdating;
        private bool isRefreshingStatus;
        private bool isCheckingUpdate;
        private bool isPasswordVisible;
        private bool isInitializingUi = true;
        private bool isAddingAccountMode;
        private bool isExitingApp;
        private bool isBackingUpWorlds;

        private bool IsGameRunning
        {
            get
            {
                try { return runningGameProcess != null && !runningGameProcess.HasExited; }
                catch { return false; }
            }
        }

        private static readonly Brush LogInfoBrush = FreezeBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
        private static readonly Brush LogWarnBrush = FreezeBrush(Color.FromRgb(0xFD, 0xE6, 0x8A));
        private static readonly Brush LogErrBrush = FreezeBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
        private static readonly Brush LogLauncherBrush = FreezeBrush(Color.FromRgb(0xC4, 0xB5, 0xFD));
        private static readonly Brush ToastOkBrush = FreezeBrush(Color.FromRgb(0x86, 0xEF, 0xAC));
        private static readonly Brush ToastErrBrush = FreezeBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
        private static readonly Brush OkPillBgBrush = FreezeBrush(Color.FromArgb(0x24, 0x22, 0xC5, 0x5E));
        private static readonly Brush OkPillBorderBrush = FreezeBrush(Color.FromArgb(0x66, 0x22, 0xC5, 0x5E));
        private static readonly Brush WarnPillBgBrush = FreezeBrush(Color.FromArgb(0x28, 0xFA, 0xCC, 0x15));
        private static readonly Brush WarnPillBorderBrush = FreezeBrush(Color.FromArgb(0x77, 0xFA, 0xCC, 0x15));
        private static readonly Brush DangerPillBgBrush = FreezeBrush(Color.FromArgb(0x28, 0xEF, 0x44, 0x44));
        private static readonly Brush DangerPillBorderBrush = FreezeBrush(Color.FromArgb(0x77, 0xEF, 0x44, 0x44));
        private static readonly Brush OnlinePillBorderBrush = FreezeBrush(Color.FromArgb(0x58, 0x22, 0xC5, 0x5E));
        private static readonly Brush OfflinePillBorderBrush = FreezeBrush(Color.FromArgb(0x58, 0xF8, 0x71, 0x71));
        private static readonly Brush RexOnlineBgBrush = FreezeBrush(Color.FromArgb(0x14, 0x22, 0xC5, 0x5E));
        private static readonly Brush RexOnlineBorderBrush = FreezeBrush(Color.FromArgb(0x48, 0x22, 0xC5, 0x5E));
        private static readonly Brush RexOnlineAvatarBorderBrush = FreezeBrush(Color.FromArgb(0x88, 0x22, 0xC5, 0x5E));
        private static readonly Brush RexOfflineBgBrush = FreezeBrush(Color.FromArgb(0x16, 0xF8, 0x71, 0x71));
        private static readonly Brush RexOfflineBorderBrush = FreezeBrush(Color.FromArgb(0x4E, 0xF8, 0x71, 0x71));
        private static readonly Brush RexOfflineAvatarBorderBrush = FreezeBrush(Color.FromArgb(0x88, 0xF8, 0x71, 0x71));
        private static readonly Brush PlayerChipBgBrush = FreezeBrush(Color.FromArgb(0x22, 0x22, 0xC5, 0x5E));
        private static readonly Brush PlayerChipBorderBrush = FreezeBrush(Color.FromArgb(0x55, 0x22, 0xC5, 0x5E));
        private static readonly Brush PlayerChipTextBrush = FreezeBrush(Color.FromRgb(0xBB, 0xF7, 0xD0));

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
            UpdateVersionBadgeText();

            toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
            toastTimer.Tick += (s, e) => { ToastBanner.Visibility = Visibility.Collapsed; toastTimer.Stop(); };

            statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
            statusTimer.Tick += async (s, e) =>
            {
                try { await RefreshServerStatusAsync(); }
                catch { }
            };

            logFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            logFlushTimer.Tick += (s, e) => FlushPendingLogs();
            logFlushTimer.Start();

            gameSessionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            gameSessionTimer.Tick += (s, e) => UpdateRunningGameTimerUi();

            winterSnowTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            winterSnowTimer.Tick += (s, e) => TickWinterSnow();
            ApplySeasonalThemeUi();

            trayService.Initialize(
                onRestore: () => Dispatcher.BeginInvoke(new Action(RestoreFromTray)),
                onKillGame: () => Dispatcher.BeginInvoke(new Action(() => KillGame_Click(this, new RoutedEventArgs()))),
                onExit: () => Dispatcher.BeginInvoke(new Action(() => { isExitingApp = true; Close(); })));
            trayService.ApplyLanguage(this.config.Preferences.Language);

            isInitializingUi = false;
            Loaded += MainWindow_Loaded;
            Activated += (s, e) => SyncWinterSnowRunningState();
            Deactivated += (s, e) => SyncWinterSnowRunningState();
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
            try
            {
                AppendLog("[MajorCraft] Лаунчер v" + UpdaterService.GetCurrentVersionString() + " запущен. GPU: " + primaryGpu.Name + " (" + primaryGpu.DedicatedVramMb + " МБ VRAM, пресет: " + primaryGpu.RecommendedPreset + ").");
                UpdateRingArc(0, 24);
                SyncWinterSnowRunningState();

                _ = Task.Run(() => UpdaterService.InspectAuthenticode(UpdaterService.GetCurrentExecutablePath()))
                    .ContinueWith(t =>
                    {
                        if (t.IsFaulted || t.Result == null) return;
                        cachedAuthenticodeInfo = t.Result;
                        if (t.Result.IsValid)
                        {
                            Dispatcher.BeginInvoke(new Action(UpdateVersionBadgeText));
                        }
                    });

                // Register HKCU majorcraft:// safely on background thread (never clobbers installed profile copy with Downloads copy)
                string exePath = UpdaterService.GetCurrentExecutablePath();
                _ = Task.Run(() => SystemIntegrationService.RegisterProtocolHandler(config, exePath));

                // Start Named Pipe IPC so majorcraft:// links work even when window is already open or in tray!
                ipcCts = SystemIntegrationService.StartSingleInstanceIpcServer(req =>
                {
                    Dispatcher.BeginInvoke(new Action(() => HandleProtocolRequest(req)));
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

                // Parallel bootstrap network calls: catalog, server ping, launcher manifest (+ runtime mirror), news feed, season
                await Task.WhenAll(
                    RefreshCatalogFromSiteAsync(silent: true),
                    RefreshServerStatusAsync(),
                    CheckForLauncherUpdateAsync(silent: true),
                    RefreshNewsFeedAsync(),
                    RefreshSeasonFromSiteAsync());

                statusTimer.Start();
                UpdateIdleDiscordPresence();

                if (startupProtocolRequest != null)
                    HandleProtocolRequest(startupProtocolRequest);
            }
            catch (Exception ex)
            {
                AppendLog("[MajorCraft] Ошибка инициализации: " + ex.Message);
            }
        }

        private void MainWindow_StateChanged(object sender, EventArgs e)
        {
            bool max = WindowState == WindowState.Maximized;
            MaximizeIconPath.Data = Geometry.Parse(max
                ? "M3.5,1.5 H10.5 V8.5 M1.5,3.5 H8.5 V10.5 H1.5 Z"
                : "M1.5,1.5 H10.5 V10.5 H1.5 Z");
            RootShellBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
            SyncWinterSnowRunningState();
        }

        private void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!isExitingApp && IsGameRunning && config.Preferences.MinimizeToTray)
            {
                e.Cancel = true;
                HideToTray("Minecraft работает. Лаунчер свёрнут в системный трей.");
                return;
            }

            try { ipcCts?.Cancel(); ipcCts?.Dispose(); } catch { }
            try { launchCts?.Cancel(); launchCts?.Dispose(); } catch { }
            try { runningGameProcess?.Dispose(); runningGameProcess = null; } catch { }
            toastTimer.Stop();
            statusTimer.Stop();
            logFlushTimer.Stop();
            gameSessionTimer.Stop();
            winterSnowTimer.Stop();
            discordRpc.Dispose();
            trayService.Dispose();
            fileLogger?.Dispose();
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
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            var items = new[]
            {
                new ComboBoxItem { Tag = GpuService.PresetAuto, Content = GpuService.GetPresetDisplayName(GpuService.PresetAuto, primaryGpu, lang) },
                new ComboBoxItem { Tag = GpuService.PresetUltra, Content = GpuService.GetPresetDisplayName(GpuService.PresetUltra, primaryGpu, lang) },
                new ComboBoxItem { Tag = GpuService.PresetFast, Content = GpuService.GetPresetDisplayName(GpuService.PresetFast, primaryGpu, lang) },
                new ComboBoxItem { Tag = GpuService.PresetOff, Content = GpuService.GetPresetDisplayName(GpuService.PresetOff, primaryGpu, lang) }
            };
            bool prevInit = isInitializingUi;
            isInitializingUi = true;
            HeroGraphicsPresetCombo.Items.Clear();
            SettingsGraphicsPresetCombo.Items.Clear();
            foreach (var it in items)
            {
                HeroGraphicsPresetCombo.Items.Add(new ComboBoxItem { Tag = it.Tag, Content = it.Content });
                SettingsGraphicsPresetCombo.Items.Add(new ComboBoxItem { Tag = it.Tag, Content = it.Content });
            }
            isInitializingUi = prevInit;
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
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            HeroGpuBadgeText.Text = primaryGpu.GetShortBadge(lang);
            string recName = GpuService.GetPresetShortName(primaryGpu.RecommendedPreset, lang);
            string tierDesc = primaryGpu.IsDiscrete
                ? LocalizationService.F(lang, "GpuDiscreteFmt", primaryGpu.Name, primaryGpu.DedicatedVramMb / 1024.0, recName)
                : LocalizationService.F(lang, "GpuIntegratedFmt", primaryGpu.Name, recName);
            SettingsGpuDescText.Text = tierDesc;
        }

        private void ApplyProfileToUi()
        {
            if (currentProfile == null) return;
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            HeroProfileName.Text = currentProfile.Name ?? "Лёгкий HiTech";
            HeroProfileDesc.Text = currentProfile.Description ?? "";
            BadgeMcVersion.Text = (currentProfile.Minecraft ?? "1.21.1") + " " + (currentProfile.Loader ?? "Fabric").Split(' ')[0];
            BadgePackVersion.Text = LocalizationService.F(lang, "BadgePackFmt", currentProfile.PackVersion ?? "0.5.20");
            string addr = config.GetEffectiveServerAddress(currentProfile);
            HeroIpText.Text = addr;
            MonitorCopyBtn.Content = "IP: " + addr;
            MonitorServerName.Text = currentProfile.Name ?? "Лёгкий HiTech";
            MonitorMcVersion.Text = currentProfile.Minecraft ?? "1.21.1";
            ModsHeaderTitle.Text = LocalizationService.F(lang, "ModsHeaderFmt", (currentProfile.Name ?? "Лёгкий HiTech").ToUpperInvariant());
            ModsMetaSummary.Text = LocalizationService.F(lang, "ModsSummaryFmt",
                currentProfile.Minecraft, currentProfile.Loader, currentProfile.PackVersion, currentProfile.Mods?.Length ?? 0);
            AutoConnectCheck.Content = LocalizationService.F(lang, "ChkAutoConnectFmt", addr);
            RebuildModsCards();
            RefreshPackInstallBadge();
        }

        private string GetIdlePlayButtonLabel()
        {
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            if (currentPackStatus != null)
            {
                if (currentPackStatus.State == PackInstallState.UpdateAvailable)
                    return LocalizationService.T(lang, "PlayUpdate");
                if (currentPackStatus.State == PackInstallState.NotInstalled)
                    return LocalizationService.T(lang, "PlayInstall");
            }
            return LocalizationService.T(lang, "Play");
        }

        private void RefreshPackInstallBadge()
        {
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            currentPackStatus = config.GetPackInstallStatus(currentProfile);
            if (PackUpdateBadge != null && PackUpdateBadgeText != null)
            {
                if (currentPackStatus.State == PackInstallState.UpdateAvailable)
                {
                    PackUpdateBadgeText.Text = !string.IsNullOrWhiteSpace(currentPackStatus.InstalledVersion)
                        && !string.Equals(currentPackStatus.InstalledVersion, currentPackStatus.LatestVersion, StringComparison.OrdinalIgnoreCase)
                        ? LocalizationService.F(lang, "BadgePackUpdateFmt", currentPackStatus.InstalledVersion, currentPackStatus.LatestVersion)
                        : LocalizationService.F(lang, "BadgePackNewFmt", currentPackStatus.LatestVersion);
                    PackUpdateBadge.Visibility = Visibility.Visible;
                }
                else
                {
                    PackUpdateBadge.Visibility = Visibility.Collapsed;
                }
            }
            if (!isBusy && !IsGameRunning && PlayButtonText != null)
                PlayButtonText.Text = GetIdlePlayButtonLabel();
        }

        private void UpdateVersionBadgeText()
        {
            if (LauncherVersionBadgeText == null) return;
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            if (cachedAuthenticodeInfo != null && cachedAuthenticodeInfo.IsValid)
                LauncherVersionBadgeText.Text = LocalizationService.F(lang, "VersionSignedFmt", UpdaterService.GetCurrentVersionString(), cachedAuthenticodeInfo.SignerDisplayName);
            else
                LauncherVersionBadgeText.Text = LocalizationService.F(lang, "VersionOpenSourceFmt", UpdaterService.GetCurrentVersionString());
        }

        private void UpdateDiskUsageText()
        {
            if (DiskUsageText == null) return;
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            DiskUsageText.Text = lastDiskBytes < 0
                ? LocalizationService.T(lang, "DiskUsageCalc")
                : LocalizationService.F(lang, "DiskUsageFmt", lastDiskBytes / 1048576.0);
        }

        private void ApplyPreferencesToUi()
        {
            var p = config.Preferences;
            ulong totalRam = LauncherConfig.GetTotalPhysicalMemoryMb();
            RamSlider.Maximum = Math.Min(12288, Math.Max(4096, ((int)(totalRam / 1024) - 1) * 1024));
            RamSlider.Value = Math.Min(RamSlider.Maximum, Math.Max(0, p.RamMb));

            AutoConnectCheck.IsChecked = p.AutoConnect;
            HighPerfGpuCheck.IsChecked = p.HighPerfGpu;
            FullscreenCheck.IsChecked = p.Fullscreen;
            HideOnLaunchCheck.IsChecked = p.HideOnLaunch;
            MinimizeToTrayCheck.IsChecked = p.MinimizeToTray;
            UseZgcCheck.IsChecked = p.UseZgc;
            DiscordRpcCheck.IsChecked = p.DiscordRpc;
            if (WinterThemeCheck != null) WinterThemeCheck.IsChecked = p.WinterTheme;
            WinWidthBox.Text = p.WindowWidth.ToString();
            WinHeightBox.Text = p.WindowHeight.ToString();
            CustomServerBox.Text = p.CustomServerAddress ?? "";
            CustomJavaBox.Text = p.CustomJavaPath ?? "";
            if (CustomJvmArgsBox != null) CustomJvmArgsBox.Text = p.CustomJvmArgs ?? "";
            if (LanguageCombo != null) SelectComboByTag(LanguageCombo, LocalizationService.NormalizeLang(p.Language));
            ApplyLocalization();
            SyncPresetComboSelections();
        }

        private void ApplyLocalization()
        {
            string lang = LocalizationService.NormalizeLang(config.Preferences?.Language);
            Title = LocalizationService.T(lang, "WindowTitle");
            if (HeroOriginText != null) HeroOriginText.Text = LocalizationService.T(lang, "HeroOrigin");
            if (SettingsOriginText != null) SettingsOriginText.Text = LocalizationService.T(lang, "SettingsOrigin");
            if (NavHomeLabel != null) NavHomeLabel.Text = LocalizationService.T(lang, "NavHome");
            if (NavModsLabel != null) NavModsLabel.Text = LocalizationService.T(lang, "NavMods");
            if (NavMediaLabel != null) NavMediaLabel.Text = LocalizationService.T(lang, "NavMedia");
            if (NavSettingsLabel != null) NavSettingsLabel.Text = LocalizationService.T(lang, "NavSettings");
            if (NavConsoleLabel != null) NavConsoleLabel.Text = LocalizationService.T(lang, "NavConsole");
            if (NavHome != null) NavHome.ToolTip = LocalizationService.T(lang, "NavHomeTip");
            if (NavMods != null) NavMods.ToolTip = LocalizationService.T(lang, "NavModsTip");
            if (NavMedia != null) NavMedia.ToolTip = LocalizationService.T(lang, "NavMediaTip");
            if (NavSettings != null) NavSettings.ToolTip = LocalizationService.T(lang, "NavSettingsTip");
            if (NavConsole != null) NavConsole.ToolTip = LocalizationService.T(lang, "NavConsoleTip");
            if (RailForumBtn != null) RailForumBtn.ToolTip = LocalizationService.T(lang, "RailForumTip");
            if (RailMapBtn != null) RailMapBtn.ToolTip = LocalizationService.T(lang, "RailMapTip");
            if (RailSiteBtn != null) RailSiteBtn.ToolTip = LocalizationService.T(lang, "RailSiteTip");
            if (RailUpdateDot != null) RailUpdateDot.ToolTip = LocalizationService.T(lang, "RailUpdateTip");
            if (MinimizeButton != null) MinimizeButton.ToolTip = LocalizationService.T(lang, "WinMinTip");
            if (MaximizeButton != null) MaximizeButton.ToolTip = LocalizationService.T(lang, "WinMaxTip");
            if (CloseButton != null) CloseButton.ToolTip = LocalizationService.T(lang, "WinCloseTip");

            if (BadgeCrossplayText != null) BadgeCrossplayText.Text = LocalizationService.T(lang, "BadgeCrossplay");
            if (InstallBannerTitleText != null) InstallBannerTitleText.Text = LocalizationService.T(lang, "InstallBannerTitle");
            if (InstallBannerSubText != null) InstallBannerSubText.Text = LocalizationService.T(lang, "InstallBannerSub");
            if (InstallBannerBtn != null) InstallBannerBtn.Content = LocalizationService.T(lang, "InstallBannerBtn");
            if (UpdateNowBtn != null && !isUpdating) UpdateNowBtn.Content = LocalizationService.T(lang, "UpdateNowBtn");
            if (HeroFolderBtn != null) HeroFolderBtn.Content = LocalizationService.T(lang, "FolderBtn");
            if (CancelLaunchButton != null) CancelLaunchButton.Content = LocalizationService.T(lang, "Cancel");
            if (StopGameButton != null)
            {
                StopGameButton.Content = LocalizationService.T(lang, "Stop");
                StopGameButton.ToolTip = LocalizationService.T(lang, "StopTip");
            }
            if (FallbackNews1Title != null) FallbackNews1Title.Text = LocalizationService.T(lang, "FallbackNews1Title");
            if (FallbackNews1Body != null) FallbackNews1Body.Text = LocalizationService.T(lang, "FallbackNews1Body");
            if (FallbackNews2Title != null) FallbackNews2Title.Text = LocalizationService.T(lang, "FallbackNews2Title");
            if (FallbackNews2Body != null) FallbackNews2Body.Text = LocalizationService.T(lang, "FallbackNews2Body");

            if (CrashSafeShadersBtn != null) CrashSafeShadersBtn.Content = LocalizationService.T(lang, "CrashSafeShadersBtn");
            if (CrashSafeG1Btn != null) CrashSafeG1Btn.Content = LocalizationService.T(lang, "CrashSafeG1Btn");
            if (CrashZipBtn != null) CrashZipBtn.Content = LocalizationService.T(lang, "CrashZipBtn");
            if (CrashCopyBtn != null) CrashCopyBtn.Content = LocalizationService.T(lang, "CrashCopyBtn");
            if (CrashForumBtn != null) CrashForumBtn.Content = LocalizationService.T(lang, "CrashForumBtn");
            if (CrashConsoleBtn != null) CrashConsoleBtn.Content = LocalizationService.T(lang, "CrashConsoleBtn");

            if (LoginUserLabelText != null) LoginUserLabelText.Text = LocalizationService.T(lang, "LoginUserLabel");
            if (LoginPassLabelText != null) LoginPassLabelText.Text = LocalizationService.T(lang, "LoginPassLabel");
            if (LoginSubmitBtn != null && LoginSubmitBtn.IsEnabled) LoginSubmitBtn.Content = LocalizationService.T(lang, "LoginSubmitBtn");
            if (CancelAddAccountBtn != null) CancelAddAccountBtn.Content = LocalizationService.T(lang, "Cancel");
            if (RegisterLinkText != null) RegisterLinkText.Text = LocalizationService.T(lang, "RegisterLink");
            if (ForgotPassLinkText != null) ForgotPassLinkText.Text = LocalizationService.T(lang, "ForgotPassLink");
            if (CabinetLinkText != null) CabinetLinkText.Text = LocalizationService.T(lang, "CabinetLink");
            if (Drag3dHintText != null) Drag3dHintText.Text = LocalizationService.T(lang, "Drag3dHint");
            if (Skin3DViewer != null) Skin3DViewer.ToolTip = LocalizationService.T(lang, "Drag3dTip");
            if (ProfileAvatarBorder != null) ProfileAvatarBorder.ToolTip = LocalizationService.T(lang, "AvatarPassportTip");
            if (PoseWalkBtn != null) PoseWalkBtn.Content = LocalizationService.T(lang, "PoseWalk");
            if (PoseIdleBtn != null) PoseIdleBtn.Content = LocalizationService.T(lang, "PoseIdle");
            if (PoseBackBtn != null) PoseBackBtn.Content = LocalizationService.T(lang, "PoseBack");
            if (UploadSkinBtn != null) UploadSkinBtn.Content = LocalizationService.T(lang, "SkinUploadBtn");
            if (SelectCapeBtn != null) SelectCapeBtn.Content = LocalizationService.T(lang, "CapeBtn");
            if (CabinetBtn != null) CabinetBtn.Content = LocalizationService.T(lang, "CabinetBtn");
            if (LogoutBtn != null) LogoutBtn.Content = LocalizationService.T(lang, "LogoutBtn");

            if (MonitorTitleText != null) MonitorTitleText.Text = LocalizationService.T(lang, "MonitorTitle");
            if (RexTitleText != null) RexTitleText.Text = LocalizationService.T(lang, "RexTitle");
            if (EcoForumBtn != null) EcoForumBtn.Content = LocalizationService.T(lang, "EcoForumBtn");
            if (EcoMapBtn != null) EcoMapBtn.Content = LocalizationService.T(lang, "EcoMapBtn");
            if (EcoWikiBtn != null) EcoWikiBtn.Content = LocalizationService.T(lang, "EcoWikiBtn");

            if (ModsRepairBtn != null) ModsRepairBtn.Content = LocalizationService.T(lang, "ModsRepairBtn");
            if (ModsRefreshBtn != null) ModsRefreshBtn.Content = LocalizationService.T(lang, "ModsRefreshBtn");
            if (ModsFolderBtn != null) ModsFolderBtn.Content = LocalizationService.T(lang, "ModsFolderBtn");
            if (ModSearchPlaceholder != null) ModSearchPlaceholder.Text = LocalizationService.T(lang, "ModSearchPlaceholder");
            if (ModCatAll != null) ModCatAll.Content = LocalizationService.T(lang, "ModCatAll");
            if (ModCatContent != null) ModCatContent.Content = LocalizationService.T(lang, "ModCatContent");
            if (ModCatUi != null) ModCatUi.Content = LocalizationService.T(lang, "ModCatUi");
            if (ModCatFps != null) ModCatFps.Content = LocalizationService.T(lang, "ModCatFps");
            if (ModCatShaders != null) ModCatShaders.Content = LocalizationService.T(lang, "ModCatShaders");
            if (ModCatSocial != null) ModCatSocial.Content = LocalizationService.T(lang, "ModCatSocial");
            if (ModCatUtils != null) ModCatUtils.Content = LocalizationService.T(lang, "ModCatUtils");
            if (ModsEmptyText != null) ModsEmptyText.Text = LocalizationService.T(lang, "ModsEmptyTitle");
            if (ModsResetFilterBtn != null) ModsResetFilterBtn.Content = LocalizationService.T(lang, "ModsResetFilterBtn");

            if (MediaHeaderTitle != null) MediaHeaderTitle.Text = LocalizationService.T(lang, "MediaHeader");
            if (MediaHeaderSub != null) MediaHeaderSub.Text = LocalizationService.T(lang, "MediaSub");
            if (MediaRefreshBtn != null) MediaRefreshBtn.Content = LocalizationService.T(lang, "MediaRefreshBtn");
            if (MediaOpenScreensBtn != null) MediaOpenScreensBtn.Content = LocalizationService.T(lang, "MediaOpenScreensBtn");
            if (MediaForumShareBtn != null) MediaForumShareBtn.Content = LocalizationService.T(lang, "MediaForumShareBtn");
            if (MediaBackupWorldsBtn != null) MediaBackupWorldsBtn.Content = LocalizationService.T(lang, "MediaBackupWorldsBtn");
            if (MediaEmptyText != null) MediaEmptyText.Text = LocalizationService.T(lang, "MediaEmptyScreens");
            if (MediaShadersTitleText != null) MediaShadersTitleText.Text = LocalizationService.T(lang, "MediaShadersTitle");
            if (MediaPacksTitleText != null) MediaPacksTitleText.Text = LocalizationService.T(lang, "MediaPacksTitle");
            if (MediaWorldsTitleText != null) MediaWorldsTitleText.Text = LocalizationService.T(lang, "MediaWorldsTitle");
            if (MediaShadersOpenLink != null) MediaShadersOpenLink.Text = LocalizationService.T(lang, "MediaOpenLink");
            if (MediaPacksOpenLink != null) MediaPacksOpenLink.Text = LocalizationService.T(lang, "MediaOpenLink");

            if (SettingsPerfHeaderText != null) SettingsPerfHeaderText.Text = LocalizationService.T(lang, "SettingsPerfHeader");
            if (SettingsRamLabelText != null) SettingsRamLabelText.Text = LocalizationService.T(lang, "SettingsRamLabel");
            if (SettingsGpuTitleText != null) SettingsGpuTitleText.Text = LocalizationService.T(lang, "SettingsGpuTitle");
            if (HighPerfGpuCheck != null) HighPerfGpuCheck.Content = LocalizationService.T(lang, "ChkHighPerfGpu");
            if (UseZgcCheck != null) UseZgcCheck.Content = LocalizationService.T(lang, "ChkUseZgc");
            if (FullscreenCheck != null) FullscreenCheck.Content = LocalizationService.T(lang, "ChkFullscreen");
            if (HideOnLaunchCheck != null) HideOnLaunchCheck.Content = LocalizationService.T(lang, "ChkHideOnLaunch");
            if (MinimizeToTrayCheck != null) MinimizeToTrayCheck.Content = LocalizationService.T(lang, "ChkMinimizeToTray");
            if (DiscordRpcCheck != null) DiscordRpcCheck.Content = LocalizationService.T(lang, "ChkDiscordRpc");
            if (WinterThemeCheck != null) WinterThemeCheck.Content = LocalizationService.T(lang, "ChkWinterTheme");
            if (WinterBannerTitleText != null) WinterBannerTitleText.Text = LocalizationService.T(lang, "WinterBannerTitle");
            if (WinterBannerSubText != null) WinterBannerSubText.Text = SeasonService.FormatBannerSubtitle(lang, DateTime.UtcNow);
            if (WinterBannerCabinetBtn != null) WinterBannerCabinetBtn.Content = LocalizationService.T(lang, "WinterBannerCabinetBtn");
            if (SettingsWinSizeLabelText != null) SettingsWinSizeLabelText.Text = LocalizationService.T(lang, "SettingsWinSizeLabel");
            if (SettingsSaveShortBtn != null) SettingsSaveShortBtn.Content = LocalizationService.T(lang, "SettingsSaveShortBtn");
            if (SettingsCustomServerLabelText != null) SettingsCustomServerLabelText.Text = LocalizationService.T(lang, "SettingsCustomServerLabel");
            if (SettingsCustomJavaLabelText != null) SettingsCustomJavaLabelText.Text = LocalizationService.T(lang, "SettingsCustomJavaLabel");
            if (SettingsBrowseJavaBtn != null) SettingsBrowseJavaBtn.Content = LocalizationService.T(lang, "SettingsBrowseBtn");
            if (SettingsJvmLabelText != null) SettingsJvmLabelText.Text = LocalizationService.T(lang, "SettingsJvmLabel");
            if (SettingsLangLabelText != null) SettingsLangLabelText.Text = LocalizationService.T(lang, "SettingsLangLabel");
            if (SettingsApplyBtn != null) SettingsApplyBtn.Content = LocalizationService.T(lang, "SettingsApplyBtn");
            if (SettingsStorageHeaderText != null) SettingsStorageHeaderText.Text = LocalizationService.T(lang, "SettingsStorageHeader");
            if (CheckUpdatesBtn != null) CheckUpdatesBtn.Content = LocalizationService.T(lang, "CheckUpdatesBtn");
            if (InstallProfileBtn != null) InstallProfileBtn.Content = LocalizationService.T(lang, "InstallProfileBtn");
            if (RepairClientBtn != null) RepairClientBtn.Content = LocalizationService.T(lang, "RepairClientBtn");
            if (OpenDataDirBtn != null) OpenDataDirBtn.Content = LocalizationService.T(lang, "OpenDataDirBtn");
            if (OpenGameDirBtn != null) OpenGameDirBtn.Content = LocalizationService.T(lang, "OpenGameDirBtn");
            if (ClearCacheBtn != null) ClearCacheBtn.Content = LocalizationService.T(lang, "ClearCacheBtn");
            if (SaveDiagBtn != null) SaveDiagBtn.Content = LocalizationService.T(lang, "SaveDiagBtn");
            if (ReportForumBtn != null) ReportForumBtn.Content = LocalizationService.T(lang, "ReportForumBtn");
            if (ReportBugBtn != null) ReportBugBtn.Content = LocalizationService.T(lang, "ReportBugBtn");
            if (ResetPrefsBtn != null) ResetPrefsBtn.Content = LocalizationService.T(lang, "ResetPrefsBtn");

            if (LogFilterAll != null) LogFilterAll.Content = LocalizationService.T(lang, "LogFilterAll");
            if (LogFilterErr != null) LogFilterErr.Content = LocalizationService.T(lang, "LogFilterErr");
            if (LogFilterLauncher != null) LogFilterLauncher.Content = LocalizationService.T(lang, "LogFilterLauncher");
            if (LogSearchPlaceholder != null) LogSearchPlaceholder.Text = LocalizationService.T(lang, "LogSearchPlaceholder");
            if (ConsoleZipBtn != null) ConsoleZipBtn.Content = LocalizationService.T(lang, "CrashZipBtn");
            if (CopyConsoleBtn != null) CopyConsoleBtn.Content = LocalizationService.T(lang, "CopyBtn");
            if (ClearConsoleBtn != null) ClearConsoleBtn.Content = LocalizationService.T(lang, "ClearBtn");
            if (ConsoleAutoScrollCheck != null) ConsoleAutoScrollCheck.Content = LocalizationService.T(lang, "AutoScroll");

            InitializePresetCombos();
            SyncPresetComboSelections();
            ApplyGpuInfoToUi();
            UpdateRamLabels();
            UpdateVersionBadgeText();
            UpdateDiskUsageText();
            if (currentProfile != null)
            {
                BadgePackVersion.Text = LocalizationService.F(lang, "BadgePackFmt", currentProfile.PackVersion ?? "0.5.20");
                ModsHeaderTitle.Text = LocalizationService.F(lang, "ModsHeaderFmt", (currentProfile.Name ?? "Лёгкий HiTech").ToUpperInvariant());
                ModsMetaSummary.Text = LocalizationService.F(lang, "ModsSummaryFmt",
                    currentProfile.Minecraft, currentProfile.Loader, currentProfile.PackVersion, currentProfile.Mods?.Length ?? 0);
                AutoConnectCheck.Content = LocalizationService.F(lang, "ChkAutoConnectFmt", config.GetEffectiveServerAddress(currentProfile));
                RebuildModsCards();
            }
            RefreshPackInstallBadge();
            if (lastServerStatus != null)
                RenderServerStatus(lastServerStatus);
            else
            {
                if (NavOnlineText != null) NavOnlineText.Text = LocalizationService.T(lang, "CheckingStatus");
                if (MonitorStatusLine != null) MonitorStatusLine.Text = LocalizationService.T(lang, "CheckingServer");
                if (RexStatusLine != null) RexStatusLine.Text = LocalizationService.T(lang, "RexChecking");
            }
            trayService.ApplyLanguage(lang);
            if (ViewMedia != null && ViewMedia.Visibility == Visibility.Visible)
                RefreshMediaTab();
        }

        private void Language_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializingUi) return;
            if (LanguageCombo?.SelectedItem is ComboBoxItem ci && ci.Tag is string lang)
            {
                config.Preferences.Language = LocalizationService.NormalizeLang(lang);
                config.SavePreferences();
                ApplyLocalization();
                UpdateAccountUi();
            }
        }

        private void UpdateRamLabels()
        {
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            int val = (int)RamSlider.Value;
            ulong totalRam = LauncherConfig.GetTotalPhysicalMemoryMb();
            int effective = val < 1024 ? config.GetRecommendedRamMb() : val;
            if (val < 1024)
            {
                RamValueLabel.Text = LocalizationService.F(lang, "RamAutoFmt", effective);
                HeroRamText.Text = LocalizationService.F(lang, "HeroRamAutoFmt", effective / 1024.0);
            }
            else
            {
                RamValueLabel.Text = LocalizationService.F(lang, "RamManualFmt", val);
                HeroRamText.Text = LocalizationService.F(lang, "HeroRamManualFmt", val / 1024.0);
            }
            if (RamSystemHint != null)
                RamSystemHint.Text = LocalizationService.F(lang, "RamSystemHintFmt", totalRam / 1024.0, config.GetRecommendedRamMb());
            if (HeroGcText != null)
            {
                bool useZgc = config.Preferences.UseZgc && Environment.ProcessorCount > 4 && effective >= 3584;
                HeroGcText.Text = useZgc ? "Java 21 ZGC · " : "Java 21 G1GC · ";
            }

            string zone = LauncherConfig.EvaluateRamZone(effective, totalRam);
            if (zone == "danger")
            {
                RamZoneText.Text = LocalizationService.T(lang, "RamZoneDanger");
                RamZoneText.Foreground = ToastErrBrush;
                RamZonePill.Background = DangerPillBgBrush;
                RamZonePill.BorderBrush = DangerPillBorderBrush;
            }
            else if (zone == "warn")
            {
                RamZoneText.Text = LocalizationService.T(lang, "RamZoneWarn");
                RamZoneText.Foreground = LogWarnBrush;
                RamZonePill.Background = WarnPillBgBrush;
                RamZonePill.BorderBrush = WarnPillBorderBrush;
            }
            else
            {
                RamZoneText.Text = LocalizationService.T(lang, "RamZoneOptimal");
                RamZoneText.Foreground = ToastOkBrush;
                RamZonePill.Background = OkPillBgBrush;
                RamZonePill.BorderBrush = OkPillBorderBrush;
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
                    lastServerStatus = status;
                    RenderServerStatus(status);
                });
            }
            finally
            {
                isRefreshingStatus = false;
            }
        }

        private void RenderServerStatus(ServerStatusInfo status)
        {
            if (status == null) return;
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            if (status.Online)
            {
                NavOnlineDot.Fill = (Brush)FindResource("EmeraldBrush");
                NavOnlinePill.BorderBrush = OnlinePillBorderBrush;
                NavOnlineText.Text = LocalizationService.F(lang, "NavOnlineFmt", status.Players, status.MaxPlayers);
                MonitorTotalText.Text = string.Format("{0} / {1}", status.Players, status.MaxPlayers);
                MonitorTotalText.Foreground = ToastOkBrush;
                MonitorTotalBadge.Background = OkPillBgBrush;
                MonitorTotalBadge.BorderBrush = PlayerChipBorderBrush;
                MonitorRingCount.Text = status.Players.ToString();
                MonitorStatusLine.Text = status.LatencyMs > 0
                    ? LocalizationService.F(lang, "MonitorOnlineLatencyFmt", status.LatencyMs)
                    : LocalizationService.T(lang, "MonitorServerOnline");
                MonitorStatusLine.Foreground = (Brush)FindResource("EmeraldBrush");
                MonitorRingArc.Stroke = (Brush)FindResource("EmeraldBrush");
                UpdateRingArc(status.Players, Math.Max(1, status.MaxPlayers));

                RexStatusLine.Text = status.Players > 0
                    ? LocalizationService.F(lang, "RexOnlinePlayersFmt", status.Players, status.MaxPlayers)
                    : LocalizationService.T(lang, "RexOnlineClear");
                RexStatusLine.Foreground = ToastOkBrush;
                RexGuardBorder.Background = RexOnlineBgBrush;
                RexGuardBorder.BorderBrush = RexOnlineBorderBrush;
                RexAvatarFrame.BorderBrush = RexOnlineAvatarBorderBrush;

                lastMonitorRatio = Math.Max(0.05, Math.Min(1.0, (double)status.Players / Math.Max(1, status.MaxPlayers)));
                UpdateMonitorBarFillWidth();

                PlayerChipsPanel.Children.Clear();
                if (status.PlayerNames != null && status.PlayerNames.Count > 0)
                {
                    foreach (string nick in status.PlayerNames)
                    {
                        string playerNick = nick;
                        var chip = new Border
                        {
                            Background = PlayerChipBgBrush,
                            BorderBrush = PlayerChipBorderBrush,
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(99),
                            Padding = new Thickness(8, 2, 8, 2),
                            Margin = new Thickness(0, 0, 5, 4),
                            Cursor = Cursors.Hand,
                            ToolTip = LocalizationService.F(lang, "PlayerChipTipFmt", playerNick),
                            Child = new TextBlock { Text = playerNick, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = PlayerChipTextBrush }
                        };
                        chip.MouseEnter += (s, e) => chip.BorderBrush = (Brush)FindResource("VioletBrush");
                        chip.MouseLeave += (s, e) => chip.BorderBrush = PlayerChipBorderBrush;
                        chip.MouseLeftButtonUp += (s, e) => OpenUrl(LauncherConfig.BuildPlayerPassportUrl(config?.Bootstrap?.SiteUrl, playerNick));
                        PlayerChipsPanel.Children.Add(chip);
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
                NavOnlinePill.BorderBrush = OfflinePillBorderBrush;
                NavOnlineText.Text = LocalizationService.T(lang, "NavOffline");
                MonitorTotalText.Text = LocalizationService.T(lang, "MonitorOffline");
                MonitorTotalText.Foreground = ToastErrBrush;
                MonitorTotalBadge.Background = DangerPillBgBrush;
                MonitorTotalBadge.BorderBrush = OfflinePillBorderBrush;
                MonitorRingCount.Text = "0";
                MonitorStatusLine.Text = LocalizationService.T(lang, "MonitorNoResponse");
                MonitorStatusLine.Foreground = (Brush)FindResource("DangerBrush");
                MonitorRingArc.Stroke = (Brush)FindResource("DangerBrush");
                UpdateRingArc(0, 24);
                lastMonitorRatio = 0;
                UpdateMonitorBarFillWidth();
                PlayerChipsPanel.Visibility = Visibility.Collapsed;

                RexStatusLine.Text = LocalizationService.T(lang, "RexOffline");
                RexStatusLine.Foreground = ToastErrBrush;
                RexGuardBorder.Background = RexOfflineBgBrush;
                RexGuardBorder.BorderBrush = RexOfflineBorderBrush;
                RexAvatarFrame.BorderBrush = RexOfflineAvatarBorderBrush;
            }
        }

        private void UpdateMonitorBarFillWidth()
        {
            if (MonitorBarFill == null) return;
            if (lastMonitorRatio <= 0)
            {
                MonitorBarFill.Width = 0;
                return;
            }
            double trackW = MonitorBarTrack != null && MonitorBarTrack.ActualWidth > 40 ? MonitorBarTrack.ActualWidth : 264.0;
            MonitorBarFill.Width = Math.Round(trackW * lastMonitorRatio);
        }

        private void MonitorBarTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateMonitorBarFillWidth();

        private void UpdateProgressFillWidth()
        {
            if (ProgressFill == null) return;
            double containerWidth = Math.Max(100, ProgressBarTrack != null && ProgressBarTrack.ActualWidth > 0 ? ProgressBarTrack.ActualWidth : 400);
            ProgressFill.Width = containerWidth * lastProgressPct / 100.0;
        }

        private void ProgressBarTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateProgressFillWidth();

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

            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            LoginSubmitBtn.IsEnabled = false;
            LoginSubmitBtn.Content = LocalizationService.T(lang, "LoggingInBtn");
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
                LoginSubmitBtn.Content = LocalizationService.T(config?.Preferences?.Language, "LoginSubmitBtn");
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
            if (IsGameRunning)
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
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            SetLaunchBusy(true, forceRepair ? LocalizationService.T(lang, "CheckingFiles") : LocalizationService.T(lang, "Preparing"));
            try { launchCts?.Dispose(); } catch { }
            launchCts = new CancellationTokenSource();
            var ct = launchCts.Token;

            var progress = new Progress<ProgressUpdate>(u =>
            {
                ProgressCard.Visibility = Visibility.Visible;
                ProgressStageText.Text = u.StageTitle ?? LocalizationService.T(lang, "Preparing");
                ProgressDetailText.Text = u.Detail ?? "";
                ProgressSpeedText.Text = FormatSpeedAndEta(u.SpeedBytesPerSec, u.EtaSeconds);
                lastProgressPct = u.Percent < 0 ? 35 : Math.Max(2, Math.Min(100, u.Percent));
                UpdateProgressFillWidth();
            });

            try
            {
                try
                {
                    ((IProgress<ProgressUpdate>)progress).Report(new ProgressUpdate
                    {
                        StageTitle = "Проверка обновлений сборки…",
                        Detail = "Сверка каталога с world404.ru",
                        Percent = 3
                    });
                    var refreshTask = RefreshCatalogFromSiteAsync(silent: true);
                    await Task.WhenAny(refreshTask, Task.Delay(3000, ct));
                }
                catch (OperationCanceledException) { throw; }
                catch { /* offline fallback to cached catalog */ }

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
                    RefreshPackInstallBadge();
                    SetLaunchBusy(false);
                    RefreshDiskUsageAsync();
                    ShowToast(lang == "en" ? "Client files verified and restored!" : "Файлы клиента проверены и восстановлены!");
                    return;
                }

                // Step 5: Launch Minecraft!
                RefreshPackInstallBadge();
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
                    code => Dispatcher.BeginInvoke(new Action(() => OnGameExited(code)))
                );

                PlayButtonText.Text = LocalizationService.T(lang, "InGamePrefix") + " · 00:00";
                PlayButtonIcon.Text = "●";
                PlayButton.IsEnabled = false;
                CancelLaunchButton.Visibility = Visibility.Collapsed;
                StopGameButton.Visibility = Visibility.Visible;
                gameSessionTimer.Start();

                trayService.UpdateGameState(true, "МайорКрафт · " + (currentProfile?.Name ?? "HiTech"));
                bool winterActive = SeasonService.IsWinterSeasonActive(DateTime.UtcNow, serverWinterOverride);
                string rpcDetails = winterActive
                    ? LocalizationService.F(lang, "DiscordWinterInGameFmt", currentProfile?.Name ?? "Лёгкий HiTech")
                    : ("Играет на МайорКрафт · " + (currentProfile?.Name ?? "Лёгкий HiTech"));
                string rpcState = winterActive
                    ? ("world404.ru · Fabric " + gameCtx.MinecraftVersion + " · 2027")
                    : ("world404.ru · Fabric " + gameCtx.MinecraftVersion);
                discordRpc.UpdatePresenceAsync(rpcDetails, rpcState, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

                ShowToast("Minecraft запускается — приятной игры!");
                RefreshDiskUsageAsync();

                Skin3DViewer?.SetExternalPause(true);
                SyncWinterSnowRunningState();
                isBusy = false;
                if (launchCts != null)
                {
                    try { launchCts.Dispose(); } catch { }
                    launchCts = null;
                }
                if (config.Preferences.HideOnLaunch)
                {
                    await Task.Delay(1800);
                    if (IsGameRunning)
                    {
                        if (config.Preferences.MinimizeToTray)
                            HideToTray("Minecraft запущен. Лаунчер ждёт в трее.");
                        else
                            WindowState = WindowState.Minimized;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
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
            DrainPendingLogsToHistory();

            gameSessionTimer.Stop();
            try { runningGameProcess?.Dispose(); } catch { }
            runningGameProcess = null;
            Skin3DViewer?.SetExternalPause(false);
            ProgressCard.Visibility = Visibility.Collapsed;
            StopGameButton.Visibility = Visibility.Collapsed;
            SetLaunchBusy(false);

            trayService.UpdateGameState(false, "МайорКрафт — Лаунчер");
            UpdateIdleDiscordPresence();
            RestoreFromTray();
            SyncWinterSnowRunningState();

            // Analyze EVERY non-zero exit code including -1 (GLFW/OpenGL/Fabric early crash)!
            if (exitCode != 0)
            {
                string logSnapshot = string.Join("\n", logHistory.Skip(Math.Max(0, logHistory.Count - 250)).Select(x => x.Text));
                var diag = CrashAnalyzer.Analyze(exitCode, logSnapshot, config.GetInstanceDir(currentProfile), config.GetEffectiveRamMb(), earlyCrash, gameStartedUtc);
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
            string prefix = LocalizationService.T(config?.Preferences?.Language, "InGamePrefix");
            TimeSpan elapsed = DateTime.UtcNow - gameStartedUtc;
            PlayButtonText.Text = elapsed.TotalHours >= 1
                ? string.Format("{0} · {1:hh\\:mm\\:ss}", prefix, elapsed)
                : string.Format("{0} · {1:mm\\:ss}", prefix, elapsed);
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
                        string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
                        pendingUpdate = res;
                        string ver = res.LatestVersion != null ? res.LatestVersion.ToString(3) : (res.Manifest?.Version ?? "next");
                        UpdateBannerTitle.Text = res.IsMandatory
                            ? LocalizationService.F(lang, "UpdateBannerMandatoryFmt", ver)
                            : LocalizationService.F(lang, "UpdateBannerAvailableFmt", ver);
                        UpdateBannerNotes.Text = string.IsNullOrWhiteSpace(res.Manifest?.Notes)
                            ? LocalizationService.T(lang, "UpdateBannerDefaultNotes")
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
                lastProgressPct = u.Percent < 0 ? 35 : Math.Max(4, Math.Min(100, u.Percent));
                UpdateProgressFillWidth();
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

        private async void SaveDiagnosticsZip_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                FileName = "MajorCraft-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".zip",
                Filter = "Архив диагностики (*.zip)|*.zip"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                string report = BuildDiagnosticsReport();
                string logPath = fileLogger.CurrentLogPath;
                string instanceDir = config.GetInstanceDir(currentProfile);
                string crashReport = lastCrashDiagnosis?.CrashReportPath;
                ShowToast("Собираем ZIP-диагностику…");
                await Task.Run(() => CrashAnalyzer.CreateDiagnosticsZip(dlg.FileName, report, logPath, instanceDir, crashReport));
                ShowToast("ZIP-архив диагностики сохранён (секреты скрыты)!");
            }
            catch (Exception ex)
            {
                ShowToast("Ошибка сохранения ZIP: " + ex.Message, isError: true);
            }
        }

        private void OpenConsoleFromCrash_Click(object sender, RoutedEventArgs e) => NavConsole.IsChecked = true;
        private void DismissCrashBanner_Click(object sender, RoutedEventArgs e) => CrashBanner.Visibility = Visibility.Collapsed;

        private void SetLaunchBusy(bool busy, string busyLabel = null)
        {
            isBusy = busy;
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            PlayButton.IsEnabled = !busy;
            PlayButtonText.Text = busy
                ? (string.IsNullOrWhiteSpace(busyLabel) ? LocalizationService.T(lang, "Preparing") : busyLabel)
                : GetIdlePlayButtonLabel();
            PlayButtonIcon.Text = busy ? "…" : "▶";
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
            else if (NavMedia != null && NavMedia.IsChecked == true) activeView = ViewMedia;
            else if (NavSettings.IsChecked == true) activeView = ViewSettings;
            else if (NavConsole.IsChecked == true) activeView = ViewConsole;

            ViewHome.Visibility = ReferenceEquals(activeView, ViewHome) ? Visibility.Visible : Visibility.Collapsed;
            ViewMods.Visibility = ReferenceEquals(activeView, ViewMods) ? Visibility.Visible : Visibility.Collapsed;
            if (ViewMedia != null) ViewMedia.Visibility = ReferenceEquals(activeView, ViewMedia) ? Visibility.Visible : Visibility.Collapsed;
            ViewSettings.Visibility = ReferenceEquals(activeView, ViewSettings) ? Visibility.Visible : Visibility.Collapsed;
            ViewConsole.Visibility = ReferenceEquals(activeView, ViewConsole) ? Visibility.Visible : Visibility.Collapsed;

            if (ReferenceEquals(activeView, ViewSettings))
                RefreshDiskUsageAsync();
            else if (ReferenceEquals(activeView, ViewMods))
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RecalculateModCardWidths));
            else if (ReferenceEquals(activeView, ViewMedia))
                RefreshMediaTab();
            else if (ReferenceEquals(activeView, ViewConsole))
                EnsureConsoleRendered();

            AnimateViewEnter(activeView);
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var mods = Keyboard.Modifiers;
            if ((mods & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (e.Key == Key.D1 || e.Key == Key.NumPad1) { NavHome.IsChecked = true; e.Handled = true; return; }
                if (e.Key == Key.D2 || e.Key == Key.NumPad2) { NavMods.IsChecked = true; e.Handled = true; return; }
                if (e.Key == Key.D3 || e.Key == Key.NumPad3) { NavMedia.IsChecked = true; e.Handled = true; return; }
                if (e.Key == Key.D4 || e.Key == Key.NumPad4) { NavSettings.IsChecked = true; e.Handled = true; return; }
                if (e.Key == Key.D5 || e.Key == Key.NumPad5) { NavConsole.IsChecked = true; e.Handled = true; return; }
                if (e.Key == Key.F)
                {
                    if (ViewMods.Visibility == Visibility.Visible) { ModSearchBox.Focus(); ModSearchBox.SelectAll(); e.Handled = true; return; }
                    if (ViewConsole.Visibility == Visibility.Visible) { LogSearchBox.Focus(); LogSearchBox.SelectAll(); e.Handled = true; return; }
                }
                if (e.Key == Key.Enter && ViewHome.Visibility == Visibility.Visible && PlayButton.IsEnabled && !isBusy && !IsGameRunning)
                {
                    PlayButton_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.F5)
            {
                if (ViewHome.Visibility == Visibility.Visible)
                {
                    _ = RefreshServerStatusAsync();
                    _ = RefreshCatalogFromSiteAsync(silent: false);
                    e.Handled = true;
                }
                else if (ViewMods.Visibility == Visibility.Visible)
                {
                    _ = RefreshCatalogFromSiteAsync(silent: false);
                    e.Handled = true;
                }
                else if (ViewMedia.Visibility == Visibility.Visible)
                {
                    RefreshMediaTab();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Escape)
            {
                if (ModSearchBox != null && ModSearchBox.IsKeyboardFocusWithin && !string.IsNullOrEmpty(ModSearchBox.Text))
                {
                    ModSearchBox.Clear();
                    e.Handled = true;
                }
                else if (LogSearchBox != null && LogSearchBox.IsKeyboardFocusWithin && !string.IsNullOrEmpty(LogSearchBox.Text))
                {
                    LogSearchBox.Clear();
                    e.Handled = true;
                }
            }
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
            HeroParallaxTransform.BeginAnimation(TranslateTransform.XProperty, null);
            HeroParallaxTransform.BeginAnimation(TranslateTransform.YProperty, null);
            Point pos = e.GetPosition(HeroCardBorder);
            double nx = (pos.X / HeroCardBorder.ActualWidth) - 0.5;
            double ny = (pos.Y / HeroCardBorder.ActualHeight) - 0.5;
            HeroParallaxTransform.X = -nx * 10.0;
            HeroParallaxTransform.Y = -ny * 7.0;
        }

        private void HeroCard_MouseLeave(object sender, MouseEventArgs e)
        {
            double fromX = HeroParallaxTransform.X;
            double fromY = HeroParallaxTransform.Y;
            HeroParallaxTransform.X = 0;
            HeroParallaxTransform.Y = 0;
            HeroParallaxTransform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(fromX, 0, TimeSpan.FromMilliseconds(260)) { FillBehavior = FillBehavior.Stop });
            HeroParallaxTransform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(260)) { FillBehavior = FillBehavior.Stop });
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
            SyncWinterSnowRunningState();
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
            SyncWinterSnowRunningState();
        }

        // ==================== SEASONAL WINTER 2027 THEME (0% CPU IN-GAME) ====================

        private async Task RefreshSeasonFromSiteAsync()
        {
            try
            {
                var sn = await pingService.FetchSeasonAsync(config.Bootstrap?.SiteUrl);
                if (sn != null)
                {
                    serverWinterOverride = sn.Active;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        ApplySeasonalThemeUi();
                        if (!IsGameRunning) UpdateIdleDiscordPresence();
                    });
                }
            }
            catch { }
        }

        private void UpdateIdleDiscordPresence()
        {
            string lang = LocalizationService.NormalizeLang(config.Preferences?.Language);
            bool winter = SeasonService.IsWinterSeasonActive(DateTime.UtcNow, serverWinterOverride);
            if (winter)
            {
                discordRpc.UpdatePresenceAsync(
                    LocalizationService.T(lang, "DiscordWinterLauncher"),
                    (currentProfile?.Name ?? "Лёгкий HiTech") + " · world404.ru · 2027");
            }
            else
            {
                discordRpc.UpdatePresenceAsync(
                    "В лаунчере МайорКрафт",
                    (currentProfile?.Name ?? "Лёгкий HiTech") + " · world404.ru");
            }
        }

        private void ApplySeasonalThemeUi()
        {
            bool seasonActive = SeasonService.IsWinterSeasonActive(DateTime.UtcNow, serverWinterOverride);
            bool winterUi = seasonActive && (config.Preferences?.WinterTheme != false);
            string lang = LocalizationService.NormalizeLang(config.Preferences?.Language);

            if (WinterSeasonBanner != null)
            {
                WinterSeasonBanner.Visibility = seasonActive ? Visibility.Visible : Visibility.Collapsed;
                if (seasonActive)
                {
                    if (WinterBannerTitleText != null) WinterBannerTitleText.Text = LocalizationService.T(lang, "WinterBannerTitle");
                    if (WinterBannerSubText != null) WinterBannerSubText.Text = SeasonService.FormatBannerSubtitle(lang, DateTime.UtcNow);
                    if (WinterBannerCabinetBtn != null) WinterBannerCabinetBtn.Content = LocalizationService.T(lang, "WinterBannerCabinetBtn");
                }
            }

            if (GlowLeftStop0 != null && GlowLeftStop1 != null && GlowRightStop0 != null && GlowRightStop1 != null)
            {
                if (winterUi)
                {
                    GlowLeftStop0.Color = Color.FromRgb(0x38, 0xBD, 0xF8);
                    GlowLeftStop1.Color = Color.FromArgb(0x00, 0x38, 0xBD, 0xF8);
                    GlowRightStop0.Color = Color.FromRgb(0xFA, 0xCC, 0x15);
                    GlowRightStop1.Color = Color.FromArgb(0x00, 0xFA, 0xCC, 0x15);
                }
                else
                {
                    GlowLeftStop0.Color = Color.FromRgb(0x8B, 0x5C, 0xF6);
                    GlowLeftStop1.Color = Color.FromArgb(0x00, 0x8B, 0x5C, 0xF6);
                    GlowRightStop0.Color = Color.FromRgb(0xFF, 0x6B, 0x2B);
                    GlowRightStop1.Color = Color.FromArgb(0x00, 0xFF, 0x6B, 0x2B);
                }
            }

            if (WinterSnowCanvas != null)
            {
                WinterSnowCanvas.Visibility = winterUi ? Visibility.Visible : Visibility.Collapsed;
                if (winterUi && snowParticles.Count == 0)
                {
                    InitWinterSnowParticles();
                }
                else if (!winterUi && snowParticles.Count > 0)
                {
                    WinterSnowCanvas.Children.Clear();
                    snowParticles.Clear();
                }
            }
            SyncWinterSnowRunningState();
        }

        private void InitWinterSnowParticles()
        {
            if (WinterSnowCanvas == null) return;
            WinterSnowCanvas.Children.Clear();
            snowParticles.Clear();
            var rng = new Random(2027404);
            var iceBrush = FreezeBrush(Color.FromArgb(0x88, 0xE0, 0xF2, 0xFE));
            var cyanBrush = FreezeBrush(Color.FromArgb(0x6E, 0x7D, 0xD3, 0xFC));
            var goldBrush = FreezeBrush(Color.FromArgb(0x78, 0xFD, 0xE6, 0x8A));

            for (int i = 0; i < 28; i++)
            {
                double sz = 2.0 + rng.NextDouble() * 3.2;
                double startX = rng.NextDouble() * 1180.0;
                double startY = rng.NextDouble() * 720.0;
                var tt = new TranslateTransform(startX, startY);
                var ell = new System.Windows.Shapes.Ellipse
                {
                    Width = sz,
                    Height = sz,
                    Fill = (i % 7 == 0) ? goldBrush : ((i % 3 == 0) ? cyanBrush : iceBrush),
                    IsHitTestVisible = false,
                    RenderTransform = tt
                };
                var sp = new SnowParticle
                {
                    Shape = ell,
                    Transform = tt,
                    X = startX,
                    Y = startY,
                    Vx = (rng.NextDouble() - 0.5) * 0.45,
                    Vy = 0.55 + rng.NextDouble() * 1.15,
                    Phase = rng.NextDouble() * Math.PI * 2.0,
                    Size = sz
                };
                WinterSnowCanvas.Children.Add(ell);
                snowParticles.Add(sp);
            }
        }

        private void SyncWinterSnowRunningState()
        {
            if (winterSnowTimer == null) return;
            bool shouldRun = SeasonService.IsWinterSeasonActive(DateTime.UtcNow, serverWinterOverride)
                && (config.Preferences?.WinterTheme != false)
                && !IsGameRunning
                && IsVisible
                && WindowState != WindowState.Minimized;
            if (shouldRun)
            {
                if (!winterSnowTimer.IsEnabled) winterSnowTimer.Start();
            }
            else
            {
                if (winterSnowTimer.IsEnabled) winterSnowTimer.Stop();
            }
        }

        private void TickWinterSnow()
        {
            if (WinterSnowCanvas == null || snowParticles.Count == 0) return;
            double w = ActualWidth > 100 ? ActualWidth : 1180.0;
            double h = ActualHeight > 100 ? ActualHeight : 720.0;
            double t = winterSnowClock.Elapsed.TotalSeconds;
            for (int i = 0; i < snowParticles.Count; i++)
            {
                var p = snowParticles[i];
                p.X += p.Vx + Math.Sin(t * 0.9 + p.Phase) * 0.32;
                p.Y += p.Vy;
                if (p.Y > h + 6)
                {
                    p.Y = -6;
                    p.X = (p.X + 137.0) % w;
                }
                if (p.X < -6) p.X = w + 6;
                if (p.X > w + 6) p.X = -6;
                p.Transform.X = p.X;
                p.Transform.Y = p.Y;
            }
        }

        // ==================== SETTINGS & MISC HANDLERS ====================

        private void ProfileSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializingUi) return;
            if (isBusy || isUpdating || IsGameRunning)
            {
                SyncProfileSelectorSelection();
                ShowToast("Сначала заверши запуск или закрой Minecraft", isError: true);
                return;
            }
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
                string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
                string eff = GpuService.ResolveEffectivePreset(preset, primaryGpu);
                string prefix = lang == "en" ? "Graphics preset: " : "Пресет графики: ";
                ShowToast(prefix + GpuService.GetPresetDisplayName(preset, primaryGpu, lang) + " (" + GpuService.GetPresetShortName(eff, lang) + ")");
            }
        }

        private void ModFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (!isInitializingUi) FilterModsCards();
        }

        private void ModSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            ModSearchPlaceholder.Visibility = string.IsNullOrEmpty(ModSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (!isInitializingUi) FilterModsCards();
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
            if (WinterThemeCheck != null) config.Preferences.WinterTheme = WinterThemeCheck.IsChecked == true;
            discordRpc.Enabled = config.Preferences.DiscordRpc;
            if (!discordRpc.Enabled) discordRpc.ClearPresenceAsync();
            ApplySeasonalThemeUi();
            UpdateRamLabels();
            config.SavePreferences();
        }

        private async void BrowseJava_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new OpenFileDialog
                {
                    Title = "Выбери javaw.exe (Java 21+ x64)",
                    Filter = "Java Executable (javaw.exe;java.exe)|javaw.exe;java.exe|Все файлы (*.*)|*.*"
                };
                if (dlg.ShowDialog(this) == true)
                {
                    string chosen = dlg.FileName;
                    CustomJavaBox.Text = chosen;
                    var probed = await Task.Run(() => RuntimeManager.ProbeJava(chosen));
                    if (probed == null || probed.MajorVersion < 21 || !probed.Is64Bit)
                        ShowToast("Внимание: выбранная Java не является 64-bit Java 21+!", isError: true);
                    else
                        ShowToast("Выбрана Java " + probed.MajorVersion + " x64 — нажми «Применить параметры»");
                }
            }
            catch (Exception ex)
            {
                ShowToast("Ошибка проверки Java: " + ex.Message, isError: true);
            }
        }

        private void AdvancedSetting_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SaveAdvancedSettings_Click(sender, new RoutedEventArgs());
            }
        }

        private void SaveAdvancedSettings_Click(object sender, RoutedEventArgs e)
        {
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            if (!LauncherConfig.TryValidateWindowSize(WinWidthBox.Text, WinHeightBox.Text, out int w, out int h))
            {
                WinWidthBox.Text = config.Preferences.WindowWidth.ToString();
                WinHeightBox.Text = config.Preferences.WindowHeight.ToString();
                ShowToast(LocalizationService.T(lang, "SettingsInvalidWinSizeToast"), isError: true);
                return;
            }
            config.Preferences.WindowWidth = w;
            config.Preferences.WindowHeight = h;
            config.Preferences.CustomServerAddress = CustomServerBox.Text.Trim();
            config.Preferences.CustomJavaPath = CustomJavaBox.Text.Trim();
            if (CustomJvmArgsBox != null) config.Preferences.CustomJvmArgs = CustomJvmArgsBox.Text.Trim();
            config.SavePreferences();
            ApplyProfileToUi();
            ShowToast(LocalizationService.T(lang, "SettingsSavedToast"));
            _ = RefreshServerStatusAsync();
        }

        private void ClearCache_Click(object sender, RoutedEventArgs e)
        {
            if (isBusy || isUpdating || IsGameRunning)
            {
                ShowToast("Дождись окончания загрузки или закрой игру перед очисткой кэша.", isError: true);
                return;
            }
            long freed = config.ClearTemporaryCaches();
            RefreshDiskUsageAsync();
            ShowToast(string.Format("Кэш загрузок очищен (освобождено {0:F1} МБ)", freed / 1048576.0));
        }

        private void RefreshDiskUsageAsync()
        {
            Task.Run(() =>
            {
                long bytes = config.CalculateDirectorySizeBytes(config.DataDir);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    lastDiskBytes = bytes;
                    UpdateDiskUsageText();
                }));
            });
        }

        private void ResetPrefs_Click(object sender, RoutedEventArgs e)
        {
            string keepLang = LocalizationService.NormalizeLang(config.Preferences.Language);
            config.Preferences.RamMb = 0;
            config.Preferences.AutoConnect = true;
            config.Preferences.HighPerfGpu = true;
            config.Preferences.Fullscreen = false;
            config.Preferences.HideOnLaunch = true;
            config.Preferences.MinimizeToTray = true;
            config.Preferences.UseZgc = true;
            config.Preferences.DiscordRpc = true;
            config.Preferences.WinterTheme = true;
            config.Preferences.GraphicsPreset = GpuService.PresetAuto;
            config.Preferences.WindowWidth = 1280;
            config.Preferences.WindowHeight = 720;
            config.Preferences.CustomServerAddress = "";
            config.Preferences.CustomJavaPath = "";
            config.Preferences.CustomJvmArgs = "";
            config.Preferences.Language = keepLang;
            config.SavePreferences();
            isInitializingUi = true;
            ApplyPreferencesToUi();
            isInitializingUi = false;
            ApplyProfileToUi();
            ShowToast(keepLang == "en" ? "Settings reset to recommended defaults" : "Настройки сброшены на рекомендуемые");
        }

        private void OpenWebsite_Click(object sender, RoutedEventArgs e) => OpenUrl(config.Bootstrap.SiteUrl);
        private void OpenForum_Click(object sender, RoutedEventArgs e) => OpenUrl(LauncherConfig.BuildPortalUrl(config?.Bootstrap?.SiteUrl, "/forum"));
        private void OpenForumGuides_Click(object sender, RoutedEventArgs e) => OpenUrl(LauncherConfig.BuildPortalUrl(config?.Bootstrap?.SiteUrl, "/forum/new?cat=guides"));
        private void OpenMap_Click(object sender, RoutedEventArgs e) => OpenUrl(LauncherConfig.BuildPortalUrl(config?.Bootstrap?.SiteUrl, "/map/"));
        private void OpenWiki_Click(object sender, RoutedEventArgs e) => OpenUrl(LauncherConfig.BuildPortalUrl(config?.Bootstrap?.SiteUrl, "/wiki"));
        private void OpenMyPassport_Click(object sender, MouseButtonEventArgs e)
        {
            if (currentAccount != null && !string.IsNullOrWhiteSpace(currentAccount.Username))
                OpenUrl(LauncherConfig.BuildPlayerPassportUrl(config?.Bootstrap?.SiteUrl, currentAccount.Username));
            else
                OpenUrl(config.Bootstrap.AccountUrl);
        }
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
                FileName = "Hitech-" + (currentProfile.PackVersion ?? "0.3.1") + ".mrpack",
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
            ToastText.Foreground = isError ? ToastErrBrush : ToastOkBrush;
            ToastBanner.BorderBrush = isError ? (Brush)FindResource("DangerBrush") : (Brush)FindResource("EmeraldBrush");
            ToastBanner.Visibility = Visibility.Visible;
            toastTimer.Stop();
            toastTimer.Start();
        }

        internal static bool IsSafeHttpUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri uri)) return false;
            return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        }

        private static void OpenUrl(string url)
        {
            if (!IsSafeHttpUrl(url)) return;
            try
            {
                using (Process.Start(new ProcessStartInfo(url.Trim()) { UseShellExecute = true })) { }
            }
            catch { }
        }

        private static void OpenLocalScreenshot(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return;
            try
            {
                string canonical = Path.GetFullPath(fullPath);
                if (!File.Exists(canonical)) return;
                string ext = Path.GetExtension(canonical);
                if (!string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
                    return;
                using (Process.Start(new ProcessStartInfo(canonical) { UseShellExecute = true })) { }
            }
            catch { }
        }

        private static void OpenFolder(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                using (Process.Start("explorer.exe", GameLauncher.QuoteArgument(path))) { }
            }
            catch { }
        }
    }
}
