using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using MajorCraftLauncher.Core;

namespace MajorCraftLauncher
{
    public partial class MainWindow : Window
    {
        private readonly LauncherConfig config;
        private readonly AuthService authService = new AuthService();
        private readonly ServerPingService pingService = new ServerPingService();
        private readonly UpdaterService updaterService = new UpdaterService();
        private readonly RuntimeManager runtimeManager;
        private readonly MinecraftInstaller installer;
        private readonly GameLauncher gameLauncher;
        private readonly ProtocolLaunchRequest startupProtocolRequest;

        private readonly DispatcherTimer statusTimer;
        private readonly DispatcherTimer toastTimer;
        private readonly StringBuilder consoleBuffer = new StringBuilder();

        private ServerProfile currentProfile;
        private ActiveAccount currentAccount;
        private UpdateCheckResult pendingUpdate;
        private CrashDiagnosis lastCrashDiagnosis;
        private CancellationTokenSource launchCts;
        private Process runningGameProcess;
        private bool isBusy;
        private bool isUpdating;
        private bool isPasswordVisible;
        private bool isInitializingUi = true;

        public MainWindow(ProtocolLaunchRequest protocolRequest = null)
        {
            startupProtocolRequest = protocolRequest;
            InitializeComponent();
            config = new LauncherConfig();
            runtimeManager = new RuntimeManager(config, AppendLog);
            installer = new MinecraftInstaller(config, AppendLog);
            gameLauncher = new GameLauncher(config);

            currentProfile = config.Catalog.Profiles[0];
            ApplyProfileToUi();
            ApplyPreferencesToUi();
            DataDirPathText.Text = config.DataDir;

            var sig = UpdaterService.InspectAuthenticode(UpdaterService.GetCurrentExecutablePath());
            LauncherVersionBadgeText.Text = sig.IsValid
                ? string.Format("Версия v{0} · Подписано ({1})", UpdaterService.GetCurrentVersionString(), sig.SignerDisplayName)
                : string.Format("Версия v{0} · Open Source (GitHub)", UpdaterService.GetCurrentVersionString());

            toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
            toastTimer.Tick += (s, e) => { ToastBanner.Visibility = Visibility.Collapsed; toastTimer.Stop(); };

            statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
            statusTimer.Tick += async (s, e) => await RefreshServerStatusAsync();

            isInitializingUi = false;
            Loaded += MainWindow_Loaded;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            AppendLog("[MajorCraft] Лаунчер v" + UpdaterService.GetCurrentVersionString() + " запущен. Каталог данных: " + config.DataDir);
            UpdateRingArc(0, 24);

            // Register HKCU majorcraft:// URI handler for seamless website launch
            SystemIntegrationService.RegisterProtocolHandler(UpdaterService.GetCurrentExecutablePath());

            if (SystemIntegrationService.ShouldSuggestProfileInstall(config))
            {
                InstallPromptBanner.Visibility = Visibility.Visible;
            }

            // Restore saved session if present
            var saved = config.LoadSession();
            if (saved != null)
            {
                currentAccount = saved;
                UpdateAccountUi();
                _ = LoadAvatarAsync(saved);
                _ = ValidateSavedSessionAsync(saved);
            }

            // Refresh online catalog, server status, and launcher update manifest in parallel
            await Task.WhenAll(
                RefreshCatalogFromSiteAsync(silent: true),
                RefreshServerStatusAsync(),
                CheckForLauncherUpdateAsync(silent: true));
            statusTimer.Start();

            // Handle deep-link majorcraft://play?profile=...
            if (startupProtocolRequest != null)
            {
                AppendLog("[Protocol] Открыто по ссылке majorcraft://" + startupProtocolRequest.Action);
                if (startupProtocolRequest.Action == "mods")
                {
                    NavMods.IsChecked = true;
                }
                else if (startupProtocolRequest.Action == "settings")
                {
                    NavSettings.IsChecked = true;
                }
                else if (startupProtocolRequest.Action == "play")
                {
                    if (currentAccount != null && !(pendingUpdate?.IsMandatory == true))
                    {
                        ShowToast("Запуск игры по ссылке с world404.ru…");
                        PlayButton_Click(this, new RoutedEventArgs());
                    }
                    else if (currentAccount == null)
                    {
                        ShowToast("Войди в аккаунт справа, чтобы начать игру →", isError: false);
                        LoginUsernameBox.Focus();
                    }
                }
            }
        }

