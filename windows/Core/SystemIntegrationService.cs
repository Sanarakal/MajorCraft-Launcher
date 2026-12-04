using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MajorCraftLauncher.Core
{
    public sealed class ProtocolLaunchRequest
    {
        public string Action { get; set; } // "play" | "open" | "settings" | "mods"
        public string ProfileId { get; set; }
    }

    public static class SystemIntegrationService
    {
        public const string ProtocolScheme = "majorcraft";

        public static void RegisterProtocolHandler(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            try
            {
                string fullPath = Path.GetFullPath(exePath);
                string baseKey = @"Software\Classes\" + ProtocolScheme;
                using (var root = Registry.CurrentUser.CreateSubKey(baseKey))
                {
                    if (root == null) return;
                    root.SetValue("", "URL:MajorCraft Launcher Protocol");
                    root.SetValue("URL Protocol", "");
                }
                using (var iconKey = Registry.CurrentUser.CreateSubKey(baseKey + @"\DefaultIcon"))
                {
                    iconKey?.SetValue("", "\"" + fullPath + "\",0");
                }
                using (var cmdKey = Registry.CurrentUser.CreateSubKey(baseKey + @"\shell\open\command"))
                {
                    cmdKey?.SetValue("", "\"" + fullPath + "\" \"%1\"");
                }
            }
            catch
            {
                // Best-effort HKCU registration; never crash launcher startup
            }
        }

        public static ProtocolLaunchRequest ParseProtocolArgs(string[] args)
        {
            if (args == null) return null;
            foreach (string raw in args)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string cleaned = raw.Trim().Trim('"');
                if (!cleaned.StartsWith(ProtocolScheme + "://", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    var uri = new Uri(cleaned);
                    string action = (uri.Host ?? "").Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(action)) action = "open";

                    string profileId = null;
                    string query = (uri.Query ?? "").TrimStart('?');
                    if (!string.IsNullOrEmpty(query))
                    {
                        foreach (string pair in query.Split('&'))
                        {
                            int eq = pair.IndexOf('=');
                            if (eq <= 0) continue;
                            string k = Uri.UnescapeDataString(pair.Substring(0, eq)).Trim();
                            string v = Uri.UnescapeDataString(pair.Substring(eq + 1)).Trim();
                            if (string.Equals(k, "profile", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v))
                                profileId = v;
                        }
                    }

                    return new ProtocolLaunchRequest
                    {
                        Action = action,
                        ProfileId = profileId
                    };
                }
                catch { }
            }
            return null;
        }

        public static string GetInstalledExePath(LauncherConfig config)
        {
            return Path.Combine(config.DataDir, "MajorCraft.exe");
        }

        public static bool IsRunningFromProfileDir(LauncherConfig config)
        {
            try
            {
                string current = Path.GetFullPath(UpdaterService.GetCurrentExecutablePath());
                string installed = Path.GetFullPath(GetInstalledExePath(config));
                return string.Equals(current, installed, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static bool ShouldSuggestProfileInstall(LauncherConfig config)
        {
            if (config == null || config.Preferences.DismissInstallPrompt) return false;
            if (IsRunningFromProfileDir(config)) return false;

            try
            {
                string currentDir = Path.GetDirectoryName(Path.GetFullPath(UpdaterService.GetCurrentExecutablePath())) ?? "";
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string downloads = Path.Combine(userProfile, "Downloads");
                string temp = Path.GetTempPath().TrimEnd('\\', '/');

                if (currentDir.StartsWith(downloads, StringComparison.OrdinalIgnoreCase) ||
                    currentDir.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
                    currentDir.IndexOf("Temp", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            catch { }

            return !File.Exists(GetInstalledExePath(config));
        }

        public static string InstallToProfileAndCreateShortcuts(
            LauncherConfig config,
            bool createDesktopShortcut = true,
            bool createStartMenuShortcut = true)
        {
            string currentExe = Path.GetFullPath(UpdaterService.GetCurrentExecutablePath());
            string targetExe = Path.GetFullPath(GetInstalledExePath(config));
            Directory.CreateDirectory(config.DataDir);

            if (!string.Equals(currentExe, targetExe, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(currentExe, targetExe, true);

                // Also copy companion launcher.json / catalog.json if present alongside portable exe
                string srcDir = Path.GetDirectoryName(currentExe) ?? "";
                foreach (string extra in new[] { "launcher.json", "catalog.json" })
                {
                    string srcFile = Path.Combine(srcDir, extra);
                    string dstFile = Path.Combine(config.DataDir, extra);
                    if (File.Exists(srcFile) && !File.Exists(dstFile))
                    {
                        try { File.Copy(srcFile, dstFile, false); } catch { }
                    }
                }
            }

            RegisterProtocolHandler(targetExe);

            if (createDesktopShortcut)
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
                {
                    CreateShortcut(
                        Path.Combine(desktop, "МайорКрафт.lnk"),
                        targetExe,
                        config.DataDir,
                        "Лаунчер МайорКрафт — Minecraft 1.21.1 Fabric");
                }
            }

            if (createStartMenuShortcut)
            {
                string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                if (!string.IsNullOrWhiteSpace(programs))
                {
                    string folder = Path.Combine(programs, "МайорКрафт");
                    Directory.CreateDirectory(folder);
                    CreateShortcut(
                        Path.Combine(folder, "МайорКрафт.lnk"),
                        targetExe,
                        config.DataDir,
                        "Лаунчер МайорКрафт — Minecraft 1.21.1 Fabric");
                }
            }

            return targetExe;
        }

        public static void CreateShortcut(string shortcutPath, string targetExePath, string workingDir, string description)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            object shell = null;
            object shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExePath });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description ?? "" });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { targetExePath + ",0" });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        }

        public static bool TryBringExistingWindowToFront(string windowTitle)
        {
            try
            {
                IntPtr hwnd = FindWindow(null, windowTitle);
                if (hwnd == IntPtr.Zero) return false;
                ShowWindow(hwnd, 9); // SW_RESTORE
                SetForegroundWindow(hwnd);
                return true;
            }
            catch
            {
                return false;
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}
