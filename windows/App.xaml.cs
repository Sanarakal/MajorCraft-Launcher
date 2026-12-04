using System;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows;
using MajorCraftLauncher.Core;

namespace MajorCraftLauncher
{
    public partial class App : Application
    {
        private Mutex singleInstanceMutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            ServicePointManager.DefaultConnectionLimit = 16;

            // 1. Handle headless self-test mode for CI and automated verification
            if (e.Args != null && e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                int code = RunSelfTests();
                Shutdown(code);
                return;
            }

            // 2. Handle self-updater helper flags BEFORE single-instance mutex
            if (UpdaterService.TryHandleUpdaterCliArgs(e.Args))
            {
                Shutdown(0);
                return;
            }

            var protocolRequest = SystemIntegrationService.ParseProtocolArgs(e.Args);

            bool createdNew;
            singleInstanceMutex = new Mutex(true, @"Local\MajorCraftLauncher_v2", out createdNew);
            if (!createdNew)
            {
                if (!SystemIntegrationService.TryBringExistingWindowToFront("МайорКрафт — Лаунчер"))
                {
                    MessageBox.Show("Лаунчер МайорКрафт уже запущен.", "МайорКрафт", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                Shutdown(0);
                return;
            }

            DispatcherUnhandledException += (s, ex) =>
            {
                MessageBox.Show("Непредвиденная ошибка лаунчера:\n" + ex.Exception.Message, "МайорКрафт", MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };

            base.OnStartup(e);
            var main = new MainWindow(protocolRequest);
            MainWindow = main;
            main.Show();
        }

        private static int RunSelfTests()
        {
            try
            {
                // SemVer parsing
                if (!UpdaterService.TryParseSemVer("v2.1.0-beta.1", out Version v1) || v1 != new Version(2, 1, 0))
                    return 11;
                if (!UpdaterService.TryParseSemVer("2.2.3", out Version v2) || !(v2 > v1))
                    return 12;

                // Protocol parsing
                var req = SystemIntegrationService.ParseProtocolArgs(new[] { "majorcraft://play?profile=hitech" });
                if (req == null || req.Action != "play" || req.ProfileId != "hitech")
                    return 13;

                // Crash analyzer & token sanitization
                var diag = CrashAnalyzer.Analyze(1, "java.lang.OutOfMemoryError: Java heap space", null, 2048);
                if (diag == null || diag.Title.IndexOf("памяти", StringComparison.OrdinalIgnoreCase) < 0)
                    return 14;
                string sanitized = CrashAnalyzer.SanitizeText("--accessToken secret_abc123 Bearer tok_999 \"password\":\"qwerty\"");
                if (sanitized.Contains("secret_abc123") || sanitized.Contains("tok_999") || sanitized.Contains("qwerty"))
                    return 15;

                // Ensure no third-party authlib-injector.jar binary is embedded in the executable (SignPath OSS compliance)
                string[] resources = Assembly.GetExecutingAssembly().GetManifestResourceNames();
                if (resources.Any(r => r.IndexOf("authlib-injector", StringComparison.OrdinalIgnoreCase) >= 0))
                    return 16;

                return 0;
            }
            catch
            {
                return 99;
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { singleInstanceMutex?.ReleaseMutex(); } catch { }
            try { singleInstanceMutex?.Dispose(); } catch { }
            base.OnExit(e);
        }
    }
}
