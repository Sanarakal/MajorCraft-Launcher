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
                bool isSlim = string.Equals(acc.SkinModel, "slim", StringComparison.OrdinalIgnoreCase);
                AccountSubLabel.Text = isSlim ? "world404.ru · Slim" : "world404.ru · Classic";
                if (SkinModelToggleBtn != null)
                    SkinModelToggleBtn.Content = isSlim ? "Slim" : "Classic";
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
                Title = "Выбери PNG-файл скина (64×64, 64×32 или 128×128)",
                Filter = "PNG Скин (*.png)|*.png"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                byte[] bytes = File.ReadAllBytes(dlg.FileName);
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
