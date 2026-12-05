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
        private void RefreshMediaTab()
        {
            if (MediaScreenshotsPanel == null || currentProfile == null) return;
            string instanceDir = config.GetInstanceDir(currentProfile);
            string screenshotsDir = Path.Combine(instanceDir, "screenshots");
            string shadersDir = Path.Combine(instanceDir, "shaderpacks");
            string packsDir = Path.Combine(instanceDir, "resourcepacks");
            string savesDir = Path.Combine(instanceDir, "saves");

            // 1. Screenshots gallery (latest 24 PNGs)
            MediaScreenshotsPanel.Children.Clear();
            var shots = Directory.Exists(screenshotsDir)
                ? Directory.GetFiles(screenshotsDir, "*.png")
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(24)
                    .ToList()
                : new List<FileInfo>();

            MediaEmptyText.Visibility = shots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var fi in shots)
            {
                MediaScreenshotsPanel.Children.Add(BuildScreenshotCard(fi));
            }

            // 2. Shaderpacks, Resourcepacks, Saves summaries
            var shaders = Directory.Exists(shadersDir)
                ? Directory.GetFiles(shadersDir, "*.zip").Select(Path.GetFileName).OrderBy(x => x).ToList()
                : new List<string>();
            var packs = Directory.Exists(packsDir)
                ? Directory.GetFiles(packsDir, "*.zip").Select(Path.GetFileName).OrderBy(x => x).ToList()
                : new List<string>();
            var worlds = Directory.Exists(savesDir)
                ? Directory.GetDirectories(savesDir).Select(Path.GetFileName).OrderBy(x => x).ToList()
                : new List<string>();

            MediaShadersSummary.Text = shaders.Count > 0 ? string.Join("\n", shaders) : "Нет установленных шейдеров";
            MediaResourcePacksSummary.Text = packs.Count > 0 ? string.Join("\n", packs) : "Нет ресурспаков";
            MediaWorldsSummary.Text = worlds.Count > 0 ? string.Join("\n", worlds) : "Нет одиночных миров";
            MediaStatsPill.Text = string.Format("{0} скрин. · {1} шейд. · {2} мир.", shots.Count, shaders.Count, worlds.Count);
        }

        private UIElement BuildScreenshotCard(FileInfo fi)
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
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(fi.FullName);
                bi.DecodePixelWidth = 320;
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                imgHost.Child = new Image { Source = bi, Stretch = Stretch.UniformToFill };
            }
            catch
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

            var copyBtn = new Button
            {
                Content = "Коп.",
                Style = (Style)FindResource("BtnGlass"),
                Padding = new Thickness(7, 2, 7, 2),
                FontSize = 10,
                Margin = new Thickness(6, 0, 0, 0),
                ToolTip = "Скопировать скриншот в буфер обмена"
            };
            copyBtn.Click += (s, e) =>
            {
                e.Handled = true;
                try
                {
                    var fullImg = new BitmapImage();
                    fullImg.BeginInit();
                    fullImg.UriSource = new Uri(fi.FullName);
                    fullImg.CacheOption = BitmapCacheOption.OnLoad;
                    fullImg.EndInit();
                    fullImg.Freeze();
                    Clipboard.SetImage(fullImg);
                    ShowToast("Скриншот скопирован в буфер обмена!");
                }
                catch (Exception ex) { ShowToast("Ошибка: " + ex.Message, isError: true); }
            };
            Grid.SetColumn(copyBtn, 1);
            footer.Children.Add(copyBtn);
            stack.Children.Add(footer);

            card.Child = stack;
            card.MouseLeftButtonUp += (s, e) => OpenUrl(fi.FullName);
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
            try
            {
                ShowToast("Создаём резервную копию миров…");
                await Task.Run(() =>
                {
                    if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
                    ZipFile.CreateFromDirectory(savesDir, dlg.FileName, CompressionLevel.Optimal, false);
                });
                ShowToast("Бэкап миров сохранён!");
            }
            catch (Exception ex)
            {
                ShowToast("Ошибка бэкапа: " + ex.Message, isError: true);
            }
        }
    }
}
