using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MajorCraftLauncher.Core;

namespace MajorCraftLauncher
{
    public partial class MainWindow
    {
        private int skinLoadGeneration;

        private string GetSkinCacheDir()
        {
            string dir = Path.Combine(config.DataDir, "cache", "skins");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string BuildSafeTextureCachePath(string cacheDir, string uuid, string suffix)
        {
            if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(suffix)) return null;
            string safeId = uuid.Replace("-", "").Trim();
            if (safeId.Length < 16 || safeId.Length > 64) return null;
            foreach (char c in safeId)
            {
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return null;
            }
            string safeSuffix = suffix.Trim();
            if (safeSuffix.Length == 0 || safeSuffix.Length > 24) return null;
            foreach (char c in safeSuffix)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!ok) return null;
            }
            return LauncherConfig.SafeCombineUnderRoot(cacheDir, safeId + "_" + safeSuffix + ".png");
        }

        private byte[] TryReadCachedTexture(string uuid, string suffix)
        {
            try
            {
                string path = BuildSafeTextureCachePath(GetSkinCacheDir(), uuid, suffix);
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) return File.ReadAllBytes(path);
            }
            catch { }
            return null;
        }

        private void TryWriteCachedTexture(string uuid, string suffix, byte[] bytes)
        {
            try
            {
                string path = BuildSafeTextureCachePath(GetSkinCacheDir(), uuid, suffix);
                if (string.IsNullOrEmpty(path)) return;
                if (bytes != null && bytes.Length > 32)
                    LauncherConfig.AtomicWriteBytes(path, bytes);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private void UpdateAccountUi()
        {
            string lang = config.Preferences?.Language;
            bool showProfile = currentAccount != null && !isAddingAccountMode;
            LoginFormPanel.Visibility = showProfile ? Visibility.Collapsed : Visibility.Visible;
            LoggedInPanel.Visibility = showProfile ? Visibility.Visible : Visibility.Collapsed;
            RefreshSkinBtn.Visibility = showProfile ? Visibility.Visible : Visibility.Collapsed;
            AddAccountBtn.Visibility = showProfile ? Visibility.Visible : Visibility.Collapsed;
            CancelAddAccountBtn.Visibility = (!showProfile && savedAccounts.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
            AuthCardTitle.Text = showProfile
                ? LocalizationService.T(lang, "ProfileTitle")
                : (isAddingAccountMode ? LocalizationService.T(lang, "AddAccountTitle") : LocalizationService.T(lang, "AuthTitle"));

            if (showProfile)
            {
                ProfileUsernameText.Text = currentAccount.Username;
                bool multi = savedAccounts.Count > 1;
                AccountSwitcherCombo.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
                ProfileUsernameText.Visibility = multi ? Visibility.Collapsed : Visibility.Visible;
                LoginErrorText.Visibility = Visibility.Collapsed;
                bool isSlim = string.Equals(currentAccount.SkinModel, "slim", StringComparison.OrdinalIgnoreCase);
                AccountSubLabel.Text = isSlim ? "world404.ru · Slim" : "world404.ru · Classic";
                if (SkinModelToggleBtn != null)
                    SkinModelToggleBtn.Content = isSlim ? "Slim" : "Classic";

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
            string prevSkinUrl = acc.SkinUrl;
            string prevCapeUrl = acc.CapeUrl;
            string prevModel = acc.SkinModel;

            bool ok = await authService.ValidateOrRefreshAsync(acc);
            if (!ok)
            {
                Dispatcher.Invoke(() =>
                {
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
            bool stillActive = false;
            Dispatcher.Invoke(() =>
            {
                stillActive = ReferenceEquals(currentAccount, acc);
                if (stillActive) config.SaveSession(acc);
            });
            if (!stillActive) return;

            bool textureChanged = !string.Equals(prevSkinUrl, acc.SkinUrl, StringComparison.Ordinal)
                || !string.Equals(prevCapeUrl, acc.CapeUrl, StringComparison.Ordinal)
                || !string.Equals(prevModel, acc.SkinModel, StringComparison.OrdinalIgnoreCase);
            if (textureChanged)
                await LoadSkinAndAvatarAsync(acc, forceRefresh: false);
        }

        private async Task LoadSkinAndAvatarAsync(ActiveAccount acc, bool forceRefresh)
        {
            if (acc == null) return;
            int gen = ++skinLoadGeneration;

            if (!forceRefresh)
            {
                var cached = await Task.Run(() => Tuple.Create(
                    TryReadCachedTexture(acc.Uuid, "skin"),
                    TryReadCachedTexture(acc.Uuid, "cape")));
                if (cached.Item1 != null && gen == skinLoadGeneration)
                {
                    var cachedHead = await authService.LoadAvatarHeadAsync(acc, cached.Item1);
                    Dispatcher.Invoke(() =>
                    {
                        if (gen != skinLoadGeneration || !ReferenceEquals(currentAccount, acc)) return;
                        ProfileAvatarImg.Source = cachedHead;
                        Skin3DViewer.SetSkin(cached.Item1, acc.SkinModel, cached.Item2);
                    });
                }
            }

            byte[] skinBytes = await authService.DownloadSkinBytesAsync(acc, forceRefresh);
            byte[] capeBytes = await authService.DownloadCapeBytesAsync(acc, forceRefresh);
            if (gen != skinLoadGeneration) return;

            _ = Task.Run(() =>
            {
                if (skinBytes != null) TryWriteCachedTexture(acc.Uuid, "skin", skinBytes);
                TryWriteCachedTexture(acc.Uuid, "cape", capeBytes);
            });

            var headBmp = await authService.LoadAvatarHeadAsync(acc, skinBytes);
            Dispatcher.Invoke(() =>
            {
                if (gen != skinLoadGeneration || !ReferenceEquals(currentAccount, acc)) return;
                ProfileAvatarImg.Source = headBmp;
                Skin3DViewer.SetSkin(skinBytes, acc.SkinModel, capeBytes);
                bool isSlim = string.Equals(acc.SkinModel, "slim", StringComparison.OrdinalIgnoreCase);
                AccountSubLabel.Text = isSlim ? "world404.ru · Slim" : "world404.ru · Classic";
                if (SkinModelToggleBtn != null)
                    SkinModelToggleBtn.Content = isSlim ? "Slim" : "Classic";
            });
        }

        private async void RefreshSkin_Click(object sender, RoutedEventArgs e)
        {
            if (currentAccount == null) return;
            try
            {
                ShowToast("Обновляем 3D-скин с world404.ru…");
                await LoadSkinAndAvatarAsync(currentAccount, forceRefresh: true);
                config.SaveSession(currentAccount);
                ShowToast("Скин обновлён!");
            }
            catch (Exception ex)
            {
                ShowToast("Не удалось обновить скин: " + ex.Message, isError: true);
            }
        }

        private void SkinPose_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string pose)
            {
                Skin3DViewer?.SetPose(pose);
            }
        }

        private async void UploadSkin_Click(object sender, RoutedEventArgs e)
        {
            if (currentAccount == null) return;
            var dlg = new OpenFileDialog
            {
                Title = "Выбери PNG-файл скина (64×64 .. 1024×1024 или 2:1, до 1 МБ)",
                Filter = "PNG Скин (*.png)|*.png"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                byte[] bytes = await Task.Run(() => File.ReadAllBytes(dlg.FileName));
                bool isSlim = string.Equals(currentAccount.SkinModel, "slim", StringComparison.OrdinalIgnoreCase);
                ShowToast("Загружаем скин на world404.ru…");
                await authService.UploadSkinAsync(currentAccount, config.Bootstrap.SiteUrl, bytes, isSlim);
                config.SaveSession(currentAccount);
                await LoadSkinAndAvatarAsync(currentAccount, forceRefresh: true);
                ShowToast("Скин успешно загружен!");
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message, isError: true);
            }
        }

        private async void ToggleSkinModel_Click(object sender, RoutedEventArgs e)
        {
            if (currentAccount == null) return;
            bool nextSlim = !string.Equals(currentAccount.SkinModel, "slim", StringComparison.OrdinalIgnoreCase);
            try
            {
                await authService.UpdateSkinModelAsync(currentAccount, config.Bootstrap.SiteUrl, nextSlim);
                config.SaveSession(currentAccount);
                await LoadSkinAndAvatarAsync(currentAccount, forceRefresh: false);
                ShowToast("Модель скина: " + (nextSlim ? "Slim (3px)" : "Classic (4px)"));
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message, isError: true);
            }
        }

        private async void SelectCape_Click(object sender, RoutedEventArgs e)
        {
            if (currentAccount == null) return;
            try
            {
                var capes = await authService.FetchCabinetCapesAsync(currentAccount, config.Bootstrap.SiteUrl);
                if (capes.Count == 0)
                {
                    OpenUrl(config.Bootstrap.AccountUrl);
                    return;
                }
                var menu = new ContextMenu();
                var uploadItem = new MenuItem { Header = "⬆ Загрузить свой HD-плащ (PNG/JPG)…" };
                uploadItem.Click += async (s2, e2) => await UploadCustomCapeFromDialogAsync();
                menu.Items.Add(uploadItem);
                var removeItem = new MenuItem { Header = "Без плаща" };
                removeItem.Click += async (s2, e2) => await ApplyCapeChoiceAsync(null, "Плащ снят");
                menu.Items.Add(removeItem);
                menu.Items.Add(new Separator());

                foreach (var cape in capes)
                {
                    string prefix = cape.Equipped ? "✓ " : (cape.Unlocked ? "   " : "🔒 ");
                    var item = new MenuItem
                    {
                        Header = prefix + cape.Name + (cape.Unlocked ? "" : " (" + cape.RuleText + ")"),
                        IsEnabled = cape.Unlocked
                    };
                    var chosen = cape;
                    item.Click += async (s2, e2) => await ApplyCapeChoiceAsync(chosen.Id, "Надет плащ: " + chosen.Name);
                    menu.Items.Add(item);
                }

                menu.PlacementTarget = sender as UIElement;
                menu.IsOpen = true;
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message, isError: true);
            }
        }

        private async Task UploadCustomCapeFromDialogAsync()
        {
            if (currentAccount == null) return;
            var dlg = new OpenFileDialog
            {
                Title = "Выбери картинку или готовый 2:1 HD-плащ (PNG/JPG)",
                Filter = "Изображения (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                byte[] bytes = await Task.Run(() => File.ReadAllBytes(dlg.FileName));
                ShowToast("Готовим и загружаем HD-плащ на world404.ru…");
                await authService.UploadCustomCapeAsync(currentAccount, config.Bootstrap.SiteUrl, bytes);
                config.SaveSession(currentAccount);
                Skin3DViewer.SetPose("back");
                await LoadSkinAndAvatarAsync(currentAccount, forceRefresh: true);
                ShowToast("Свой HD-плащ установлен!");
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message, isError: true);
            }
        }

        private async Task ApplyCapeChoiceAsync(string capeId, string okMessage)
        {
            if (currentAccount == null) return;
            try
            {
                await authService.EquipCapeAsync(currentAccount, config.Bootstrap.SiteUrl, capeId);
                config.SaveSession(currentAccount);
                Skin3DViewer.SetPose("back");
                await LoadSkinAndAvatarAsync(currentAccount, forceRefresh: true);
                ShowToast(okMessage);
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message, isError: true);
            }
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
    }
}
