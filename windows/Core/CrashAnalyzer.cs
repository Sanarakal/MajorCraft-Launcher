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
        private static readonly Regex TokenArgRegex = new Regex(@"(--accessToken\s+)(""[^""]+""|\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex BearerRegex = new Regex(@"(Bearer\s+)[A-Za-z0-9._\-]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CookieSessionRegex = new Regex(@"(vg_session=)[^;\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex JsonSecretRegex = new Regex(@"(""(?:accessToken|clientToken|password|protectedAccessToken)""\s*:\s*"")[^""]*("")", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex WindowsUserPathRegex = new Regex(@"([A-Za-z]:\\Users\\)([^\\/:*?""<>|\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static CrashDiagnosis Analyze(int exitCode, string consoleLog, string instanceDir, int allocatedRamMb, bool earlyCrash = false)
        {
            string combined = consoleLog ?? "";
            string latestCrashFile = FindRecentCrashReport(instanceDir);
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

            if (ContainsAny(combined, "Unrecognized VM option 'ZGenerational'", "UseZGC", "Error: Could not create the Java Virtual Machine"))
            {
                return new CrashDiagnosis
                {
                    Title = "Ошибка флагов виртуальной машины Java (GC)",
                    Advice = "Выбранная Java не поддерживает текущие флаги ZGC. Нажми «Переключить на G1GC» или очисти путь к своей Java в настройках, чтобы использовать встроенную Temurin 21.",
                    CrashReportPath = latestCrashFile,
                    SuggestG1Gc = true
                };
            }

            if (ContainsAny(combined, "OutOfMemoryError", "Java heap space", "GC overhead limit exceeded", "Could not reserve enough space"))
            {
                return new CrashDiagnosis
                {
                    Title = "Не хватило оперативной памяти (ОЗУ)",
                    Advice = string.Format("Сейчас выделено {0} МБ. Открой вкладку «Настройки» и увеличь ОЗУ до 3072–4096 МБ (либо поставь 0 для автоподбора).", allocatedRamMb),
                    CrashReportPath = latestCrashFile
                };
            }

            if (ContainsAny(combined, "GLFW error", "WGL:", "OpenGL", "Pixel format not accelerated", "ig75icd", "atio6axx", "nvoglv64", "iris.shaderpack", "net.irisshaders", "complementary"))
            {
                return new CrashDiagnosis
                {
                    Title = "Ошибка видеодрайвера OpenGL / шейдеров Iris",
                    Advice = "Попробуй нажать «Без шейдеров» ниже для безопасного запуска или обнови драйвер видеокарты (NVIDIA / AMD / Intel).",
                    CrashReportPath = latestCrashFile,
                    SuggestDisableShaders = true
                };
            }

            if (ContainsAny(combined, "ModResolutionException", "Incompatible mods found", "MixinApplyError", "MixinTransformerError"))
            {
                return new CrashDiagnosis
                {
                    Title = "Конфликт версий модов",
                    Advice = "Открой «Сборка и моды» и нажми «Починить клиент» — лаунчер проверит и восстановит официальные файлы сборки без потери твоих миров.",
                    CrashReportPath = latestCrashFile
                };
            }

            if (ContainsAny(combined, "authlib-injector", "Invalid session", "401 Unauthorized", "ForbiddenOperationException"))
            {
                return new CrashDiagnosis
                {
                    Title = "Ошибка авторизации аккаунта",
                    Advice = "Сессия могла устареть. Нажми «Выйти» в правой панели и войди в аккаунт world404.ru заново.",
                    CrashReportPath = latestCrashFile
                };
            }

            if (ContainsAny(combined, "UnknownHostException", "ConnectException", "SocketTimeoutException", "SSLHandshakeException"))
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
                    Advice = "Часто вызывается несовместимостью шейдеров, устаревшим видеодрайвером или оверлеями (RivaTuner / Discord). Попробуй кнопку «Без шейдеров» ниже.",
                    CrashReportPath = latestCrashFile,
                    SuggestDisableShaders = true
                };
            }

            return new CrashDiagnosis
            {
                Title = "Minecraft завершился с ошибкой (код " + exitCode + ")",
                Advice = "Нажми «ZIP-отчёт» или «Диагностика» и отправь администратору — токены и имя пользователя Windows автоматически скрыты.",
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
            s = WindowsUserPathRegex.Replace(s, "$1[USER]");
            return s;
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

        public static string FindRecentCrashReport(string instanceDir)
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
                    return recent.FullName;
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