        private async Task ValidateSavedSessionAsync(ActiveAccount acc)
        {
            bool ok = await authService.ValidateOrRefreshAsync(acc);
            if (!ok)
            {
                Dispatcher.Invoke(() =>
                {
                    AppendLog("[Auth] Сохранённая сессия истекла, требуется повторный вход.");
                    currentAccount = null;
                    config.ClearSession();
                    UpdateAccountUi();
                    ShowToast("Сессия истекла — войди в аккаунт заново", isError: true);
                });
                return;
            }
            config.SaveSession(acc);
            await LoadAvatarAsync(acc);
        }

        private async Task LoadAvatarAsync(ActiveAccount acc)
        {
            var bmp = await authService.LoadAvatarHeadAsync(acc);
            Dispatcher.Invoke(() => { ProfileAvatarImg.Source = bmp; });
        }

        private void ApplyProfileToUi()
        {
            if (currentProfile == null) return;
            HeroProfileName.Text = currentProfile.Name ?? "Лёгкий HiTech";
            HeroProfileDesc.Text = currentProfile.Description ?? "";
            BadgeMcVersion.Text = (currentProfile.Minecraft ?? "1.21.1") + " " + (currentProfile.Loader ?? "Fabric").Split(' ')[0];
            BadgePackVersion.Text = "Сборка " + (currentProfile.PackVersion ?? "0.1.0");
            string addr = config.GetEffectiveServerAddress(currentProfile);
            HeroIpText.Text = addr;
            MonitorCopyBtn.Content = "IP: " + addr;
            ModsMetaSummary.Text = string.Format("Minecraft {0} · {1} · Версия сборки {2}",
                currentProfile.Minecraft, currentProfile.Loader, currentProfile.PackVersion);

            // Rebuild Mods cards
            ModsCardsPanel.Children.Clear();
            if (currentProfile.Mods != null)
            {
                foreach (var mod in currentProfile.Mods)
                {
                    ModsCardsPanel.Children.Add(BuildModCard(mod));
                }
            }
        }

