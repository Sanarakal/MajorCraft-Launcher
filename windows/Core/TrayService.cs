using System;
using System.Drawing;
using System.Windows.Forms;

namespace MajorCraftLauncher.Core
{
    /// <summary>
    /// Native Windows system tray integration using built-in .NET Framework NotifyIcon (zero external DLLs).
    /// </summary>
    public sealed class TrayService : IDisposable
    {
        private NotifyIcon notifyIcon;
        private ToolStripMenuItem openItem;
        private ToolStripMenuItem statusItem;
        private ToolStripMenuItem killGameItem;
        private ToolStripMenuItem exitItem;
        private Icon customIcon;
        private Font boldFont;
        private bool lastRunning;
        private string currentLang = "ru";
        private bool disposed;

        public void Initialize(Action onRestore, Action onKillGame, Action onExit)
        {
            try
            {
                try { customIcon = Icon.ExtractAssociatedIcon(UpdaterService.GetCurrentExecutablePath()); } catch { }

                var menu = new ContextMenuStrip();
                openItem = new ToolStripMenuItem(LocalizationService.T(currentLang, "TrayOpen"));
                boldFont = new Font(openItem.Font, FontStyle.Bold);
                openItem.Font = boldFont;
                openItem.Click += (s, e) => onRestore?.Invoke();

                statusItem = new ToolStripMenuItem(LocalizationService.T(currentLang, "TrayReady")) { Enabled = false };
                killGameItem = new ToolStripMenuItem(LocalizationService.T(currentLang, "TrayKill")) { Visible = false };
                killGameItem.Click += (s, e) => onKillGame?.Invoke();

                exitItem = new ToolStripMenuItem(LocalizationService.T(currentLang, "TrayExit"));
                exitItem.Click += (s, e) => onExit?.Invoke();

                menu.Items.Add(openItem);
                menu.Items.Add(statusItem);
                menu.Items.Add(killGameItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(exitItem);

                notifyIcon = new NotifyIcon
                {
                    Icon = customIcon ?? SystemIcons.Application,
                    Text = LocalizationService.T(currentLang, "WindowTitle"),
                    ContextMenuStrip = menu,
                    Visible = false
                };
                notifyIcon.DoubleClick += (s, e) => onRestore?.Invoke();
            }
            catch { }
        }

        public void ApplyLanguage(string lang)
        {
            currentLang = LocalizationService.NormalizeLang(lang);
            if (disposed) return;
            try
            {
                if (openItem != null) openItem.Text = LocalizationService.T(currentLang, "TrayOpen");
                if (statusItem != null) statusItem.Text = LocalizationService.T(currentLang, lastRunning ? "TrayRunning" : "TrayReady");
                if (killGameItem != null) killGameItem.Text = LocalizationService.T(currentLang, "TrayKill");
                if (exitItem != null) exitItem.Text = LocalizationService.T(currentLang, "TrayExit");
                if (notifyIcon != null && !lastRunning)
                    notifyIcon.Text = LocalizationService.T(currentLang, "WindowTitle");
            }
            catch { }
        }

        public void SetVisible(bool visible, string balloonText = null)
        {
            if (notifyIcon == null || disposed) return;
            try
            {
                notifyIcon.Visible = visible;
                if (visible && !string.IsNullOrWhiteSpace(balloonText))
                {
                    notifyIcon.ShowBalloonTip(2500, LocalizationService.T(currentLang, "BrandTitle"), balloonText, ToolTipIcon.Info);
                }
            }
            catch { }
        }

        public void UpdateGameState(bool isRunning, string label)
        {
            lastRunning = isRunning;
            if (notifyIcon == null || disposed) return;
            try
            {
                string safe = string.IsNullOrWhiteSpace(label) ? LocalizationService.T(currentLang, "WindowTitle") : label;
                if (safe.Length > 63) safe = safe.Substring(0, 63);
                notifyIcon.Text = safe;
                if (statusItem != null) statusItem.Text = LocalizationService.T(currentLang, isRunning ? "TrayRunning" : "TrayReady");
                if (killGameItem != null) killGameItem.Visible = isRunning;
            }
            catch { }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                if (notifyIcon != null)
                {
                    notifyIcon.Visible = false;
                    notifyIcon.ContextMenuStrip?.Dispose();
                    notifyIcon.Dispose();
                    notifyIcon = null;
                }
                customIcon?.Dispose();
                customIcon = null;
                boldFont?.Dispose();
                boldFont = null;
            }
            catch { }
        }
    }
}
