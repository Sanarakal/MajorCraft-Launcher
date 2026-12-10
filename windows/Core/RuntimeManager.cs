using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace MajorCraftLauncher.Core
{
    public sealed class JavaInstallation
    {
        public string JavawPath { get; set; }
        public int MajorVersion { get; set; }
        public bool Is64Bit { get; set; }
        public bool IsHotSpot { get; set; }
        public string RawSummary { get; set; }

        /// <summary>
        /// Generational ZGC flag -XX:+ZGenerational was added in Java 21, made default in 23,
        /// deprecated in 24 and REMOVED in Java 25 (JEP 490). Only pass it on Java 21-22 HotSpot!
        /// </summary>
        public bool SupportsExplicitZGenerational => Is64Bit && IsHotSpot && MajorVersion >= 21 && MajorVersion <= 22;
        public bool SupportsZgc => Is64Bit && IsHotSpot && MajorVersion >= 21;
    }

    public sealed class RuntimeManager
    {
        public const string AuthlibInjectorSha256 = "9c7f4343e6c82034958ffb48c14a2cb0c85928be7283103ce17da00c6d5a7b10";
        private const string AuthlibInjectorOfficialUrl =
            "https://authlib-injector.yushi.moe/artifact/56/authlib-injector-1.2.8.jar";
        private const string AuthlibInjectorGitHubUrl =
            "https://github.com/yushijinhun/authlib-injector/releases/download/v1.2.8/authlib-injector-1.2.8.jar";
        private const string AdoptiumApiUrl =
            "https://api.adoptium.net/v3/assets/latest/21/hotspot?architecture=x64&image_type=jre&os=windows&vendor=eclipse";

        private static readonly HttpClient Http = CreateHttpClient();

        private readonly LauncherConfig config;
        private readonly Action<string> log;

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MajorCraftLauncher/" + UpdaterService.GetCurrentVersionString());
            return client;
        }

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
                StageTitle = "Шаг 1/5 · Модуль авторизации",
                Detail = "Загружаем authlib-injector 1.2.8…",
                Percent = 3
            });

            string tmpPath = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Exception lastError = null;

            foreach (string url in mirrors)
            {
                ct.ThrowIfCancellationRequested();
                if (!MinecraftInstaller.IsAllowedDownloadUrl(url)) continue;
                try
                {
                    log("[Runtime] Загружаем authlib-injector.jar с " + url + "…");
                    string computedSha;
                    using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                    using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                            throw new HttpRequestException("HTTP " + (int)resp.StatusCode);

                        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                        using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var output = File.Create(tmpPath))
                        {
                            byte[] buf = new byte[65536];
                            while (true)
                            {
                                int n = await MinecraftInstaller.ReadWithTimeoutAsync(input, buf, 0, buf.Length, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
                                if (n == 0) break;
                                hasher.AppendData(buf, 0, n);
                                await output.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                            }
                            computedSha = BitConverter.ToString(hasher.GetHashAndReset()).Replace("-", "");
                        }
                    }

                    if (!string.Equals(computedSha, AuthlibInjectorSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Контрольная сумма SHA-256 authlib-injector.jar не совпала.");

                    LauncherConfig.AtomicMoveFile(tmpPath, target);
                    log("[Runtime] authlib-injector 1.2.8 проверен по SHA-256.");
                    return target;
                }
                catch (OperationCanceledException) { throw; }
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

            throw new InvalidOperationException("Не удалось скачать проверенный authlib-injector.jar: " + (lastError?.Message ?? "все источники недоступны"));
        }

        public async Task<JavaInstallation> EnsureJava21Async(RuntimeMirrorInfo runtimeMirror, IProgress<ProgressUpdate> progress, CancellationToken ct)
        {
            // 1. User custom Java override (explicitly requested by user)
            if (!string.IsNullOrWhiteSpace(config.Preferences.CustomJavaPath) && File.Exists(config.Preferences.CustomJavaPath))
            {
                var custom = ProbeJava(config.Preferences.CustomJavaPath);
                if (custom != null && custom.MajorVersion >= 21 && custom.Is64Bit)
                {
                    log("[Java] Используется пользовательская Java " + custom.MajorVersion + " x64: " + custom.JavawPath);
                    return custom;
                }
                log("[Java] Указанная вручную Java не подходит (требуется 64-bit Java 21+), ищем подходящую…");
            }

            // 2. Managed portable Temurin JRE 21 inside %LOCALAPPDATA%\MajorCraft\runtime\jre21 (preferred for max stability!)
            string managedDir = Path.Combine(config.RuntimeDir, "jre21");
            string readyMarker = Path.Combine(managedDir, ".ready");
            string managedJava = FindJavawInTree(managedDir);
            if (managedJava != null && File.Exists(readyMarker))
            {
                var probed = ProbeJava(managedJava);
                if (probed != null && probed.MajorVersion == 21 && probed.Is64Bit)
                {
                    log("[Java] Используется встроенная Temurin Java 21 x64: " + probed.JavawPath);
                    return probed;
                }
            }

            // 3. Check existing system Java 21 x64 HotSpot installations (strictly Java 21 to avoid Java 24/25 breakage!)
            var systemJava = TryFindSystemJava21();
            if (systemJava != null)
            {
                log("[Java] Найдена локальная Java 21 x64: " + systemJava.JavawPath);
                return systemJava;
            }

            // 4. Download Eclipse Temurin 21 JRE x64 with SHA-256 verification + Dual-Mirror + HTTP Range resume!
            log("[Java] Java 21 x64 не найдена. Подготавливаем Eclipse Temurin JRE 21 x64…");
            progress?.Report(new ProgressUpdate
            {
                StageTitle = "Шаг 1/5 · Загрузка Java 21",
                Detail = "Получаем контрольную сумму Temurin 21…",
                Percent = 2
            });

            var sources = await ResolveJavaDownloadSourcesAsync(runtimeMirror, ct).ConfigureAwait(false);
            if (sources.Count == 0)
                throw new InvalidOperationException("Не удалось получить список источников Java 21.");

            string zipPath = null;
            string extractTmp = Path.Combine(config.RuntimeDir, "jre21-extract-" + Guid.NewGuid().ToString("N"));
            Exception lastErr = null;
            bool downloadedOk = false;

            try
            {
                foreach (var src in sources)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!MinecraftInstaller.IsAllowedDownloadUrl(src.Url)) continue;
                    string srcPartPath = Path.Combine(config.RuntimeDir, "temurin-jre21-" + ShortUrlHash(src.Url + "|" + (src.ExpectedSha256 ?? "")) + ".zip.part");
                    try
                    {
                        log("[Java] Источник JRE 21: " + src.Label + " (" + src.Url + ")");
                        bool hadPriorPart = File.Exists(srcPartPath) && new FileInfo(srcPartPath).Length > 0;
                        await DownloadWithRangeResumeAsync(src.Url, srcPartPath, src.ExpectedSha256, src.ExpectedSize, "Шаг 1/5 · Загрузка Java 21", "Temurin JRE 21", progress, ct, 0).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(src.ExpectedSha256) && !MatchesSha256(srcPartPath, src.ExpectedSha256))
                        {
                            try { File.Delete(srcPartPath); } catch { }
                            if (hadPriorPart)
                            {
                                log("[Java] Повреждённый .part-файл удалён — повторяем полную загрузку с начала…");
                                await DownloadWithRangeResumeAsync(src.Url, srcPartPath, src.ExpectedSha256, src.ExpectedSize, "Шаг 1/5 · Загрузка Java 21", "Temurin JRE 21", progress, ct, 0).ConfigureAwait(false);
                            }
                            if (!MatchesSha256(srcPartPath, src.ExpectedSha256))
                            {
                                try { File.Delete(srcPartPath); } catch { }
                                throw new InvalidDataException("Контрольная сумма SHA-256 архива Java 21 не совпала!");
                            }
                        }
                        log("[Java] Архив Temurin JRE 21 проверен по SHA-256.");
                        zipPath = srcPartPath;
                        downloadedOk = true;
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        lastErr = ex;
                        log("[Java] Источник " + src.Label + " не удался: " + ex.Message);
                    }
                }

                if (!downloadedOk)
                    throw new IOException("Не удалось скачать Java 21 ни с одного источника: " + (lastErr?.Message ?? "ошибка сети"), lastErr);

                progress?.Report(new ProgressUpdate
                {
                    StageTitle = "Шаг 1/5 · Распаковка Java 21",
                    Detail = "Распаковываем портативную среду Java 21…",
                    Percent = 90
                });

                await Task.Run(() =>
                {
                    if (Directory.Exists(extractTmp)) Directory.Delete(extractTmp, true);
                    SafeExtractZip(zipPath, extractTmp);

                    string oldDir = managedDir + ".old-" + Guid.NewGuid().ToString("N");
                    bool movedOld = false;
                    try
                    {
                        if (Directory.Exists(managedDir))
                        {
                            Directory.Move(managedDir, oldDir);
                            movedOld = true;
                        }

                        var subDirs = Directory.GetDirectories(extractTmp);
                        if (subDirs.Length == 1 && Directory.GetFiles(extractTmp).Length == 0)
                            Directory.Move(subDirs[0], managedDir);
                        else
                            Directory.Move(extractTmp, managedDir);

                        File.WriteAllText(readyMarker, DateTime.UtcNow.ToString("o"), LauncherConfig.Utf8NoBom);
                        try { if (Directory.Exists(oldDir)) Directory.Delete(oldDir, true); } catch { }
                    }
                    catch
                    {
                        if (movedOld && !Directory.Exists(managedDir) && Directory.Exists(oldDir))
                        {
                            try { Directory.Move(oldDir, managedDir); } catch { }
                        }
                        throw;
                    }
                }, ct).ConfigureAwait(false);

                try { if (!string.IsNullOrEmpty(zipPath) && File.Exists(zipPath)) File.Delete(zipPath); } catch { }

                managedJava = FindJavawInTree(managedDir);
                var result = ProbeJava(managedJava);
                if (result == null || result.MajorVersion < 21 || !result.Is64Bit)
                    throw new InvalidOperationException("Не удалось проверить распакованную Java 21 x64.");

                log("[Java] Портативная Java 21 готова: " + result.JavawPath);
                progress?.Report(new ProgressUpdate
                {
                    StageTitle = "Шаг 1/5 · Java 21 готова",
                    Detail = "Портативная Eclipse Temurin 21 x64 установлена",
                    Percent = 100
                });
                return result;
            }
            finally
            {
                try { if (Directory.Exists(extractTmp)) Directory.Delete(extractTmp, true); } catch { }
            }
        }

        private sealed class RuntimeSource
        {
            public string Label;
            public string Url;
            public string ExpectedSha256;
            public long ExpectedSize;
        }

        private async Task<List<RuntimeSource>> ResolveJavaDownloadSourcesAsync(RuntimeMirrorInfo mirror, CancellationToken ct)
        {
            var list = new List<RuntimeSource>();
            string siteOrigin = (config.Bootstrap?.SiteUrl ?? "https://world404.ru").TrimEnd('/');

            // 1. Try world404.ru verified mirror first if present in windows-manifest.json (fast & VPN-free in RU!)
            if (mirror != null && !string.IsNullOrWhiteSpace(mirror.Url) && !string.IsNullOrWhiteSpace(mirror.Sha256))
            {
                string fullUrl = mirror.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? mirror.Url
                    : siteOrigin + (mirror.Url.StartsWith("/") ? mirror.Url : "/" + mirror.Url);
                if (MinecraftInstaller.IsAllowedDownloadUrl(fullUrl))
                {
                    list.Add(new RuntimeSource
                    {
                        Label = "world404.ru mirror",
                        Url = fullUrl,
                        ExpectedSha256 = mirror.Sha256,
                        ExpectedSize = mirror.Size ?? 0
                    });
                }
            }

            // 2. Query Adoptium API v3 JSON for official download URL + exact SHA-256 checksum
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, AdoptiumApiUrl))
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    if (resp.IsSuccessStatusCode)
                    {
                        string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                        var arr = json.DeserializeObject(text) as object[];
                        var first = arr != null && arr.Length > 0 ? arr[0] as Dictionary<string, object> : null;
                        var bin = first != null && first.ContainsKey("binary") ? first["binary"] as Dictionary<string, object> : null;
                        var pkg = bin != null && bin.ContainsKey("package") ? bin["package"] as Dictionary<string, object> : null;
                        string link = pkg != null && pkg.ContainsKey("link") ? pkg["link"]?.ToString() : null;
                        string sha = pkg != null && pkg.ContainsKey("checksum") ? pkg["checksum"]?.ToString() : null;
                        long size = pkg != null && pkg.ContainsKey("size") && pkg["size"] != null ? Convert.ToInt64(pkg["size"]) : 0;
                        if (!string.IsNullOrWhiteSpace(link) && !string.IsNullOrWhiteSpace(sha) && MinecraftInstaller.IsAllowedDownloadUrl(link))
                        {
                            list.Add(new RuntimeSource
                            {
                                Label = "Eclipse Adoptium",
                                Url = link,
                                ExpectedSha256 = sha,
                                ExpectedSize = size
                            });
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                log("[Java] Adoptium API недоступен (" + ex.Message + "), используем резервное зеркало.");
            }

            return list;
        }

        private static string ShortUrlHash(string url)
        {
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(url ?? ""));
                return BitConverter.ToString(h, 0, 6).Replace("-", "").ToLowerInvariant();
            }
        }

        private static async Task DownloadWithRangeResumeAsync(
            string url,
            string partPath,
            string expectedSha256,
            long expectedSize,
            string stageTitle,
            string label,
            IProgress<ProgressUpdate> progress,
            CancellationToken ct,
            int rangeRetry = 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(partPath));
            if (File.Exists(partPath) && !string.IsNullOrWhiteSpace(expectedSha256) && MatchesSha256(partPath, expectedSha256))
                return;

            long existingLen = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            if (expectedSize > 0 && existingLen >= expectedSize)
            {
                File.Delete(partPath);
                existingLen = 0;
            }

            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (existingLen > 0)
                    req.Headers.Range = new RangeHeaderValue(existingLen, null);

                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        if (rangeRetry >= 1)
                            throw new HttpRequestException("HTTP 416 Range Not Satisfiable");
                        File.Delete(partPath);
                        await DownloadWithRangeResumeAsync(url, partPath, expectedSha256, expectedSize, stageTitle, label, progress, ct, rangeRetry + 1).ConfigureAwait(false);
                        return;
                    }

                    resp.EnsureSuccessStatusCode();
                    bool append = resp.StatusCode == HttpStatusCode.PartialContent && existingLen > 0;
                    if (!append) existingLen = 0;

                    long contentLen = resp.Content.Headers.ContentLength ?? 0;
                    long total = contentLen > 0 ? existingLen + contentLen : expectedSize;

                    var sw = Stopwatch.StartNew();
                    long sessionBytes = 0;
                    long received = existingLen;
                    long lastReportMs = 0;

                    using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = new FileStream(partPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        var buffer = new byte[65536];
                        while (true)
                        {
                            int n = await MinecraftInstaller.ReadWithTimeoutAsync(input, buffer, 0, buffer.Length, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                            if (n == 0) break;
                            await output.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false);
                            received += n;
                            sessionBytes += n;

                            long ms = sw.ElapsedMilliseconds;
                            if (ms - lastReportMs >= 160 || (total > 0 && received >= total))
                            {
                                lastReportMs = ms;
                                double speed = ms > 150 ? (sessionBytes * 1000.0 / ms) : 0;
                                double eta = (speed > 1024 && total > received) ? (total - received) / speed : -1;
                                double pct = total > 0 ? Math.Min(88.0, received * 88.0 / total) : -1;
                                string detail = total > 0
                                    ? string.Format("{0} · {1:F1} / {2:F1} МБ", label, received / 1048576.0, total / 1048576.0)
                                    : string.Format("{0} · {1:F1} МБ", label, received / 1048576.0);
                                progress?.Report(new ProgressUpdate
                                {
                                    StageTitle = stageTitle,
                                    Detail = detail,
                                    Percent = pct,
                                    SpeedBytesPerSec = speed,
                                    EtaSeconds = eta
                                });
                            }
                        }
                    }
                }
            }
        }

        private static void SafeExtractZip(string zipPath, string destinationDir)
        {
            Directory.CreateDirectory(destinationDir);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.FullName)) continue;
                    string clean = entry.FullName.Replace('\\', '/');
                    while (clean.StartsWith("./", StringComparison.Ordinal))
                        clean = clean.Substring(2);
                    if (string.IsNullOrEmpty(clean) || clean == ".") continue;
                    if (clean.EndsWith("/"))
                    {
                        string trimmedDir = clean.TrimEnd('/');
                        if (string.IsNullOrEmpty(trimmedDir) || trimmedDir == ".") continue;
                        string dirPath = LauncherConfig.SafeCombineUnderRoot(destinationDir, trimmedDir);
                        Directory.CreateDirectory(dirPath);
                        continue;
                    }
                    string target = LauncherConfig.SafeCombineUnderRoot(destinationDir, clean);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, true);
                }
            }
        }

        private static JavaInstallation TryFindSystemJava21()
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
                    var directInfo = ProbeJava(direct);
                    if (directInfo != null && directInfo.MajorVersion == 21 && directInfo.Is64Bit && directInfo.IsHotSpot)
                        return directInfo;

                    foreach (string dir in Directory.GetDirectories(root))
                    {
                        string name = Path.GetFileName(dir);
                        if (name.IndexOf("21", StringComparison.OrdinalIgnoreCase) < 0 &&
                            name.IndexOf("jdk", StringComparison.OrdinalIgnoreCase) < 0 &&
                            name.IndexOf("jre", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        string j = Path.Combine(dir, "bin", "javaw.exe");
                        var info = ProbeJava(j);
                        if (info != null && info.MajorVersion == 21 && info.Is64Bit && info.IsHotSpot)
                            return info;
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

        public static JavaInstallation ProbeJava(string javawPath)
        {
            if (string.IsNullOrWhiteSpace(javawPath) || !File.Exists(javawPath)) return null;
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
                    if (p == null) return null;
                    var errTask = p.StandardError.ReadToEndAsync();
                    var stdTask = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(3500))
                    {
                        try { p.Kill(); } catch { }
                        return null;
                    }
                    Task.WhenAll(errTask, stdTask).Wait(1000);
                    string errText = errTask.IsCompleted && !errTask.IsFaulted ? (errTask.Result ?? "") : "";
                    string stdText = stdTask.IsCompleted && !stdTask.IsFaulted ? (stdTask.Result ?? "") : "";
                    string output = errText + "\n" + stdText;
                    return ParseJavaVersionOutput(javawPath, output);
                }
            }
            catch
            {
                return null;
            }
        }

        public static JavaInstallation ParseJavaVersionOutput(string javawPath, string versionOutput)
        {
            if (string.IsNullOrWhiteSpace(versionOutput)) return null;
            var m = Regex.Match(versionOutput, "version \"(\\d+)(?:\\.(\\d+))?");
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out int major))
                return null;

            bool is64 = versionOutput.IndexOf("64-Bit", StringComparison.OrdinalIgnoreCase) >= 0
                || versionOutput.IndexOf("amd64", StringComparison.OrdinalIgnoreCase) >= 0
                || versionOutput.IndexOf("x86_64", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isOpenJ9 = versionOutput.IndexOf("OpenJ9", StringComparison.OrdinalIgnoreCase) >= 0
                || versionOutput.IndexOf("Eclipse OpenJ9", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isHotSpot = !isOpenJ9;

            string firstLine = versionOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            return new JavaInstallation
            {
                JavawPath = javawPath,
                MajorVersion = major,
                Is64Bit = is64,
                IsHotSpot = isHotSpot,
                RawSummary = firstLine.Trim()
            };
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