        private UIElement BuildModCard(ModInfo mod)
        {
            var card = new Border
            {
                Width = 315,
                Margin = new Thickness(0, 0, 12, 12),
                Padding = new Thickness(16),
                CornerRadius = new CornerRadius(12),
                Background = (Brush)FindResource("CardBrush"),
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
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(11),
                Margin = new Thickness(0, 0, 14, 0),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0x6B, 0x2B)),
                Background = new LinearGradientBrush(Color.FromArgb(0x38, 0xFF, 0x6B, 0x2B), Color.FromArgb(0x38, 0x8B, 0x5C, 0xF6), 45),
                Child = new TextBlock
                {
                    Text = initials,
                    FontWeight = FontWeights.ExtraBold,
                    FontSize = 13,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xFE, 0xD7, 0xAA)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(badge, 0);
            grid.Children.Add(badge);

            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = mod.Name,
                FontSize = 14.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White
            });
            stack.Children.Add(new TextBlock
            {
                Text = "Версия " + mod.Version,
                FontSize = 12,
                Foreground = (Brush)FindResource("MutedBrush"),
                Margin = new Thickness(0, 3, 0, 0)
            });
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
            FullscreenCheck.IsChecked = p.Fullscreen;
            HideOnLaunchCheck.IsChecked = p.HideOnLaunch;
            UseZgcCheck.IsChecked = p.UseZgc;
            WinWidthBox.Text = p.WindowWidth.ToString();
            WinHeightBox.Text = p.WindowHeight.ToString();
            CustomServerBox.Text = p.CustomServerAddress ?? "";
            CustomJavaBox.Text = p.CustomJavaPath ?? "";
        }

        private void UpdateRamLabels()
        {
            int val = (int)RamSlider.Value;
            if (val < 1024)
            {
                int rec = config.GetRecommendedRamMb();
                RamValueLabel.Text = "Авто (" + rec + " МБ)";
                HeroRamText.Text = "RAM: Авто (" + (rec / 1024.0).ToString("0.#") + " ГБ)";
            }
            else
            {
                RamValueLabel.Text = val + " МБ";
                HeroRamText.Text = "RAM: " + (val / 1024.0).ToString("0.#") + " ГБ";
            }
        }

        private void UpdateAccountUi()
        {
            bool loggedIn = currentAccount != null;
            LoginFormPanel.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
            LoggedInPanel.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
            AuthCardTitle.Text = loggedIn ? "ПРОФИЛЬ ИГРОКА" : "АВТОРИЗАЦИЯ";
            if (loggedIn)
            {
                ProfileUsernameText.Text = currentAccount.Username;
                LoginErrorText.Visibility = Visibility.Collapsed;
            }
        }

        private async Task RefreshCatalogFromSiteAsync(bool silent)
        {
            var fetched = await pingService.FetchCatalogAsync(config.Bootstrap.CatalogUrl);
            if (fetched != null)
            {
                config.UpdateCatalog(fetched.Item1, fetched.Item2);
                currentProfile = config.Catalog.Profiles[0];
                Dispatcher.Invoke(() =>
                {
                    ApplyProfileToUi();
                    if (!silent) ShowToast("Каталог обновлён с world404.ru");
                });
            }
            else if (!silent)
            {
                Dispatcher.Invoke(() => ShowToast("Не удалось связаться с world404.ru — используется локальный каталог", isError: true));
            }
        }

        private async Task RefreshServerStatusAsync()
        {
            string addr = config.GetEffectiveServerAddress(currentProfile);
            var status = await pingService.FetchStatusAsync(config.Bootstrap.SiteUrl, addr);
            Dispatcher.Invoke(() =>
            {
                if (status.Online)
                {
                    NavOnlineDot.Fill = (Brush)FindResource("EmeraldBrush");
                    NavOnlineText.Text = string.Format("Онлайн: {0} / {1}", status.Players, status.MaxPlayers);
                    MonitorTotalText.Text = string.Format("{0} / {1}", status.Players, status.MaxPlayers);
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

                    double ratio = Math.Max(0.05, Math.Min(1.0, (double)status.Players / Math.Max(1, status.MaxPlayers)));
                    MonitorBarFill.Width = Math.Round(248.0 * ratio);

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
                                Margin = new Thickness(0, 0, 5, 5),
                                Child = new TextBlock { Text = nick, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0xBB, 0xF7, 0xD0)) }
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
                    NavOnlineText.Text = "Сервер офлайн";
                    MonitorTotalText.Text = "Офлайн";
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
            double cx = 23.0, cy = 23.0, r = 19.0;
            double endX = cx + r * Math.Cos(rad);
            double endY = cy + r * Math.Sin(rad);
            bool isLarge = angle > 180.0;

            var fig = new PathFigure { StartPoint = new Point(cx, cy - r) };
            fig.Segments.Add(new ArcSegment(new Point(endX, endY), new Size(r, r), 0, isLarge, SweepDirection.Clockwise, true));
            MonitorRingArc.Data = new PathGeometry(new[] { fig });
        }

        // ==================== AUTH HANDLERS ====================

        private async void LoginSubmit_Click(object sender, RoutedEventArgs e)
        {
            await DoLoginAsync();
        }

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
                config.SaveSession(acc);
                LoginPasswordBox.Clear();
                LoginPasswordPlain.Clear();
                UpdateAccountUi();
                _ = LoadAvatarAsync(acc);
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
            currentAccount = null;
            config.ClearSession();
            UpdateAccountUi();
            ShowToast("Вы вышли из аккаунта");
            if (old != null) await authService.InvalidateAsync(old);
        }

        // ==================== LAUNCH PIPELINE ====================

        private async void PlayButton_Click(object sender, RoutedEventArgs e)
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
            if (currentAccount == null)
            {
                ShowToast("Сначала войди в аккаунт МайорКрафт справа →", isError: true);
                LoginUsernameBox.Focus();
                return;
            }

            CrashBanner.Visibility = Visibility.Collapsed;
            lastCrashDiagnosis = null;
            SetLaunchBusy(true);
            launchCts = new CancellationTokenSource();
            var ct = launchCts.Token;

            var progress = new Progress<ProgressUpdate>(u =>
            {
                ProgressCard.Visibility = Visibility.Visible;
                ProgressStageText.Text = u.StageTitle ?? "Подготовка…";
                ProgressDetailText.Text = u.Detail ?? "";
                double containerWidth = Math.Max(100, ProgressBarTrack.ActualWidth > 0 ? ProgressBarTrack.ActualWidth : (ProgressCard.ActualWidth - 78));
                double pct = u.Percent < 0 ? 35 : Math.Max(2, Math.Min(100, u.Percent));
                ProgressFill.Width = containerWidth * pct / 100.0;
            });

            try
            {
                // Ensure session is still fresh
                bool valid = await authService.ValidateOrRefreshAsync(currentAccount, ct);
                if (!valid)
                {
                    currentAccount = null;
                    config.ClearSession();
                    UpdateAccountUi();
                    throw new InvalidOperationException("Сессия истекла. Войди в аккаунт справа заново.");
                }
                config.SaveSession(currentAccount);

                // Step 1: Java 21 & authlib-injector (verified by SHA-256)
                string authlibJar = await runtimeManager.EnsureAuthlibInjectorAsync(progress, ct);
                string javaPath = await runtimeManager.EnsureJava21Async(progress, ct);

                // Step 2-4: Minecraft 1.21.1 + Fabric 0.20.1 + Assets + Modpack
                var gameCtx = await installer.PrepareAllAsync(currentProfile, progress, ct);

                // Step 5: Launch Minecraft!
                ((IProgress<ProgressUpdate>)progress).Report(new ProgressUpdate
                {
                    StageTitle = "Шаг 5/5 · Запуск Minecraft",
                    Detail = "Стартуем Fabric 1.21.1…",
                    Percent = 100
                });

                runningGameProcess = gameLauncher.StartMinecraft(
                    javaPath,
                    authlibJar,
                    gameCtx,
                    currentProfile,
                    currentAccount,
                    AppendLog,
                    code => Dispatcher.Invoke(() => OnGameExited(code))
                );

                PlayButtonText.Text = "ИГРА ЗАПУЩЕНА";
                PlayButton.IsEnabled = false;
                CancelLaunchButton.Visibility = Visibility.Collapsed;
                ShowToast("Minecraft запускается — приятной игры!");

                if (config.Preferences.HideOnLaunch)
                {
                    await Task.Delay(1800);
                    if (runningGameProcess != null && !runningGameProcess.HasExited)
                        WindowState = WindowState.Minimized;
                }
            }
            catch (OperationCanceledException)
            {
                AppendLog("[Launch] Операция отменена пользователем.");
                ShowToast("Запуск отменён");
                ProgressCard.Visibility = Visibility.Collapsed;
                SetLaunchBusy(false);
            }
            catch (Exception ex)
            {
                AppendLog("[ERROR] " + ex);
                ShowToast("Ошибка: " + ex.Message, isError: true);
                ProgressStageText.Text = "Ошибка запуска";
                ProgressDetailText.Text = ex.Message;
                SetLaunchBusy(false);
            }
        }

        private void OnGameExited(int exitCode)
        {
            AppendLog("[Launch] Процесс Minecraft завершился с кодом " + exitCode + ".");
            runningGameProcess = null;
            ProgressCard.Visibility = Visibility.Collapsed;
            SetLaunchBusy(false);

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
                Activate();
            }

            if (exitCode != 0 && exitCode != -1)
            {
                var diag = CrashAnalyzer.Analyze(exitCode, consoleBuffer.ToString(), config.GetInstanceDir(currentProfile), config.GetEffectiveRamMb());
                lastCrashDiagnosis = diag;
                CrashTitleText.Text = diag.Title;
                CrashAdviceText.Text = diag.Advice;
                CrashBanner.Visibility = Visibility.Visible;
                ShowToast("Игра закрылась с ошибкой (код " + exitCode + "). См. подсказку на главном экране.", isError: true);
            }
        }

        // ==================== UPDATER, PROFILE INSTALL & CRASH HANDLERS ====================

        private async Task CheckForLauncherUpdateAsync(bool silent)
        {
            var res = await updaterService.CheckForUpdateAsync(config);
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

        private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            ShowToast("Проверяем обновления на world404.ru…");
            await CheckForLauncherUpdateAsync(silent: false);
        }

        private async void UpdateNow_Click(object sender, RoutedEventArgs e)
        {
            if (isUpdating || isBusy || pendingUpdate == null || !pendingUpdate.UpdateAvailable) return;
            isUpdating = true;
            UpdateNowBtn.IsEnabled = false;
            UpdateNowBtn.Content = "Загрузка…";
            PlayButton.IsEnabled = false;

            var progress = new Progress<ProgressUpdate>(u =>
            {
                ProgressCard.Visibility = Visibility.Visible;
                ProgressStageText.Text = u.StageTitle ?? "Обновление…";
                ProgressDetailText.Text = u.Detail ?? "";
                double containerWidth = Math.Max(100, ProgressBarTrack.ActualWidth > 0 ? ProgressBarTrack.ActualWidth : 400);
                double pct = u.Percent < 0 ? 35 : Math.Max(4, Math.Min(100, u.Percent));
                ProgressFill.Width = containerWidth * pct / 100.0;
            });

            try
            {
                string readyExe = await updaterService.DownloadAndVerifyUpdateAsync(config, pendingUpdate, AppendLog, progress);
                ShowToast("Обновление проверено! Перезапускаем лаунчер…");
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
                ShowToast("Ярлык создан на рабочем столе, протокол majorcraft:// включён!");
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
                string report = BuildDiagnosticsReport();
                Clipboard.SetText(report);
                ShowToast("Диагностика (без токенов) скопирована в буфер!");
            }
            catch { }
        }

        private void OpenConsoleFromCrash_Click(object sender, RoutedEventArgs e)
        {
            NavConsole.IsChecked = true;
        }

        private void DismissCrashBanner_Click(object sender, RoutedEventArgs e)
        {
            CrashBanner.Visibility = Visibility.Collapsed;
        }

        private void SetLaunchBusy(bool busy)
        {
            isBusy = busy;
            PlayButton.IsEnabled = !busy;
            PlayButtonText.Text = busy ? "ПОДГОТОВКА…" : "ИГРАТЬ НА СЕРВЕРЕ";
            PlayButtonIcon.Text = busy ? "⏳" : "▶";
            CancelLaunchButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!busy && launchCts != null)
            {
                launchCts.Dispose();
                launchCts = null;
            }
        }

        private void CancelLaunch_Click(object sender, RoutedEventArgs e)
        {
            launchCts?.Cancel();
        }

        // ==================== NAVIGATION & UI ACTIONS ====================

        private void NavTab_Checked(object sender, RoutedEventArgs e)
        {
            if (isInitializingUi) return;
            ViewHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewMods.Visibility = NavMods.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewConsole.Visibility = NavConsole.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private void GoMods_Click(object sender, RoutedEventArgs e) => NavMods.IsChecked = true;

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private void OpenWebsite_Click(object sender, RoutedEventArgs e) => OpenUrl(config.Bootstrap.SiteUrl);
        private void OpenRegister_Click(object sender, MouseButtonEventArgs e) => OpenUrl(config.Bootstrap.RegisterUrl);
        private void OpenCabinet_Click(object sender, RoutedEventArgs e) => OpenUrl(config.Bootstrap.AccountUrl);
        private void OpenCabinet_Click(object sender, MouseButtonEventArgs e) => OpenUrl(config.Bootstrap.AccountUrl);

        private async void RefreshStatus_Click(object sender, MouseButtonEventArgs e)
        {
            NavOnlineText.Text = "Обновляем…";
            await RefreshServerStatusAsync();
        }

        private async void RefreshCatalog_Click(object sender, RoutedEventArgs e)
        {
            await RefreshCatalogFromSiteAsync(silent: false);
        }

        private void CopyIp_Click(object sender, RoutedEventArgs e) => CopyServerIp();
        private void CopyIp_Click(object sender, MouseButtonEventArgs e) => CopyServerIp();

        private void CopyServerIp()
        {
            string addr = config.GetEffectiveServerAddress(currentProfile);
            try
            {
                Clipboard.SetText(addr);
                ShowToast("IP скопирован: " + addr);
            }
            catch { }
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
                FileName = "Hitech-" + (currentProfile.PackVersion ?? "0.1.0") + ".mrpack",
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

        private void RamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (isInitializingUi) return;
            config.Preferences.RamMb = (int)RamSlider.Value;
            UpdateRamLabels();
            config.SavePreferences();
        }

        private void PreferenceChanged(object sender, RoutedEventArgs e)
        {
            if (isInitializingUi) return;
            config.Preferences.AutoConnect = AutoConnectCheck.IsChecked == true;
            config.Preferences.Fullscreen = FullscreenCheck.IsChecked == true;
            config.Preferences.HideOnLaunch = HideOnLaunchCheck.IsChecked == true;
            config.Preferences.UseZgc = UseZgcCheck.IsChecked == true;
            config.SavePreferences();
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

        private void ResetPrefs_Click(object sender, RoutedEventArgs e)
        {
            config.Preferences.RamMb = 0;
            config.Preferences.AutoConnect = true;
            config.Preferences.Fullscreen = false;
            config.Preferences.HideOnLaunch = true;
            config.Preferences.UseZgc = true;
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

        private string BuildDiagnosticsReport()
        {
            var sig = UpdaterService.InspectAuthenticode(UpdaterService.GetCurrentExecutablePath());
            string raw = string.Join(Environment.NewLine, new[]
            {
                "MajorCraft Launcher v" + UpdaterService.GetCurrentVersionString(),
                "Signed: " + (sig.IsValid ? ("Valid (" + sig.SignerDisplayName + ")") : "NotSigned"),
                "OS: " + Environment.OSVersion,
                "64-bit: " + Environment.Is64BitProcess,
                "Total RAM MB: " + LauncherConfig.GetTotalPhysicalMemoryMb(),
                "Allocated RAM MB: " + config.GetEffectiveRamMb(),
                "Profile: " + (currentProfile?.Id ?? "none") + " (" + (currentProfile?.PackVersion ?? "?") + ")",
                "Minecraft: " + (currentProfile?.Minecraft ?? "?") + " / " + (currentProfile?.Loader ?? "?"),
                "Account logged in: " + (currentAccount != null),
                lastCrashDiagnosis != null ? ("Crash Diagnosis: " + lastCrashDiagnosis.Title + " | " + lastCrashDiagnosis.Advice) : "Crash Diagnosis: none",
                "--- Last Console Lines ---",
                ConsoleTextBox.Text
            });
            return CrashAnalyzer.SanitizeText(raw);
        }

        private void SaveDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog { FileName = "MajorCraft-diagnostics.txt", Filter = "Текст (*.txt)|*.txt" };
            if (dlg.ShowDialog(this) != true) return;
            File.WriteAllText(dlg.FileName, BuildDiagnosticsReport(), LauncherConfig.Utf8NoBom);
            ShowToast("Отчёт диагностики сохранён (секреты скрыты)");
        }

        private void CopyConsole_Click(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(CrashAnalyzer.SanitizeText(ConsoleTextBox.Text)); ShowToast("Лог скопирован в буфер (токены скрыты)"); } catch { }
        }

        private void ClearConsole_Click(object sender, RoutedEventArgs e)
        {
            consoleBuffer.Clear();
            ConsoleTextBox.Clear();
        }

        private void AppendLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            string stamped = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + line;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (consoleBuffer.Length > 120000)
                    consoleBuffer.Remove(0, 40000);
                consoleBuffer.AppendLine(stamped);
                ConsoleTextBox.Text = consoleBuffer.ToString();
                ConsoleTextBox.ScrollToEnd();
            }));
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
