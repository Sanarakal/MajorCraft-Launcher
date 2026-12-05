using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using MajorCraftLauncher.Core;

namespace MajorCraftLauncher
{
    public partial class App : Application
    {
        private Mutex singleInstanceMutex;
        private FileLogger appLogger;

        protected override void OnStartup(StartupEventArgs e)
        {
            // .NET Framework 4.8: use OS Schannel SystemDefault (TLS 1.2/1.3) cleanly without breaking older Win10
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault; }
            catch { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
            ServicePointManager.DefaultConnectionLimit = 16;

            // 1. Headless self-test suite for CI & automated release gates
            if (e.Args != null && e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                int code = RunSelfTests();
                Shutdown(code);
                return;
            }

            // 2. Self-updater helper flags BEFORE single-instance mutex
            if (UpdaterService.TryHandleUpdaterCliArgs(e.Args))
            {
                Shutdown(0);
                return;
            }

            var protocolRequest = SystemIntegrationService.ParseProtocolArgs(e.Args);
            string updateFailedMsg = UpdaterService.ExtractUpdateFailedMessage(e.Args);

            bool createdNew;
            singleInstanceMutex = new Mutex(true, @"Local\MajorCraftLauncher_v2", out createdNew);
            if (!createdNew)
            {
                // Forward majorcraft:// deep-link to existing window via user-scoped Named Pipe IPC!
                if (!SystemIntegrationService.TrySendToRunningInstance(protocolRequest))
                {
                    if (!SystemIntegrationService.TryBringExistingWindowToFront("МайорКрафт — Лаунчер"))
                    {
                        MessageBox.Show("Лаунчер МайорКрафт уже запущен.", "МайорКрафт", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
                Shutdown(0);
                return;
            }

            var bootstrapCfg = new LauncherConfig();
            appLogger = new FileLogger(bootstrapCfg.LogsDir);

            DispatcherUnhandledException += (s, ex) =>
            {
                appLogger?.WriteException("DispatcherUnhandledException", ex.Exception);
                MessageBox.Show("Непредвиденная ошибка лаунчера:\n" + ex.Exception.Message, "МайорКрафт", MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
            {
                appLogger?.WriteException("AppDomainUnhandledException", ex.ExceptionObject as Exception);
            };
            TaskScheduler.UnobservedTaskException += (s, ex) =>
            {
                appLogger?.WriteException("UnobservedTaskException", ex.Exception);
                ex.SetObserved();
            };

            base.OnStartup(e);
            var main = new MainWindow(bootstrapCfg, appLogger, protocolRequest, updateFailedMsg);
            MainWindow = main;
            main.Show();
        }

        private static int RunSelfTests()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "mc-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);

                // 11-12: SemVer parsing & comparison
                if (!UpdaterService.TryParseSemVer("v2.2.0-beta.1", out Version v1) || v1 != new Version(2, 2, 0))
                    return 11;
                if (!UpdaterService.TryParseSemVer("2.3.1", out Version v2) || !(v2 > v1))
                    return 12;

                // 13-14: Protocol parsing & security whitelist
                var req = SystemIntegrationService.ParseProtocolArgs(new[] { "majorcraft://play?profile=hitech" });
                if (req == null || req.Action != "play" || req.ProfileId != "hitech")
                    return 13;
                var badReq = SystemIntegrationService.ParseProtocolUri("majorcraft://exec_evil?profile=../../cmd");
                if (badReq == null || badReq.Action != "open" || badReq.ProfileId != null)
                    return 14;

                // 15: Zip Slip canonical path guard
                bool blocked = false;
                try { LauncherConfig.SafeCombineUnderRoot(tempDir, "../../Windows/evil.dll"); }
                catch (InvalidDataException) { blocked = true; }
                if (!blocked) return 15;
                string safePath = LauncherConfig.SafeCombineUnderRoot(tempDir, "config/iris.properties");
                if (!safePath.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase)) return 15;

                // 16-17: Java version / arch / OpenJ9 / Java 25 ZGenerational matrix
                var j21 = RuntimeManager.ParseJavaVersionOutput("javaw.exe", "openjdk version \"21.0.13\"\nOpenJDK 64-Bit Server VM Temurin-21.0.13");
                var j25 = RuntimeManager.ParseJavaVersionOutput("javaw.exe", "openjdk version \"25.0.1\"\nOpenJDK 64-Bit Server VM");
                var j32 = RuntimeManager.ParseJavaVersionOutput("javaw.exe", "java version \"21.0.2\"\nJava HotSpot(TM) Client VM");
                var j9 = RuntimeManager.ParseJavaVersionOutput("javaw.exe", "openjdk version \"21.0.2\"\nEclipse OpenJ9 64-Bit VM");
                if (j21 == null || !j21.Is64Bit || !j21.SupportsExplicitZGenerational) return 16;
                if (j25 == null || !j25.SupportsZgc || j25.SupportsExplicitZGenerational) return 16;
                if (j32 == null || j32.Is64Bit) return 16;
                if (j9 == null || j9.IsHotSpot) return 16;

                var gc21 = GameLauncher.BuildGcArgs(j21, true);
                var gc25 = GameLauncher.BuildGcArgs(j25, true);
                if (!gc21.Contains("-XX:+ZGenerational") || gc25.Contains("-XX:+ZGenerational") || !gc25.Contains("-XX:+UseZGC"))
                    return 17;

                // 18: Dual-Mirror URL builder
                var modUrls = MinecraftInstaller.BuildDualMirrorUrls("mods/sodium-fabric-0.6.13+mc1.21.1.jar", new[] { "https://cdn.modrinth.com/x.jar" }, "https://world404.ru");
                var shdUrls = MinecraftInstaller.BuildDualMirrorUrls("shaderpacks/ComplementaryReimagined_r5.10.1.zip", new[] { "https://cdn.modrinth.com/s.zip" }, "https://world404.ru");
                if (modUrls.Count != 2 || !modUrls[1].Contains("/downloads/mods/sodium-fabric-0.6.13%2Bmc1.21.1.jar")) return 18;
                if (shdUrls.Count != 2 || !shdUrls[1].EndsWith("/downloads/shaderpacks/ComplementaryReimagined_r5.10.1.zip")) return 18;

                // 19: DXGI GPU classifier
                var rtx = GpuService.ClassifyAdapter("NVIDIA GeForce RTX 4060", 0x10DE, 8192, 8192, false);
                var uhd = GpuService.ClassifyAdapter("Intel(R) UHD Graphics 630", 0x8086, 128, 4096, false);
                var r780 = GpuService.ClassifyAdapter("AMD Radeon 780M Graphics", 0x1002, 512, 8192, false);
                if (!rtx.IsDiscrete || rtx.RecommendedPreset != GpuService.PresetUltra) return 19;
                if (uhd.IsDiscrete || uhd.RecommendedPreset != GpuService.PresetOff) return 19;
                if (r780.RecommendedPreset != GpuService.PresetFast) return 19;

                // 20: RAM safety zones
                if (LauncherConfig.EvaluateRamZone(4096, 16384) != "optimal") return 20;
                if (LauncherConfig.EvaluateRamZone(7168, 8192) != "danger") return 20;

                // 21: Non-destructive servers.dat NBT merge
                string sdat = Path.Combine(tempDir, "servers.dat");
                MinecraftInstaller.EnsureServerEntryInServersDat(sdat, "Custom Server", "play.other.example:25565");
                MinecraftInstaller.EnsureServerEntryInServersDat(sdat, "MajorCraft", "world404.ru:25565");
                string mergedRaw = Encoding.UTF8.GetString(File.ReadAllBytes(sdat));
                if (!mergedRaw.Contains("play.other.example:25565") || !mergedRaw.Contains("world404.ru:25565"))
                    return 21;

                // 22-25: CrashAnalyzer & Privacy Sanitizer
                var dOom = CrashAnalyzer.Analyze(1, "java.lang.OutOfMemoryError: Java heap space", null, 2048);
                if (dOom == null || dOom.Title.IndexOf("памяти", StringComparison.OrdinalIgnoreCase) < 0) return 22;
                var dZgc = CrashAnalyzer.Analyze(1, "Unrecognized VM option 'ZGenerational'", null, 4096);
                if (dZgc == null || !dZgc.SuggestG1Gc) return 23;
                var dEarly = CrashAnalyzer.Analyze(-1, "crash", null, 4096, earlyCrash: true);
                if (dEarly == null || !dEarly.SuggestDisableShaders) return 24;

                string sanitized = CrashAnalyzer.SanitizeText("--accessToken secret_abc123 Bearer tok_999 vg_session=cook_55 \"clientToken\":\"ct_11\" \"password\":\"qwerty\" C:\\Users\\SecretName\\AppData");
                if (sanitized.Contains("secret_abc123") || sanitized.Contains("tok_999") || sanitized.Contains("cook_55")
                    || sanitized.Contains("ct_11") || sanitized.Contains("qwerty") || sanitized.Contains("SecretName"))
                    return 25;

                // 26: SignPath certificate renewal compatibility
                var s1 = new AuthenticodeInfo { IsValid = true, SignerSubject = "CN=SignPath Foundation, O=SignPath Foundation", SignerDisplayName = "SignPath Foundation" };
                var s2 = new AuthenticodeInfo { IsValid = true, SignerSubject = "CN=SignPath Foundation, O=SignPath Foundation, C=AT", SignerDisplayName = "SignPath Foundation" };
                if (!UpdaterService.AreSignersCompatible(s1, s2)) return 26;

                // 27: Multi-account DPAPI roundtrip
                var testCfg = new LauncherConfig(Path.Combine(tempDir, "cfg"));
                testCfg.SaveSession(new ActiveAccount { Username = "Alice", Uuid = "11111111111111111111111111111111", AccessToken = "tokA", AuthServerUrl = "https://world404.ru/api/authlib-injector" });
                testCfg.SaveSession(new ActiveAccount { Username = "Bob", Uuid = "22222222222222222222222222222222", AccessToken = "tokB", AuthServerUrl = "https://world404.ru/api/authlib-injector" });
                var allAccs = testCfg.LoadAllAccounts(out string activeUuid);
                if (allAccs.Count != 2 || activeUuid != "22222222222222222222222222222222") return 27;

                // 28: Ensure no third-party authlib-injector.jar binary is embedded in the executable (SignPath OSS compliance)
                string[] resources = Assembly.GetExecutingAssembly().GetManifestResourceNames();
                if (resources.Any(r => r.IndexOf("authlib-injector", StringComparison.OrdinalIgnoreCase) >= 0))
                    return 28;

                // 29: Ensure voice_chat_group does not collide with Squad HQ key (J) and migrates old options.txt to U
                string optsNewDir = Path.Combine(tempDir, "opts-new");
                Directory.CreateDirectory(optsNewDir);
                MinecraftInstaller.EnsureDefaultOptions(optsNewDir);
                string newOptsText = File.ReadAllText(Path.Combine(optsNewDir, "options.txt"), LauncherConfig.Utf8NoBom);
                if (!newOptsText.Contains("key_key.voice_chat_group:key.keyboard.u") || newOptsText.Contains("key_key.voice_chat_group:key.keyboard.j"))
                    return 29;
                string optsMigDir = Path.Combine(tempDir, "opts-mig");
                Directory.CreateDirectory(optsMigDir);
                File.WriteAllText(Path.Combine(optsMigDir, "options.txt"), "lang:ru_ru\nkey_key.voice_chat_group:key.keyboard.j\n", LauncherConfig.Utf8NoBom);
                MinecraftInstaller.EnsureDefaultOptions(optsMigDir);
                string migOptsText = File.ReadAllText(Path.Combine(optsMigDir, "options.txt"), LauncherConfig.Utf8NoBom);
                if (!migOptsText.Contains("key_key.voice_chat_group:key.keyboard.u") || migOptsText.Contains("key_key.voice_chat_group:key.keyboard.j"))
                    return 29;

                // 30: Fast ModVerifyCache hit, persistence, and invalidation on file change
                string vcFile = Path.Combine(tempDir, "dummy-mod.jar");
                string vcJson = Path.Combine(tempDir, ".verify-cache.json");
                File.WriteAllText(vcFile, "mod-v1", LauncherConfig.Utf8NoBom);
                var vc = new MinecraftInstaller.ModVerifyCache();
                vc.Record("mods/dummy-mod.jar", vcFile, "hash512_v1", "hash1_v1");
                vc.Save(vcJson);
                var vcReloaded = MinecraftInstaller.ModVerifyCache.Load(vcJson);
                if (!vcReloaded.IsMatch("mods/dummy-mod.jar", vcFile, "hash512_v1", "hash1_v1")) return 30;
                if (vcReloaded.IsMatch("mods/dummy-mod.jar", vcFile, "hash512_v2", "hash1_v2")) return 30;
                File.WriteAllText(vcFile, "mod-v1-modified", LauncherConfig.Utf8NoBom);
                if (vcReloaded.IsMatch("mods/dummy-mod.jar", vcFile, "hash512_v1", "hash1_v1")) return 30;

                // 31: Smart Sticky Mirror URL ordering
                var stickyOff = MinecraftInstaller.OrderUrlsWithStickyMirror(modUrls, false, "https://world404.ru");
                var stickyOn = MinecraftInstaller.OrderUrlsWithStickyMirror(modUrls, true, "https://world404.ru");
                if (!stickyOff[0].StartsWith("https://cdn.modrinth.com")) return 31;
                if (!stickyOn[0].StartsWith("https://world404.ru/downloads/mods/")) return 31;

                // 32: Enhanced G1GC flags & custom JVM arg parser
                var g1Args = GameLauncher.BuildGcArgs(j21, false);
                if (!g1Args.Contains("-XX:+UseG1GC") || !g1Args.Contains("-XX:MaxGCPauseMillis=30")) return 32;
                var customJvm = GameLauncher.ParseCustomJvmArgs("-XX:+AlwaysPreTouch \"-Dfoo=bar baz\" -Dtest=1");
                if (customJvm.Count != 3 || customJvm[1] != "-Dfoo=bar baz") return 32;

                // 33: RU / EN localization dictionary
                if (LocalizationService.T("ru", "NavHome") != "Главная" || LocalizationService.T("en", "NavHome") != "Home") return 33;
                if (LocalizationService.NormalizeLang("EN") != "en" || LocalizationService.NormalizeLang("unknown") != "ru") return 33;

                // 34: Sanitized GitHub Bug Report URL builder
                string bugUrl = MajorCraftLauncher.MainWindow.BuildBugReportUrl("2.3.0", "RTX 4060", 16384, "Crash at C:\\Users\\SecretUser\\log --accessToken tok123");
                if (!bugUrl.StartsWith("https://github.com/Sanarakal/MajorCraft-Launcher/issues/new?") || bugUrl.Contains("SecretUser") || bugUrl.Contains("tok123"))
                    return 34;

                return 0;
            }
            catch
            {
                return 99;
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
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
