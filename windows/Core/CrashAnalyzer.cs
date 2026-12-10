using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace MajorCraftLauncher.Core
{
    public sealed class CrashDiagnosis
    {
        public string Title { get; set; }
        public string Advice { get; set; }
        public string CrashReportPath { get; set; }
        public bool SuggestDisableShaders { get; set; }
        public bool SuggestG1Gc { get; set; }
    }

    public static class CrashAnalyzer
    {
        private static readonly Regex TokenArgRegex = new Regex(@"(--accessToken(?:\s+|=))(""[^""]+""|\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex BearerRegex = new Regex(@"(Bearer\s+)[A-Za-z0-9._\-+/=]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CookieSessionRegex = new Regex(@"(vg_session=)[^;\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex JsonSecretRegex = new Regex(@"(""(?:accessToken|clientToken|password|protectedAccessToken)""\s*:\s*"")[^""]*("")", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RealmsJwtRegex = new Regex(@"(Failed to parse into SignedJWT:\s*)[A-Za-z0-9._\-]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex WindowsUserPathRegex = new Regex(@"([A-Za-z]:[\\/]Users[\\/])([^\\/:*?""<>|\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static CrashDiagnosis Analyze(int exitCode, string consoleLog, string instanceDir, int allocatedRamMb, bool earlyCrash = false, DateTime? gameStartedUtc = null)
        {
            string combined = consoleLog ?? "";
            string latestCrashFile = FindRecentCrashReport(instanceDir, gameStartedUtc);
            if (!string.IsNullOrEmpty(latestCrashFile))
            {
                try
                {
                    string crashText = File.ReadAllText(latestCrashFile);
                    if (crashText.Length > 14000) crashText = crashText.Substring(0, 14000);
                    combined = combined + "\n" + crashText;
                }
                catch { }
            }

            if (ContainsAny(combined, "Unrecognized VM option 'ZGenerational'", "Unrecognized VM option 'UseZGC'", "Error: Could not create the Java Virtual Machine"))
            {
                return new CrashDiagnosis
                {
                    Title = "Ошибка флагов виртуальной машины Java (GC)",
                    Advice = "Выбранная Java не поддерживает текущие флаги ZGC. Нажми «На G1GC и запустить» ниже или очисти путь к своей Java в «Опциях», чтобы использовать встроенную Temurin 21.",
                    CrashReportPath = latestCrashFile,
                    SuggestG1Gc = true
                };
            }

            if (ContainsAny(combined, "OutOfMemoryError", "Java heap space", "GC overhead limit exceeded", "Could not reserve enough space"))
            {
                return new CrashDiagnosis
                {
                    Title = "Не хватило оперативной памяти (ОЗУ)",
                    Advice = string.Format("Сейчас выделено {0} МБ. Открой вкладку «Опции» и увеличь ОЗУ до 3072–4096 МБ (либо поставь 0 для автоподбора).", allocatedRamMb),
                    CrashReportPath = latestCrashFile
                };
            }

            if (ContainsAny(combined, "ModResolutionException", "Incompatible mods found", "MixinApplyError", "MixinTransformerError", "NoSuchMethodError", "NoClassDefFoundError"))
            {
                return new CrashDiagnosis
                {
                    Title = "Конфликт версий модов",
                    Advice = "Открой вкладку «Моды» и нажми «Починить» (или «Починить файлы клиента» в «Опциях») — лаунчер восстановит официальные файлы сборки без потери миров.",
                    CrashReportPath = latestCrashFile
                };
            }

            string errorSection = ExtractErrorSection(combined);

            if (ContainsAny(combined, "GLFW error", "WGL:", "OpenGL error", "GL_OUT_OF_MEMORY", "GL_INVALID_", "Pixel format not accelerated", "ig75icd", "atio6axx", "nvoglv64", "iris.shaderpack")
                || ContainsAny(errorSection, "net.irisshaders", "complementary"))
            {
                return new CrashDiagnosis
                {
                    Title = "Ошибка видеодрайвера OpenGL / шейдеров Iris",
                    Advice = "Попробуй нажать «Без шейдеров и запустить» ниже или обнови драйвер видеокарты (NVIDIA / AMD / Intel).",
                    CrashReportPath = latestCrashFile,
                    SuggestDisableShaders = true
                };
            }

            if (ContainsAny(combined, "Invalid session", "401 Unauthorized", "ForbiddenOperationException")
                || ContainsAny(errorSection, "[authlib-injector] [ERROR]", "moe.yushi.authlibinjector"))
            {
                return new CrashDiagnosis
                {
                    Title = "Ошибка авторизации аккаунта",
                    Advice = "Сессия могла устареть. Нажми «Выйти» в правой панели и войди в аккаунт world404.ru заново.",
                    CrashReportPath = latestCrashFile
                };
            }

            if (ContainsAny(errorSection, "UnknownHostException", "ConnectException", "SocketTimeoutException", "SSLHandshakeException"))
            {
                return new CrashDiagnosis
                {
                    Title = "Сетевая ошибка при подключении",
                    Advice = "Проверь доступность интернета и антивирус/брандмауэр — лаунчер или игра не смогли связаться с сервером world404.ru.",
                    CrashReportPath = latestCrashFile
                };
            }

            if (exitCode == -1073740791 || exitCode == -1073741819 || (exitCode == -1 && earlyCrash))
            {
                return new CrashDiagnosis
                {
                    Title = "Аварийное завершение графики / драйвера (код " + exitCode + ")",
                    Advice = "Часто вызывается несовместимостью шейдеров, устаревшим видеодрайвером или оверлеями (RivaTuner / Discord). Попробуй кнопку «Без шейдеров и запустить» ниже.",
                    CrashReportPath = latestCrashFile,
                    SuggestDisableShaders = true
                };
            }

            return new CrashDiagnosis
            {
                Title = "Minecraft завершился с ошибкой (код " + exitCode + ")",
                Advice = "Нажми «ZIP-отчёт» или «Консоль» и отправь отчёт администратору — токены и имя пользователя Windows автоматически скрыты.",
                CrashReportPath = latestCrashFile,
                SuggestDisableShaders = earlyCrash
            };
        }

        public static string SanitizeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = TokenArgRegex.Replace(text, "$1[REDACTED]");
            s = BearerRegex.Replace(s, "$1[REDACTED]");
            s = CookieSessionRegex.Replace(s, "$1[REDACTED]");
            s = JsonSecretRegex.Replace(s, "$1[REDACTED]$2");
            s = RealmsJwtRegex.Replace(s, "$1[REDACTED]");
            s = WindowsUserPathRegex.Replace(s, "$1[USER]");
            return s;
        }

        private static string ExtractErrorSection(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder();
            using (var sr = new StringReader(text))
            {
                string line;
                bool inSystemDetails = false;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.IndexOf("---- Minecraft Crash Report ----", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        inSystemDetails = false;
                        continue;
                    }
                    if (line.IndexOf("-- System Details --", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        inSystemDetails = true;
                        continue;
                    }
                    if (inSystemDetails) continue;
                    if (line.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0
                        || line.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0
                        || line.IndexOf("Caused by:", StringComparison.OrdinalIgnoreCase) >= 0
                        || line.StartsWith("\tat ", StringComparison.Ordinal)
                        || line.StartsWith("    at ", StringComparison.Ordinal)
                        || line.IndexOf("/ERROR]", StringComparison.OrdinalIgnoreCase) >= 0
                        || line.IndexOf("[STDERR]", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        sb.AppendLine(line);
                    }
                }
            }
            return sb.ToString();
        }

        public static void CreateDiagnosticsZip(
            string outputZipPath,
            string summaryReport,
            string launcherLogPath,
            string instanceDir,
            string recentCrashReportPath)
        {
            string tmp = outputZipPath + ".tmp";
            try
            {
                using (var fs = File.Create(tmp))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    AddSanitizedEntry(zip, "diagnostics-summary.txt", summaryReport ?? "");

                    if (!string.IsNullOrWhiteSpace(launcherLogPath) && File.Exists(launcherLogPath))
                        AddSanitizedFile(zip, "launcher.log", launcherLogPath, maxBytes: 512 * 1024);

                    if (!string.IsNullOrWhiteSpace(instanceDir))
                    {
                        string latestLog = Path.Combine(instanceDir, "logs", "latest.log");
                        if (File.Exists(latestLog))
                            AddSanitizedFile(zip, "minecraft-latest.log", latestLog, maxBytes: 1024 * 1024);
                    }

                    string crashPath = !string.IsNullOrWhiteSpace(recentCrashReportPath) && File.Exists(recentCrashReportPath)
                        ? recentCrashReportPath
                        : FindRecentCrashReport(instanceDir);
                    if (!string.IsNullOrWhiteSpace(crashPath) && File.Exists(crashPath))
                        AddSanitizedFile(zip, Path.GetFileName(crashPath), crashPath, maxBytes: 512 * 1024);
                }

                LauncherConfig.AtomicMoveFile(tmp, outputZipPath);
            }
            finally
            {
                if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            }
        }

        private static void AddSanitizedEntry(ZipArchive zip, string entryName, string rawText)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using (var sw = new StreamWriter(entry.Open(), LauncherConfig.Utf8NoBom))
                sw.Write(SanitizeText(rawText));
        }

        private static void AddSanitizedFile(ZipArchive zip, string entryName, string filePath, int maxBytes)
        {
            try
            {
                string content;
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length > maxBytes)
                        fs.Seek(fs.Length - maxBytes, SeekOrigin.Begin);
                    using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                        content = sr.ReadToEnd();
                }
                AddSanitizedEntry(zip, entryName, content);
            }
            catch { }
        }

        public static string FindRecentCrashReport(string instanceDir, DateTime? minWriteTimeUtc = null)
        {
            if (string.IsNullOrWhiteSpace(instanceDir)) return null;
            string dir = Path.Combine(instanceDir, "crash-reports");
            if (!Directory.Exists(dir)) return null;
            try
            {
                var recent = Directory.GetFiles(dir, "crash-*.txt")
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();
                if (recent != null && (DateTime.UtcNow - recent.LastWriteTimeUtc) < TimeSpan.FromMinutes(10))
                {
                    if (!minWriteTimeUtc.HasValue || recent.LastWriteTimeUtc >= minWriteTimeUtc.Value.AddSeconds(-2))
                        return recent.FullName;
                }
            }
            catch { }
            return null;
        }

        private static bool ContainsAny(string haystack, params string[] needles)
        {
            if (string.IsNullOrEmpty(haystack)) return false;
            foreach (string needle in needles)
            {
                if (haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }
    }
}
