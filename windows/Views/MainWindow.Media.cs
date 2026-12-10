using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MajorCraftLauncher.Core;

namespace MajorCraftLauncher
{
    public partial class MainWindow
    {
        private int mediaRefreshGeneration;

        private static BitmapImage LoadBitmapFromFileNonLocking(string fullPath, int decodePixelWidth = 0)
        {
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                if (decodePixelWidth > 0) bi.DecodePixelWidth = decodePixelWidth;
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = fs;
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
        }

        private async void RefreshMediaTab()
        {
            if (MediaScreenshotsPanel == null || currentProfile == null) return;
            try
            {
                int gen = ++mediaRefreshGeneration;
                string instanceDir = config.GetInstanceDir(currentProfile);
                string screenshotsDir = Path.Combine(instanceDir, "screenshots");
                string shadersDir = Path.Combine(instanceDir, "shaderpacks");
                string packsDir = Path.Combine(instanceDir, "resourcepacks");
                string savesDir = Path.Combine(instanceDir, "saves");

                var scan = await Task.Run(() =>
                {
                    var allShotFiles = Directory.Exists(screenshotsDir)
                        ? Directory.GetFiles(screenshotsDir, "*.png")
                        : new string[0];
                    var shots = allShotFiles
                        .Select(p => new FileInfo(p))
                        .OrderByDescending(f => f.LastWriteTimeUtc)
                        .Take(24)
                        .Select(fi =>
                        {
                            BitmapImage thumb = null;
                            try { thumb = LoadBitmapFromFileNonLocking(fi.FullName, 320); }
                            catch { }
                            return Tuple.Create(fi, thumb);
                        })
                        .ToList();

                    var shaders = Directory.Exists(shadersDir)
                        ? Directory.GetFiles(shadersDir, "*.zip").Select(Path.GetFileName).OrderBy(x => x).ToList()
                        : new List<string>();
                    var packs = Directory.Exists(packsDir)
                        ? Directory.GetFiles(packsDir, "*.zip").Select(Path.GetFileName).OrderBy(x => x).ToList()
                        : new List<string>();
                    var worlds = Directory.Exists(savesDir)
                        ? Directory.GetDirectories(savesDir).Select(Path.GetFileName).OrderBy(x => x).ToList()
                        : new List<string>();
                    return Tuple.Create(allShotFiles.Length, shots, shaders, packs, worlds);
                });

                if (gen != mediaRefreshGeneration) return;

                MediaScreenshotsPanel.Children.Clear();
                MediaEmptyText.Visibility = scan.Item2.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                foreach (var pair in scan.Item2)
                {
                    MediaScreenshotsPanel.Children.Add(BuildScreenshotCard(pair.Item1, pair.Item2));
                }

                string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
                MediaShadersSummary.Text = scan.Item3.Count > 0 ? string.Join("\n", scan.Item3) : LocalizationService.T(lang, "MediaNoShaders");
                MediaResourcePacksSummary.Text = scan.Item4.Count > 0 ? string.Join("\n", scan.Item4) : LocalizationService.T(lang, "MediaNoPacks");
                MediaWorldsSummary.Text = scan.Item5.Count > 0 ? string.Join("\n", scan.Item5) : LocalizationService.T(lang, "MediaNoWorlds");
                MediaStatsPill.Text = LocalizationService.F(lang, "MediaStatsFmt", scan.Item1, scan.Item3.Count, scan.Item4.Count, scan.Item5.Count);
            }
            catch (Exception ex)
            {
                AppendLog("[Media] Ошибка обновления вкладки: " + ex.Message);
            }
        }

