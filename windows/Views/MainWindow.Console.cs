using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using MajorCraftLauncher.Core;

namespace MajorCraftLauncher
{
    public partial class MainWindow
    {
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
                || line.StartsWith("[Setup]", StringComparison.Ordinal)
                || line.StartsWith("[Runtime]", StringComparison.Ordinal))
                return "launcher";
            return "info";
        }

        private bool consoleDirty = true;

        private void DrainPendingLogsToHistory()
        {
            bool changed = false;
            while (pendingLogs.TryDequeue(out var entry))
            {
                logHistory.Add(entry);
                changed = true;
            }
            if (logHistory.Count > 1400)
                logHistory.RemoveRange(0, logHistory.Count - 1100);
            if (changed)
                consoleDirty = true;
        }

        private void EnsureConsoleRendered()
        {
            DrainPendingLogsToHistory();
            if (consoleDirty)
            {
                RebuildConsoleDocument();
                consoleDirty = false;
            }
        }

        private void FlushPendingLogs()
        {
            if (pendingLogs.IsEmpty) return;
            bool isConsoleVisible = ViewConsole != null && ViewConsole.Visibility == Visibility.Visible;
            if (!isConsoleVisible)
            {
                DrainPendingLogsToHistory();
                return;
            }
            if (consoleDirty)
            {
                EnsureConsoleRendered();
                return;
            }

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
                    consoleDirty = false;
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
                DrainPendingLogsToHistory();
                string all = string.Join(Environment.NewLine, logHistory.Select(x => x.Text));
                Clipboard.SetText(CrashAnalyzer.SanitizeText(all));
                ShowToast("Лог скопирован (токены и имя пользователя скрыты)");
            }
            catch { }
        }

        private void ClearConsole_Click(object sender, RoutedEventArgs e)
        {
            while (pendingLogs.TryDequeue(out _)) { }
            logHistory.Clear();
            consoleParagraph.Inlines.Clear();
            consoleDirty = false;
        }

        private string BuildDiagnosticsReport()
        {
            DrainPendingLogsToHistory();
            var sig = cachedAuthenticodeInfo ?? UpdaterService.InspectAuthenticode(UpdaterService.GetCurrentExecutablePath());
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

        public static string BuildBugReportUrl(string version, string gpuName, ulong totalRamMb, string diagnosisSummary)
        {
            string cleanVer = CrashAnalyzer.SanitizeText(version ?? "2.3.0");
            string cleanGpu = CrashAnalyzer.SanitizeText(string.Format("{0} / {1:F0} GB RAM", gpuName ?? "Unknown GPU", totalRamMb / 1024.0));
            string cleanDiag = CrashAnalyzer.SanitizeText(diagnosisSummary ?? "");
            if (cleanDiag.Length > 300) cleanDiag = cleanDiag.Substring(0, 300);
            return "https://github.com/Sanarakal/MajorCraft-Launcher/issues/new?template=bug_report.yml"
                + "&version=" + Uri.EscapeDataString(cleanVer)
                + "&gpu=" + Uri.EscapeDataString(cleanGpu)
                + "&description=" + Uri.EscapeDataString(cleanDiag);
        }

        private void ReportBug_Click(object sender, RoutedEventArgs e)
        {
            string diag = lastCrashDiagnosis != null
                ? (lastCrashDiagnosis.Title + ": " + lastCrashDiagnosis.Advice)
                : "Describe the issue here...";
            string url = BuildBugReportUrl(
                UpdaterService.GetCurrentVersionString(),
                primaryGpu?.Name,
                LauncherConfig.GetTotalPhysicalMemoryMb(),
                diag);
            OpenUrl(url);
        }

        private void ReportBugOnForum_Click(object sender, RoutedEventArgs e)
        {
            string lang = LocalizationService.NormalizeLang(config?.Preferences?.Language);
            try
            {
                Clipboard.SetText(BuildDiagnosticsReport());
                ShowToast(LocalizationService.T(lang, "ForumDiagCopiedToast"));
            }
            catch { }
            OpenUrl(LauncherConfig.BuildPortalUrl(config?.Bootstrap?.SiteUrl, "/forum/new?cat=ideas"));
        }
    }
}
