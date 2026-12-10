using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MajorCraftLauncher.Core;

namespace MajorCraftLauncher
{
    public partial class MainWindow
    {
        private static Brush FrozenSolid(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }

        private static Brush FrozenGradient(Color c1, Color c2, double angle)
        {
            var br = new LinearGradientBrush(c1, c2, angle);
            br.Freeze();
            return br;
        }

        private static readonly Brush ModBadgeBorderBrush = FrozenSolid(0x55, 0xFF, 0x6B, 0x2B);
        private static readonly Brush ModBadgeBgBrush = FrozenGradient(Color.FromArgb(0x38, 0xFF, 0x6B, 0x2B), Color.FromArgb(0x38, 0x8B, 0x5C, 0xF6), 45);
        private static readonly Brush ModBadgeTextBrush = FrozenSolid(0xFF, 0xFE, 0xD7, 0xAA);
        private static readonly Brush ModCatBgBrush = FrozenSolid(0x28, 0x8B, 0x5C, 0xF6);
        private static readonly Brush ModCatTextBrush = FrozenSolid(0xFF, 0xDD, 0xD6, 0xFE);
        private static readonly Brush ModVerTextBrush = FrozenSolid(0xFF, 0x7D, 0xD3, 0xFC);

        private readonly List<Tuple<Border, ModInfo, string>> modCardEntries = new List<Tuple<Border, ModInfo, string>>();

        private void RebuildModsCards()
        {
            ModsCardsPanel.Children.Clear();
            modCardEntries.Clear();
            if (currentProfile?.Mods == null) return;

            foreach (var mod in currentProfile.Mods)
            {
                string cat = string.IsNullOrWhiteSpace(mod.Category) ? "Утилиты" : mod.Category;
                var card = BuildModCard(mod, cat);
                modCardEntries.Add(Tuple.Create(card, mod, cat));
                ModsCardsPanel.Children.Add(card);
            }
            FilterModsCards();
        }

        private void FilterModsCards()
        {
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            int total = modCardEntries.Count;
            if (total == 0)
            {
                if (ModsFilterCountText != null) ModsFilterCountText.Text = LocalizationService.F(lang, "ModsShowingFmt", 0, 0);
                if (ModsEmptyPanel != null) ModsEmptyPanel.Visibility = Visibility.Collapsed;
                return;
            }
            string query = (ModSearchBox?.Text ?? "").Trim();
            string selectedCat = GetSelectedModCategory();
            int shown = 0;

            foreach (var entry in modCardEntries)
            {
                var card = entry.Item1;
                var mod = entry.Item2;
                string cat = entry.Item3;
                bool visible = true;
                if (selectedCat != null && !string.Equals(cat, selectedCat, StringComparison.OrdinalIgnoreCase))
                    visible = false;
                if (visible && !string.IsNullOrEmpty(query))
                {
                    visible = (mod.Name ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                        || (mod.Summary ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                        || cat.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                }
                card.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (visible) shown++;
            }

            if (ModsFilterCountText != null)
                ModsFilterCountText.Text = LocalizationService.F(lang, "ModsShowingFmt", shown, total);
            if (ModsEmptyPanel != null)
                ModsEmptyPanel.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ResetModsFilter_Click(object sender, RoutedEventArgs e)
        {
            if (ModCatAll != null) ModCatAll.IsChecked = true;
            if (ModSearchBox != null) ModSearchBox.Clear();
            FilterModsCards();
        }

        private string GetSelectedModCategory()
        {
            if (ModCatContent?.IsChecked == true) return "Контент";
            if (ModCatUi?.IsChecked == true) return "Интерфейс";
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

        private void RecalculateModCardWidths()
        {
            if (ModsCardsPanel == null || ModsCardsPanel.Children.Count == 0) return;
            double w = ComputeModCardWidth();
            foreach (UIElement child in ModsCardsPanel.Children)
            {
                if (child is Border b) b.Width = w;
            }
        }

        private void ModsScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            RecalculateModCardWidths();
        }

        private static string TranslateModCategory(string canonicalCat, string lang)
        {
            if (!string.Equals(LocalizationService.NormalizeLang(lang), "en", StringComparison.Ordinal))
                return canonicalCat;
            switch ((canonicalCat ?? "").Trim())
            {
                case "Контент": return LocalizationService.T("en", "ModCatContent");
                case "Интерфейс": return LocalizationService.T("en", "ModCatUi");
                case "FPS и графика": return LocalizationService.T("en", "ModCatFps");
                case "Шейдеры": return LocalizationService.T("en", "ModCatShaders");
                case "Карта и чат": return LocalizationService.T("en", "ModCatSocial");
                default: return LocalizationService.T("en", "ModCatUtils");
            }
        }

        private Border BuildModCard(ModInfo mod, string category)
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
                BorderBrush = ModBadgeBorderBrush,
                Background = ModBadgeBgBrush,
                Child = new TextBlock
                {
                    Text = initials,
                    FontWeight = FontWeights.ExtraBold,
                    FontSize = 12.5,
                    Foreground = ModBadgeTextBrush,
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
            string displayCategory = TranslateModCategory(category, config?.Preferences?.Language);
            var catPill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Background = ModCatBgBrush,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                Child = new TextBlock { Text = displayCategory, FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = ModCatTextBrush }
            };
            Grid.SetColumn(catPill, 1);
            topRow.Children.Add(catPill);
            stack.Children.Add(topRow);
            stack.Children.Add(new TextBlock
            {
                Text = "v" + mod.Version,
                FontSize = 11,
                Foreground = ModVerTextBrush,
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
    }
}