        private UIElement BuildScreenshotCard(FileInfo fi, BitmapImage preloadedThumb)
        {
            var card = new Border
            {
                Width = 224,
                Margin = new Thickness(0, 0, 10, 10),
                CornerRadius = new CornerRadius(11),
                Background = (Brush)FindResource("GlassCardBrush"),
                BorderBrush = (Brush)FindResource("LineBrush"),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                ToolTip = fi.Name + " (" + fi.LastWriteTime.ToString("dd.MM.yyyy HH:mm") + ") · клик — открыть"
            };

            var stack = new StackPanel();
            var imgHost = new Border { Height = 126, Background = (Brush)FindResource("BgBrush"), ClipToBounds = true };
            if (preloadedThumb != null)
            {
                imgHost.Child = new Image { Source = preloadedThumb, Stretch = Stretch.UniformToFill };
            }
            else
            {
                imgHost.Child = new TextBlock { Text = "PNG", Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            }
            stack.Children.Add(imgHost);

            var footer = new Grid { Margin = new Thickness(9, 6, 9, 7) };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var nameTxt = new TextBlock
            {
                Text = fi.Name,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameTxt, 0);
            footer.Children.Add(nameTxt);

            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            var actionsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var copyBtn = new Button
            {
                Content = LocalizationService.T(lang, "MediaCopyBtn"),
                Style = (Style)FindResource("BtnGlass"),
                Padding = new Thickness(7, 2, 7, 2),
                FontSize = 10,
                Margin = new Thickness(6, 0, 0, 0),
                ToolTip = LocalizationService.T(lang, "MediaCopyTip")
            };
            copyBtn.Click += (s, e) =>
            {
                e.Handled = true;
                try
                {
                    var fullImg = LoadBitmapFromFileNonLocking(fi.FullName);
                    Clipboard.SetImage(fullImg);
                    ShowToast(lang == "en" ? "Screenshot copied to clipboard!" : "Скриншот скопирован в буфер обмена!");
                }
                catch (Exception ex) { ShowToast((lang == "en" ? "Error: " : "Ошибка: ") + ex.Message, isError: true); }
            };
            var delBtn = new Button
            {
                Content = "✕",
                Style = (Style)FindResource("WinCtrlBtn"),
                Width = 22,
                Height = 22,
                FontSize = 10,
                Margin = new Thickness(3, 0, 0, 0),
                ToolTip = LocalizationService.T(lang, "MediaDeleteTip")
            };
            delBtn.Click += (s, e) =>
            {
                e.Handled = true;
                string prompt = LocalizationService.F(lang, "MediaDeleteConfirmFmt", fi.Name);
                if (MessageBox.Show(this, prompt, LocalizationService.T(lang, "BrandTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                try
                {
                    if (File.Exists(fi.FullName)) File.Delete(fi.FullName);
                    ShowToast(LocalizationService.T(lang, "MediaDeletedToast"));
                    RefreshMediaTab();
                }
                catch (Exception ex) { ShowToast((lang == "en" ? "Error: " : "Ошибка: ") + ex.Message, isError: true); }
            };
            actionsPanel.Children.Add(copyBtn);
            actionsPanel.Children.Add(delBtn);
            Grid.SetColumn(actionsPanel, 1);
            footer.Children.Add(actionsPanel);
            stack.Children.Add(footer);

            card.Child = stack;
            card.MouseLeftButtonUp += (s, e) => OpenLocalScreenshot(fi.FullName);
            card.MouseEnter += (s, e) => card.BorderBrush = (Brush)FindResource("VioletBrush");
            card.MouseLeave += (s, e) => card.BorderBrush = (Brush)FindResource("LineBrush");
            return card;
        }

        private void MediaRefresh_Click(object sender, RoutedEventArgs e) => RefreshMediaTab();

        private void OpenScreenshotsFolder_Click(object sender, RoutedEventArgs e)
        {
            string dir = Path.Combine(config.GetInstanceDir(currentProfile), "screenshots");
            OpenFolder(dir);
        }

        private void OpenShadersFolder_Click(object sender, RoutedEventArgs e)
        {
            string dir = Path.Combine(config.GetInstanceDir(currentProfile), "shaderpacks");
            OpenFolder(dir);
        }

        private void OpenResourcePacksFolder_Click(object sender, RoutedEventArgs e)
        {
            string dir = Path.Combine(config.GetInstanceDir(currentProfile), "resourcepacks");
            OpenFolder(dir);
        }

        private async void BackupWorlds_Click(object sender, RoutedEventArgs e)
        {
            if (isBackingUpWorlds)
            {
                ShowToast("Резервная копия уже создаётся…");
                return;
            }
            if (IsGameRunning)
            {
                ShowToast("Сначала закрой Minecraft, чтобы не повредить миры при копировании.", isError: true);
                return;
            }
            string savesDir = Path.Combine(config.GetInstanceDir(currentProfile), "saves");
            if (!Directory.Exists(savesDir) || Directory.GetDirectories(savesDir).Length == 0)
            {
                ShowToast("Одиночных миров пока нет (saves/ пуста)", isError: true);
                return;
            }
            var dlg = new SaveFileDialog
            {
                FileName = "MajorCraft-Worlds-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".zip",
                Filter = "ZIP-архив (*.zip)|*.zip"
            };
            if (dlg.ShowDialog(this) != true) return;
            isBackingUpWorlds = true;
            try
            {
                ShowToast("Создаём резервную копию миров…");
                string targetZip = dlg.FileName;
                string tmpZip = targetZip + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await Task.Run(() =>
                {
                    try
                    {
                        ZipFile.CreateFromDirectory(savesDir, tmpZip, CompressionLevel.Optimal, false);
                        LauncherConfig.AtomicMoveFile(tmpZip, targetZip);
                    }
                    finally
                    {
                        try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                    }
                });
                ShowToast("Бэкап миров сохранён!");
            }
            catch (Exception ex)
            {
                ShowToast("Ошибка бэкапа: " + ex.Message, isError: true);
            }
            finally
            {
                isBackingUpWorlds = false;
            }
        }
    }
}
