using System;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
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
        public const int IpcReadTimeoutMs = 2000;

        private static readonly Regex ProfileIdRegex = new Regex("^[a-zA-Z0-9_-]{1,32}$", RegexOptions.Compiled);
        private static readonly string[] AllowedActions = new[] { "play", "open", "mods", "settings" };

        private static string GetUserScopedPipeName()
        {
            string sid = "local";
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                    sid = identity?.User?.Value ?? "local";
            }
            catch { }
            return "MajorCraftLauncher_IPC_v2_" + sid;
        }

        /// <summary>
        /// Registers majorcraft:// URI handler under HKCU. Never overwrites an already-installed
        /// %LOCALAPPDATA%\MajorCraft\MajorCraft.exe binding with a temporary Downloads/Temp copy!
        /// </summary>
        public static void RegisterProtocolHandler(LauncherConfig config, string exePath, bool forceOverwrite = false)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            try
            {
                string fullPath = Path.GetFullPath(exePath);
                if (!forceOverwrite && config != null)
                {
                    string installedPath = Path.GetFullPath(GetInstalledExePath(config));
                    if (!string.Equals(fullPath, installedPath, StringComparison.OrdinalIgnoreCase) && File.Exists(installedPath))
                    {
                        // Installed profile binary exists: keep protocol pointed to installed copy
                        fullPath = installedPath;
                    }
                }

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
            catch { }
        }

        public static ProtocolLaunchRequest ParseProtocolArgs(string[] args)
        {
            if (args == null) return null;
            foreach (string raw in args)
            {
                var parsed = ParseProtocolUri(raw);
                if (parsed != null) return parsed;
            }
            return null;
        }

        public static ProtocolLaunchRequest ParseProtocolUri(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string cleaned = raw.Trim().Trim('"');
            if (!cleaned.StartsWith(ProtocolScheme + "://", StringComparison.OrdinalIgnoreCase))
                return null;
            if (cleaned.Length > 256) return null;

            try
            {
                var uri = new Uri(cleaned);
                string action = (uri.Host ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(action)) action = "open";

                bool validAction = false;
                foreach (string allowed in AllowedActions)
                {
                    if (string.Equals(action, allowed, StringComparison.Ordinal))
                    {
                        validAction = true;
                        break;
                    }
                }
                if (!validAction) action = "open";

                string profileId = null;
                string query = (uri.Query ?? "").TrimStart('?');
                if (!string.IsNullOrEmpty(query))
                {
                    foreach (string pair in query.Split('&'))
                    {
                        int eq = pair.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = Uri.UnescapeDataString(pair.Substring(0, eq)).Trim();
                        string v = Uri.UnescapeDataString(pair.Substring(eq + 1)).Trim().TrimEnd('/');
                        if (string.Equals(k, "profile", StringComparison.OrdinalIgnoreCase) && ProfileIdRegex.IsMatch(v))
                            profileId = v;
                    }
                }

                return new ProtocolLaunchRequest
                {
                    Action = action,
                    ProfileId = profileId
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Forwards a majorcraft:// deep-link from a secondary launch instance into the already running window via user-scoped Named Pipe.
        /// </summary>
        public static bool TrySendToRunningInstance(ProtocolLaunchRequest req)
        {
            try
            {
                string payload = req == null
                    ? "majorcraft://open"
                    : "majorcraft://" + req.Action + (string.IsNullOrWhiteSpace(req.ProfileId) ? "" : ("?profile=" + req.ProfileId));
                using (var client = new NamedPipeClientStream(".", GetUserScopedPipeName(), PipeDirection.Out))
                {
                    client.Connect(1500);
                    byte[] bytes = LauncherConfig.Utf8NoBom.GetBytes(payload);
                    client.Write(bytes, 0, bytes.Length);
                    client.Flush();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Starts a background user-SID-secured Named Pipe listener so majorcraft:// links from world404.ru
        /// trigger actions even when MajorCraft Launcher is already open or minimized to tray.
        /// </summary>
        public static CancellationTokenSource StartSingleInstanceIpcServer(Action<ProtocolLaunchRequest> onRequest)
        {
            var cts = new CancellationTokenSource();
            string pipeName = GetUserScopedPipeName();

            Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    NamedPipeServerStream server = null;
                    try
                    {
                        var security = new PipeSecurity();
                        SecurityIdentifier currentUser = null;
                        using (var identity = WindowsIdentity.GetCurrent())
                            currentUser = identity?.User;
                        if (currentUser != null)
                        {
                            security.AddAccessRule(new PipeAccessRule(
                                currentUser,
                                PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
                                AccessControlType.Allow));
                        }

                        server = new NamedPipeServerStream(
                            pipeName,
                            PipeDirection.In,
                            1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous,
                            1024,
                            1024,
                            security);

                        var waitTask = Task.Factory.FromAsync(server.BeginWaitForConnection, server.EndWaitForConnection, null);
                        var cancelTcs = new TaskCompletionSource<bool>();
                        using (cts.Token.Register(() => cancelTcs.TrySetResult(true)))
                        {
                            var completed = await Task.WhenAny(waitTask, cancelTcs.Task).ConfigureAwait(false);
                            if (completed == cancelTcs.Task || cts.IsCancellationRequested)
                            {
                                _ = waitTask.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                                break;
                            }
                            await waitTask.ConfigureAwait(false);
                        }

                        byte[] buf = new byte[512];
                        int read = 0;
                        using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                        {
                            readCts.CancelAfter(IpcReadTimeoutMs);
                            var readTask = server.ReadAsync(buf, 0, buf.Length, readCts.Token);
                            var timeoutTask = Task.Delay(IpcReadTimeoutMs, cts.Token);
                            var done = await Task.WhenAny(readTask, timeoutTask).ConfigureAwait(false);
                            if (done == readTask)
                            {
                                read = await readTask.ConfigureAwait(false);
                            }
                            else
                            {
                                _ = readTask.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                            }
                        }
                        if (read > 0)
                        {
                            string raw = Encoding.UTF8.GetString(buf, 0, read);
                            var parsed = ParseProtocolUri(raw) ?? new ProtocolLaunchRequest { Action = "open" };
                            onRequest?.Invoke(parsed);
                        }
                    }
                    catch
                    {
                        if (!cts.IsCancellationRequested)
                            await Task.Delay(400).ConfigureAwait(false);
                    }
                    finally
                    {
                        try { server?.Dispose(); } catch { }
                    }
                }
            });

            return cts;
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
                string tmpCopy = targetExe + ".inst.tmp";
                File.Copy(currentExe, tmpCopy, true);
                LauncherConfig.AtomicMoveFile(tmpCopy, targetExe);
                // Security: never side-load/copy launcher.json or catalog.json from arbitrary launch dirs (e.g. Downloads).
            }

            RegisterProtocolHandler(config, targetExe, forceOverwrite: true);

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
