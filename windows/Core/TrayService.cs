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
        private ToolStripMenuItem statusItem;
        private ToolStripMenuItem killGameItem;
        private bool disposed;

        public void Initialize(Action onRestore, Action onKillGame, Action onExit)
        {
            try
            {
                Icon icon = null;
                try { icon = Icon.ExtractAssociatedIcon(UpdaterService.GetCurrentExecutablePath()); } catch { }

                var menu = new ContextMenuStrip();
                var openItem = new ToolStripMenuItem("Открыть МайорКрафт");
                openItem.Font = new Font(openItem.Font, FontStyle.Bold);
                openItem.Click += (s, e) => onRestore?.Invoke();

                statusItem = new ToolStripMenuItem("Готов к запуску") { Enabled = false };
                killGameItem = new ToolStripMenuItem("Завершить Minecraft") { Visible = false };
                killGameItem.Click += (s, e) => onKillGame?.Invoke();

                var exitItem = new ToolStripMenuItem("Выход");
                exitItem.Click += (s, e) => onExit?.Invoke();

                menu.Items.Add(openItem);
                menu.Items.Add(statusItem);
                menu.Items.Add(killGameItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(exitItem);

                notifyIcon = new NotifyIcon
                {
                    Icon = icon ?? SystemIcons.Application,
                    Text = "МайорКрафт — Лаунчер",
                    ContextMenuStrip = menu,
                    Visible = false
                };
                notifyIcon.DoubleClick += (s, e) => onRestore?.Invoke();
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
                    notifyIcon.ShowBalloonTip(2500, "МайорКрафт", balloonText, ToolTipIcon.Info);
                }
            }
            catch { }
        }

        public void UpdateGameState(bool isRunning, string label)
        {
            if (notifyIcon == null || disposed) return;
            try
            {
                string safe = string.IsNullOrWhiteSpace(label) ? "МайорКрафт — Лаунчер" : label;
                if (safe.Length > 63) safe = safe.Substring(0, 63);
                notifyIcon.Text = safe;
                if (statusItem != null) statusItem.Text = isRunning ? "Minecraft запущен" : "Готов к запуску";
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
            }
            catch { }
        }
    }
}
