using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MajorCraftLauncher.Core
{
    public sealed class RuntimeManager
    {
        public const string AuthlibInjectorSha256 = "9c7f4343e6c82034958ffb48c14a2cb0c85928be7283103ce17da00c6d5a7b10";
        private const string AuthlibInjectorOfficialUrl =
            "https://authlib-injector.yushi.moe/artifact/56/authlib-injector-1.2.8.jar";
        private const string AuthlibInjectorGitHubUrl =
            "https://github.com/yushijinhun/authlib-injector/releases/download/v1.2.8/authlib-injector-1.2.8.jar";
        private const string Temurin21DownloadUrl =
            "https://api.adoptium.net/v3/binary/latest/21/ga/windows/x64/jre/hotspot/normal/eclipse?project=jdk";

        private readonly LauncherConfig config;
        private readonly Action<string> log;

        public RuntimeManager(LauncherConfig config, Action<string> log)
        {
            this.config = config;
            this.log = log ?? (_ => { });
        }

        public async Task<string> EnsureAuthlibInjectorAsync(IProgress<ProgressUpdate> progress, CancellationToken ct)
        {
            string target = Path.Combine(config.RuntimeDir, "authlib-injector.jar");
            if (File.Exists(target) && MatchesSha256(target, AuthlibInjectorSha256))
                return target;

            string siteOrigin = (config.Bootstrap?.SiteUrl ?? "https://world404.ru").TrimEnd('/');
            string[] mirrors = new[]
            {
                siteOrigin + "/downloads/authlib-injector.jar",
                AuthlibInjectorOfficialUrl,
                AuthlibInjectorGitHubUrl
            };

            progress?.Report(new ProgressUpdate
            {
                StageTitle = "Шаг 1/5 · Проверка модуля авторизации",
                Detail = "Загружаем authlib-injector 1.2.8…",
                Percent = 3
            });

            string tmpPath = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Exception lastError = null;

            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("MajorCraftLauncher/" + UpdaterService.GetCurrentVersionString());
                foreach (string url in mirrors)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        log("[Runtime] Загружаем authlib-injector.jar с " + url + "…");
                        using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                        {
                            if (!resp.IsSuccessStatusCode)
                                throw new HttpRequestException("HTTP " + (int)resp.StatusCode);

                            byte[] bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                            File.WriteAllBytes(tmpPath, bytes);
                        }

                        if (!MatchesSha256(tmpPath, AuthlibInjectorSha256))
                            throw new InvalidDataException("Контрольная сумма SHA-256 authlib-injector.jar не совпала.");

                        LauncherConfig.AtomicWriteBytes(target, File.ReadAllBytes(tmpPath));
                        log("[Runtime] authlib-injector 1.2.8 проверен по SHA-256.");
                        return target;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        log("[Runtime] Источник недоступен (" + url + "): " + ex.Message);
                    }
                    finally
                    {
                        try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    }
                }
            }

            throw new InvalidOperationException("Не удалось скачать проверенный authlib-injector.jar: " + (lastError?.Message ?? "все источники недоступны"));
        }

        public async Task<string> EnsureJava21Async(IProgress<ProgressUpdate> progress, CancellationToken ct)
        {
            // 1. User custom Java override
            if (!string.IsNullOrWhiteSpace(config.Preferences.CustomJavaPath) && File.Exists(config.Preferences.CustomJavaPath))
            {
                if (IsJava21OrNewer(config.Preferences.CustomJavaPath))
                {
                    log("[Java] Используется пользовательская Java: " + config.Preferences.CustomJavaPath);
                    return config.Preferences.CustomJavaPath;
                }
                log("[Java] Указанная вручную Java не является Java 21+, ищем подходящую…");
            }

            // 2. Managed portable Temurin JRE 21 inside %LOCALAPPDATA%\MajorCraft\runtime\jre21
            string managedDir = Path.Combine(config.RuntimeDir, "jre21");
            string managedJava = FindJavawInTree(managedDir);
            if (managedJava != null && IsJava21OrNewer(managedJava))
            {
                log("[Java] Найдена встроенная Java 21: " + managedJava);
                return managedJava;
            }

            // 3. Check existing Java 21 installations on the machine (fast path)
            string existing = TryFindSystemJava21();
            if (existing != null)
            {
                log("[Java] Найдена локальная Java 21: " + existing);
                return existing;
            }

            // 4. Download official Adoptium Temurin 21 JRE x64
            log("[Java] Java 21 не найдена. Загружаем официальную Eclipse Temurin JRE 21 x64…");
            progress?.Report(new ProgressUpdate
            {
                StageTitle = "Шаг 1/5 · Загрузка Java 21",
                Detail = "Подключаемся к Adoptium Temurin…",
                Percent = 2
            });

            string zipPath = Path.Combine(config.RuntimeDir, "temurin-jre21.zip.download");
            string extractTmp = Path.Combine(config.RuntimeDir, "jre21-extract-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
                {
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("MajorCraftLauncher/" + UpdaterService.GetCurrentVersionString());
                    using (var resp = await http.GetAsync(Temurin21DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        long total = resp.Content.Headers.ContentLength ?? 0;
                        using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var output = File.Create(zipPath))
                        {
                            var buffer = new byte[65536];
                            long received = 0;
                            long lastReportBytes = 0;
                            while (true)
                            {
                                int n = await input.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                                if (n == 0) break;
                                await output.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false);
                                received += n;
                                if (received - lastReportBytes >= 256 * 1024 || received == total)
                                {
                                    lastReportBytes = received;
                                    double pct = total > 0 ? Math.Min(85.0, received * 85.0 / total) : -1;
                                    string detail = total > 0
                                        ? string.Format("Temurin JRE 21 · {0:F1} / {1:F1} МБ", received / 1048576.0, total / 1048576.0)
                                        : string.Format("Temurin JRE 21 · {0:F1} МБ", received / 1048576.0);
                                    progress?.Report(new ProgressUpdate
                                    {
                                        StageTitle = "Шаг 1/5 · Загрузка Java 21",
                                        Detail = detail,
                                        Percent = pct
                                    });
                                }
                            }
                        }
                    }
                }

                progress?.Report(new ProgressUpdate
                {
                    StageTitle = "Шаг 1/5 · Распаковка Java 21",
                    Detail = "Распаковываем портативную среду Java 21…",
                    Percent = 90
                });

                await Task.Run(() =>
                {
                    if (Directory.Exists(extractTmp)) Directory.Delete(extractTmp, true);
                    ZipFile.ExtractToDirectory(zipPath, extractTmp);
                    if (Directory.Exists(managedDir)) Directory.Delete(managedDir, true);
                    // Unwrap single top-level directory if present
                    var subDirs = Directory.GetDirectories(extractTmp);
                    if (subDirs.Length == 1 && Directory.GetFiles(extractTmp).Length == 0)
                        Directory.Move(subDirs[0], managedDir);
                    else
                        Directory.Move(extractTmp, managedDir);
                }, ct).ConfigureAwait(false);

                managedJava = FindJavawInTree(managedDir);
                if (managedJava == null || !IsJava21OrNewer(managedJava))
                    throw new InvalidOperationException("Не удалось проверить распакованную Java 21.");

                log("[Java] Портативная Java 21 готова: " + managedJava);
                progress?.Report(new ProgressUpdate
                {
                    StageTitle = "Шаг 1/5 · Java 21 готова",
                    Detail = "Портативная Eclipse Temurin 21 установлена",
                    Percent = 100
                });
                return managedJava;
            }
            finally
            {
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                try { if (Directory.Exists(extractTmp)) Directory.Delete(extractTmp, true); } catch { }
            }
        }

        private static string TryFindSystemJava21()
        {
            var candidates = new[]
            {
                Environment.GetEnvironmentVariable("JAVA_HOME"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Eclipse Adoptium"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Java"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BellSoft"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Zulu")
            };

            foreach (string root in candidates)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                try
                {
                    string direct = Path.Combine(root, "bin", "javaw.exe");
                    if (File.Exists(direct) && IsJava21OrNewer(direct)) return direct;

                    foreach (string dir in Directory.GetDirectories(root))
                    {
                        string name = Path.GetFileName(dir);
                        if (name.IndexOf("21", StringComparison.OrdinalIgnoreCase) < 0 &&
                            name.IndexOf("jdk", StringComparison.OrdinalIgnoreCase) < 0 &&
                            name.IndexOf("jre", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        string j = Path.Combine(dir, "bin", "javaw.exe");
                        if (File.Exists(j) && IsJava21OrNewer(j)) return j;
                    }
                }
                catch { }
            }
            return null;
        }

        private static string FindJavawInTree(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
            string direct = Path.Combine(dir, "bin", "javaw.exe");
            if (File.Exists(direct)) return direct;
            try
            {
                return Directory.EnumerateFiles(dir, "javaw.exe", SearchOption.AllDirectories).FirstOrDefault();
            }
            catch { return null; }
        }

        public static bool IsJava21OrNewer(string javawPath)
        {
            if (string.IsNullOrWhiteSpace(javawPath) || !File.Exists(javawPath)) return false;
            string javaExe = Path.Combine(Path.GetDirectoryName(javawPath) ?? "", "java.exe");
            if (!File.Exists(javaExe)) javaExe = javawPath;

            try
            {
                var psi = new ProcessStartInfo(javaExe, "-version")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return false;
                    string err = p.StandardError.ReadToEnd();
                    string std = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    string output = err + "\n" + std;
                    var m = Regex.Match(output, "version \"(\\d+)(?:\\.(\\d+))?");
                    if (m.Success && int.TryParse(m.Groups[1].Value, out int major))
                        return major >= 21;
                }
            }
            catch { }
            return false;
        }

        public static bool MatchesSha256(string path, string expectedHex)
        {
            if (!File.Exists(path) || string.IsNullOrWhiteSpace(expectedHex)) return false;
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
            {
                string actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
                return actual.Equals(expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        public static bool MatchesSha1(string path, string expectedHex)
        {
            if (!File.Exists(path) || string.IsNullOrWhiteSpace(expectedHex)) return false;
            using (var sha = SHA1.Create())
            using (var fs = File.OpenRead(path))
            {
                string actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
                return actual.Equals(expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        public static bool MatchesSha512(string path, string expectedHex)
        {
            if (!File.Exists(path) || string.IsNullOrWhiteSpace(expectedHex)) return false;
            using (var sha = SHA512.Create())
            using (var fs = File.OpenRead(path))
            {
                string actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
                return actual.Equals(expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
