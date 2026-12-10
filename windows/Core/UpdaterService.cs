using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace MajorCraftLauncher.Core
{
    public sealed class UpdateCheckResult
    {
        public bool UpdateAvailable { get; set; }
        public bool IsMandatory { get; set; }
        public Version CurrentVersion { get; set; }
        public Version LatestVersion { get; set; }
        public WindowsLauncherManifest Manifest { get; set; }
        public string ResolvedExeUrl { get; set; }
        public string ErrorMessage { get; set; }
    }

    public sealed class AuthenticodeInfo
    {
        public bool IsValid { get; set; }
        public string SignerSubject { get; set; }
        public string SignerDisplayName { get; set; }
        public int TrustErrorCode { get; set; }
    }

    public sealed class UpdaterService
    {
        private static readonly HttpClient Http = CreateHttpClient();

        private const long MaxUpdateExeBytes = 100L * 1024 * 1024;

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MajorCraftLauncher/" + GetCurrentVersionString());
            return client;
        }

        private static async Task<HttpResponseMessage> SendTrustedGetAsync(string initialUrl, bool allowGitHub, HttpCompletionOption completionOption, CancellationToken ct)
        {
            string currentUrl = initialUrl;
            for (int hop = 0; hop <= 5; hop++)
            {
                if (!LauncherConfig.IsTrustedOriginUrl(currentUrl, allowGitHub))
                    throw new InvalidOperationException("Заблокирован переход на недоверенный адрес обновления.");

                var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                var resp = await Http.SendAsync(req, completionOption, ct).ConfigureAwait(false);
                req.Dispose();

                int code = (int)resp.StatusCode;
                if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                {
                    Uri loc = resp.Headers.Location;
                    resp.Dispose();
                    if (loc == null) throw new InvalidOperationException("Пустой редирект сервера обновлений.");
                    Uri nextUri = loc.IsAbsoluteUri ? loc : new Uri(new Uri(currentUrl), loc);
                    currentUrl = nextUri.AbsoluteUri;
                    continue;
                }
                return resp;
            }
            throw new InvalidOperationException("Слишком много перенаправлений при загрузке обновления.");
        }

        public static Version GetCurrentVersion()
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            if (ver == null) return new Version(2, 4, 0);
            return new Version(ver.Major, ver.Minor, Math.Max(0, ver.Build));
        }

        public static string GetCurrentVersionString()
        {
            var v = GetCurrentVersion();
            return string.Format("{0}.{1}.{2}", v.Major, v.Minor, Math.Max(0, v.Build));
        }

        public static string GetCurrentExecutablePath()
        {
            try
            {
                string path = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    return Path.GetFullPath(path);
            }
            catch { }
            return Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
        }

        public static bool TryParseSemVer(string raw, out Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string cleaned = raw.Trim();
            if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned.Substring(1);
            int dash = cleaned.IndexOfAny(new[] { '-', '+' });
            if (dash > 0) cleaned = cleaned.Substring(0, dash);

            string[] parts = cleaned.Split('.');
            if (parts.Length < 2 || parts.Length > 4) return false;
            if (!int.TryParse(parts[0], out int major) || major < 0) return false;
            if (!int.TryParse(parts[1], out int minor) || minor < 0) return false;
            int build = 0;
            if (parts.Length >= 3 && (!int.TryParse(parts[2], out build) || build < 0)) return false;
            version = new Version(major, minor, build);
            return true;
        }

        public async Task<UpdateCheckResult> CheckForUpdateAsync(LauncherConfig config, CancellationToken ct = default)
        {
            Version current = GetCurrentVersion();
            string manifestUrl = config?.Bootstrap?.ManifestUrl;
            if (!LauncherConfig.IsTrustedOriginUrl(manifestUrl, allowGitHub: false))
                manifestUrl = "https://world404.ru/api/launcher/windows-manifest.json";

            try
            {
                using (var resp = await SendTrustedGetAsync(manifestUrl, allowGitHub: false, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        return new UpdateCheckResult
                        {
                            CurrentVersion = current,
                            ErrorMessage = "HTTP " + (int)resp.StatusCode
                        };
                    }

                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    var manifest = LauncherConfig.ReadJsonBytes<WindowsLauncherManifest>(bytes);
                    if (manifest == null || !TryParseSemVer(manifest.Version, out Version latest))
                    {
                        return new UpdateCheckResult
                        {
                            CurrentVersion = current,
                            ErrorMessage = "Некорректный формат манифеста обновлений."
                        };
                    }

                    bool mandatory = TryParseSemVer(manifest.MinVersion, out Version minVer) && current < minVer;
                    bool hasNewer = latest > current;
                    string exeUrl = ResolveUrl(config?.Bootstrap?.SiteUrl ?? "https://world404.ru", manifest.ExeUrl);
                    bool canSelfUpdate = hasNewer
                        && !string.IsNullOrWhiteSpace(exeUrl)
                        && !string.IsNullOrWhiteSpace(manifest.ExeSha256);

                    return new UpdateCheckResult
                    {
                        UpdateAvailable = canSelfUpdate,
                        IsMandatory = mandatory && canSelfUpdate,
                        CurrentVersion = current,
                        LatestVersion = latest,
                        Manifest = manifest,
                        ResolvedExeUrl = exeUrl
                    };
                }
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult
                {
                    CurrentVersion = current,
                    ErrorMessage = ex.Message
                };
            }
        }

        public async Task<string> DownloadAndVerifyUpdateAsync(
            LauncherConfig config,
            UpdateCheckResult update,
            Action<string> log,
            IProgress<ProgressUpdate> progress,
            CancellationToken ct = default)
        {
            if (update == null || !update.UpdateAvailable || update.Manifest == null)
                throw new InvalidOperationException("Нет доступного обновления для установки.");
            if (string.IsNullOrWhiteSpace(update.ResolvedExeUrl))
                throw new InvalidOperationException("В манифесте не указан URL обновлённого файла.");
            if (string.IsNullOrWhiteSpace(update.Manifest.ExeSha256))
                throw new InvalidOperationException("В манифесте отсутствует контрольная сумма SHA-256.");

            string updatesDir = Path.Combine(config.DataDir, "updates");
            Directory.CreateDirectory(updatesDir);
            string verStr = update.LatestVersion != null ? update.LatestVersion.ToString(3) : "next";
            string tmpPath = Path.Combine(updatesDir, "MajorCraft-" + verStr + ".exe.tmp");
            string readyPath = Path.Combine(updatesDir, "MajorCraft-" + verStr + ".exe");

            log?.Invoke("[Updater] Скачиваем обновление v" + verStr + " с " + update.ResolvedExeUrl + "…");
            progress?.Report(new ProgressUpdate
            {
                StageTitle = "Обновление лаунчера v" + verStr,
                Detail = "Загрузка исполняемого файла…",
                Percent = 5
            });

            try
            {
                string computedSha;
                using (var resp = await SendTrustedGetAsync(update.ResolvedExeUrl, allowGitHub: true, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? update.Manifest.ExeSize ?? 0;
                    if (total > MaxUpdateExeBytes)
                        throw new InvalidOperationException("Размер файла обновления превышает допустимый лимит безопасности.");
                    var sw = Stopwatch.StartNew();
                    long lastMs = 0;
                    using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = File.Create(tmpPath))
                    {
                        byte[] buf = new byte[65536];
                        long received = 0;
                        while (true)
                        {
                            int n = await MinecraftInstaller.ReadWithTimeoutAsync(input, buf, 0, buf.Length, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
                            if (n == 0) break;
                            received += n;
                            if (received > MaxUpdateExeBytes)
                                throw new InvalidOperationException("Размер файла обновления превышает допустимый лимит безопасности.");
                            hasher.AppendData(buf, 0, n);
                            await output.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                            long ms = sw.ElapsedMilliseconds;
                            if (total > 0 && (ms - lastMs >= 120 || received >= total))
                            {
                                lastMs = ms;
                                double speed = ms > 100 ? (received * 1000.0 / ms) : 0;
                                double pct = Math.Min(88.0, 5.0 + (received * 83.0 / total));
                                progress?.Report(new ProgressUpdate
                                {
                                    StageTitle = "Обновление лаунчера v" + verStr,
                                    Detail = string.Format("{0:F0} / {1:F0} КБ", received / 1024.0, total / 1024.0),
                                    Percent = pct,
                                    SpeedBytesPerSec = speed
                                });
                            }
                        }
                        computedSha = BitConverter.ToString(hasher.GetHashAndReset()).Replace("-", "");
                    }
                }

                progress?.Report(new ProgressUpdate
                {
                    StageTitle = "Обновление лаунчера v" + verStr,
                    Detail = "Проверка SHA-256 и цифровой подписи…",
                    Percent = 92
                });

                var info = new FileInfo(tmpPath);
                if (info.Length < 4096 || (update.Manifest.ExeSize.HasValue && update.Manifest.ExeSize.Value > 0 && info.Length != update.Manifest.ExeSize.Value))
                    throw new InvalidDataException("Размер скачанного обновления не совпадает с манифестом.");

                byte[] header = new byte[2];
                using (var fs = File.OpenRead(tmpPath))
                {
                    if (fs.Read(header, 0, 2) != 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
                        throw new InvalidDataException("Скачанный файл не является исполняемым PE-файлом Windows.");
                }

                if (!string.Equals(computedSha, update.Manifest.ExeSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма SHA-256 обновления не совпала! Установка отменена.");

                // Authenticode continuity verification (supports seamless SignPath Foundation certificate renewal)
                string currentExe = GetCurrentExecutablePath();
                var currentSig = InspectAuthenticode(currentExe);
                var newSig = InspectAuthenticode(tmpPath);
                if (currentSig.IsValid)
                {
                    if (!newSig.IsValid)
                        throw new InvalidDataException("Безопасность: текущий лаунчер подписан (" + currentSig.SignerDisplayName + "), но скачанное обновление не имеет валидной цифровой подписи.");
                    if (!AreSignersCompatible(currentSig, newSig))
                        throw new InvalidDataException("Безопасность: издатель цифровой подписи обновления не совпадает с текущим лаунчером.");
                    log?.Invoke("[Updater] Цифровая подпись Authenticode подтверждена: " + newSig.SignerDisplayName);
                }
                else if (newSig.IsValid)
                {
                    log?.Invoke("[Updater] Новая версия подписана: " + newSig.SignerDisplayName);
                }

                LauncherConfig.AtomicMoveFile(tmpPath, readyPath);
                log?.Invoke("[Updater] Обновление проверено и готово к применению: " + readyPath);

                progress?.Report(new ProgressUpdate
                {
                    StageTitle = "Обновление лаунчера v" + verStr,
                    Detail = "Перезапуск с новой версией…",
                    Percent = 100
                });
                return readyPath;
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        public static bool AreSignersCompatible(AuthenticodeInfo currentSig, AuthenticodeInfo newSig)
        {
            if (currentSig == null || newSig == null || !currentSig.IsValid || !newSig.IsValid) return false;
            if (!string.IsNullOrWhiteSpace(currentSig.SignerSubject) &&
                string.Equals(currentSig.SignerSubject, newSig.SignerSubject, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrWhiteSpace(currentSig.SignerDisplayName) &&
                string.Equals(currentSig.SignerDisplayName, newSig.SignerDisplayName, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        public static void LaunchApplyUpdateHelper(string downloadedExePath, bool noRelaunch = false)
        {
            string currentExe = GetCurrentExecutablePath();
            int currentPid = Process.GetCurrentProcess().Id;
            string args = "--apply-update " + currentPid + " " + GameLauncher.QuoteArgument(currentExe)
                + (noRelaunch ? " --no-relaunch" : "");

            var psi = new ProcessStartInfo(downloadedExePath, args)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(currentExe) ?? Environment.CurrentDirectory
            };
            using (Process.Start(psi)) { }
        }

        public static string ExtractUpdateFailedMessage(string[] args)
        {
            if (args == null) return null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--update-failed", StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return null;
        }

        public static bool TryHandleUpdaterCliArgs(string[] args)
        {
            if (args == null || args.Length == 0) return false;

            if (string.Equals(args[0], "--apply-update", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length < 3 || !int.TryParse(args[1], out int oldPid))
                    return true;

                string targetPath;
                try { targetPath = Path.GetFullPath(args[2].Trim('"')); }
                catch { return true; }
                if (!IsSafeApplyTargetPath(targetPath))
                    return true;

                bool noRelaunch = false;
                for (int i = 3; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--no-relaunch", StringComparison.OrdinalIgnoreCase))
                        noRelaunch = true;
                }

                ApplyUpdateInPlace(oldPid, targetPath, noRelaunch);
                return true;
            }

            if (string.Equals(args[0], "--cleanup-update", StringComparison.OrdinalIgnoreCase))
            {
                string[] toDelete = new string[Math.Max(0, args.Length - 1)];
                Array.Copy(args, 1, toDelete, 0, toDelete.Length);
                Task.Run(() =>
                {
                    for (int attempt = 0; attempt < 12; attempt++)
                    {
                        bool anyLeft = false;
                        foreach (string raw in toDelete)
                        {
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            string path;
                            try { path = Path.GetFullPath(raw.Trim('"')); }
                            catch { continue; }
                            if (!IsSafeCleanupPath(path)) continue;
                            if (!File.Exists(path)) continue;
                            try { File.Delete(path); }
                            catch { anyLeft = true; }
                        }
                        if (!anyLeft) break;
                        Thread.Sleep(400);
                    }
                });
                return false;
            }

            return false;
        }

        internal static bool IsSafeCleanupPath(string fullPath, string customUpdatesDir = null)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return false;
            try
            {
                string canonical = Path.GetFullPath(fullPath);
                if (canonical.EndsWith(".exe.bak", StringComparison.OrdinalIgnoreCase))
                {
                    string fileName = Path.GetFileName(canonical);
                    if (fileName != null && fileName.IndexOf("MajorCraft", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
                string updatesDir = customUpdatesDir;
                if (!string.IsNullOrWhiteSpace(updatesDir))
                {
                    string customRoot = Path.GetFullPath(updatesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    return canonical.StartsWith(customRoot, StringComparison.OrdinalIgnoreCase);
                }
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localApp))
                {
                    string stdRoot = Path.GetFullPath(Path.Combine(localApp, "MajorCraft", "updates")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (canonical.StartsWith(stdRoot, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                string envDir = Environment.GetEnvironmentVariable("MAJORCRAFT_DATA_DIR")
                    ?? Environment.GetEnvironmentVariable("VOXELGATE_DATA_DIR");
                if (!string.IsNullOrWhiteSpace(envDir) && Path.IsPathRooted(envDir))
                {
                    string envRoot = Path.GetFullPath(Path.Combine(envDir, "updates")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (canonical.StartsWith(envRoot, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsSafeApplyTargetPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return false;
            try
            {
                string canonical = Path.GetFullPath(fullPath);
                if (!canonical.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrWhiteSpace(winDir))
                {
                    string winRoot = Path.GetFullPath(winDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (canonical.StartsWith(winRoot, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
                if (!string.IsNullOrWhiteSpace(sysDir))
                {
                    string sysRoot = Path.GetFullPath(sysDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (canonical.StartsWith(sysRoot, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                string name = Path.GetFileName(canonical);
                return name != null && name.IndexOf("MajorCraft", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch
            {
                return false;
            }
        }

        private static void ApplyUpdateInPlace(int oldPid, string targetPath, bool noRelaunch)
        {
            string selfPath = GetCurrentExecutablePath();
            if (string.Equals(selfPath, targetPath, StringComparison.OrdinalIgnoreCase))
                return;
            string backupPath = targetPath + ".bak";

            if (oldPid > 0 && oldPid != Process.GetCurrentProcess().Id)
            {
                try
                {
                    using (var oldProc = Process.GetProcessById(oldPid))
                        oldProc.WaitForExit(15000);
                }
                catch { }
            }

            string targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            bool movedOriginalToBackup = false;
            Exception lastError = null;

            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    if (File.Exists(backupPath))
                        File.Delete(backupPath);

                    if (File.Exists(targetPath))
                    {
                        File.Move(targetPath, backupPath);
                        movedOriginalToBackup = true;
                    }

                    File.Copy(selfPath, targetPath, true);
                    lastError = null;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (movedOriginalToBackup && !File.Exists(targetPath) && File.Exists(backupPath))
                    {
                        try
                        {
                            File.Move(backupPath, targetPath);
                            movedOriginalToBackup = false;
                        }
                        catch { }
                    }
                    Thread.Sleep(350);
                }
            }

            if (lastError != null)
            {
                if (movedOriginalToBackup && !File.Exists(targetPath) && File.Exists(backupPath))
                {
                    try { File.Move(backupPath, targetPath); } catch { }
                }
                // Never die silently: relaunch the original executable with visible error banner!
                if (!noRelaunch && File.Exists(targetPath))
                {
                    try
                    {
                        string failArgs = "--update-failed " + GameLauncher.QuoteArgument(lastError.Message);
                        using (Process.Start(new ProcessStartInfo(targetPath, failArgs)
                        {
                            UseShellExecute = false,
                            WorkingDirectory = targetDir ?? Environment.CurrentDirectory
                        })) { }
                    }
                    catch { }
                }
                return;
            }

            if (!noRelaunch)
            {
                try
                {
                    string relaunchArgs = "--cleanup-update " + GameLauncher.QuoteArgument(selfPath) + " " + GameLauncher.QuoteArgument(backupPath);
                    using (Process.Start(new ProcessStartInfo(targetPath, relaunchArgs)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = targetDir ?? Environment.CurrentDirectory
                    })) { }
                }
                catch { }
            }
            else
            {
                try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }
            }
        }

        public static AuthenticodeInfo InspectAuthenticode(string filePath)
        {
            var result = new AuthenticodeInfo { IsValid = false };
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return result;

            IntPtr fileInfoPtr = IntPtr.Zero;
            try
            {
                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)),
                    pcwszFilePath = filePath,
                    hFile = IntPtr.Zero,
                    pgKnownSubject = IntPtr.Zero
                };

                fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)));
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

                var data = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)),
                    dwUIChoice = 2, // WTD_UI_NONE
                    fdwRevocationChecks = 0, // WTD_REVOKE_NONE (fast & offline-safe)
                    dwUnionChoice = 1, // WTD_CHOICE_FILE
                    pFile = fileInfoPtr,
                    dwStateAction = 0,
                    dwProvFlags = 0x00000800 | 0x00001000 // WTD_LIFETIME_SIGNING_FLAG | WTD_CACHE_ONLY_URL_RETRIEVAL (offline-safe)
                };

                Guid action = new Guid("{00AAC56B-CD44-11d0-8CC2-00C04FC295EE}");
                int status = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                result.TrustErrorCode = status;

                if (status == 0)
                {
                    result.IsValid = true;
                    try
                    {
                        using (var baseCert = X509Certificate.CreateFromSignedFile(filePath))
                        using (var cert = new X509Certificate2(baseCert))
                        {
                            result.SignerSubject = cert.Subject;
                            result.SignerDisplayName = cert.GetNameInfo(X509NameType.SimpleName, false);
                            if (string.IsNullOrWhiteSpace(result.SignerDisplayName))
                                result.SignerDisplayName = cert.Subject;
                        }
                    }
                    catch { }
                }
            }
            catch
            {
                result.IsValid = false;
            }
            finally
            {
                if (fileInfoPtr != IntPtr.Zero)
                {
                    Marshal.DestroyStructure(fileInfoPtr, typeof(WINTRUST_FILE_INFO));
                    Marshal.FreeCoTaskMem(fileInfoPtr);
                }
            }

            return result;
        }

        internal static string ResolveUrl(string siteOrigin, string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return null;
            string trimmed = rawUrl.Trim();
            string resolved = null;
            if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                resolved = trimmed;
            }
            else if (trimmed.StartsWith("/") && !trimmed.StartsWith("//") && !trimmed.StartsWith("/\\"))
            {
                string origin = (siteOrigin ?? "https://world404.ru").Trim().TrimEnd('/');
                if (!LauncherConfig.IsTrustedOriginUrl(origin, allowGitHub: false))
                    return null;
                resolved = origin + trimmed;
            }
            if (string.IsNullOrWhiteSpace(resolved) || !LauncherConfig.IsTrustedOriginUrl(resolved, allowGitHub: true))
                return null;
            return resolved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, [In] ref Guid pgActionID, [In] ref WINTRUST_DATA pWVTData);
    }
}
