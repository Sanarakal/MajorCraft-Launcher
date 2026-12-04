using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace MajorCraftLauncher.Core
{
    public sealed class CrashDiagnosis
    {
        public string Title { get; set; }
        public string Advice { get; set; }
        public string CrashReportPath { get; set; }
    }

    public static class CrashAnalyzer
    {
        private static readonly Regex TokenArgRegex = new Regex(@"(--accessToken\s+)(""[^""]+""|\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex BearerRegex = new Regex(@"(Bearer\s+)[A-Za-z0-9._\-]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex JsonSecretRegex = new Regex(@"(""(?:accessToken|password|protectedAccessToken)""\s*:\s*"")[^""]*("")", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static CrashDiagnosis Analyze(int exitCode, string consoleLog, string instanceDir, int allocatedRamMb)
        {
            string combined = consoleLog ?? "";
            string latestCrashFile = FindRecentCrashReport(instanceDir);
            if (!string.IsNullOrEmpty(latestCrashFile))
            {
                try
                {
                    string crashText = File.ReadAllText(latestCrashFile);
                    if (crashText.Length > 12000) crashText = crashText.Substring(0, 12000);
                    combined = combined + "\n" + crashText;
                }
                catch { }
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

            if (ContainsAny(combined, "GLFW error", "WGL:", "OpenGL", "Pixel format not accelerated", "ig75icd", "atio6axx", "nvoglv64", "iris.shaderpack"))
            {
                return new CrashDiagnosis
                {
                    Title = "Ошибка видеодрайвера OpenGL / шейдеров",
                    Advice = "Обнови драйвер видеокарты (NVIDIA / AMD / Intel). Если проблема возникла после включения шейдеров Iris — отключи их клавишей K или очисти shaderpacks в папке игры.",
                    CrashReportPath = latestCrashFile
                };
            }

            if (ContainsAny(combined, "ModResolutionException", "Incompatible mods found", "MixinApplyError", "MixinTransformerError"))
            {
                return new CrashDiagnosis
                {
                    Title = "Конфликт версий модов",
                    Advice = "Проверь папку mods — возможно, туда добавлен несовместимый мод. Нажми «Обновить каталог» во вкладке «Сборка и моды» и запусти игру снова.",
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

            if (exitCode == -1073740791 || exitCode == -1073741819)
            {
                return new CrashDiagnosis
                {
                    Title = "Аварийное завершение графики / памяти (код " + exitCode + ")",
                    Advice = "Часто вызывается старым видеодрайвером или оверлеями (RivaTuner, Discord/GeForce Overlay). Попробуй отключить оверлеи и обновить драйвер GPU.",
                    CrashReportPath = latestCrashFile
                };
            }

            return new CrashDiagnosis
            {
                Title = "Minecraft завершился с ошибкой (код " + exitCode + ")",
                Advice = "Открой вкладку «Консоль» или нажми «Скопировать диагностику» и отправь отчёт администратору сервера — секретные токены автоматически скрыты.",
                CrashReportPath = latestCrashFile
            };
        }

        public static string SanitizeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = TokenArgRegex.Replace(text, "$1[REDACTED]");
            s = BearerRegex.Replace(s, "$1[REDACTED]");
            s = JsonSecretRegex.Replace(s, "$1[REDACTED]$2");
            return s;
        }

        private static string FindRecentCrashReport(string instanceDir)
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
                if (recent != null && (DateTime.UtcNow - recent.LastWriteTimeUtc) < TimeSpan.FromMinutes(3))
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
