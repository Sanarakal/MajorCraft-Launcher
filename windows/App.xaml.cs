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

        static App()
        {
            AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);
            AppContext.SetSwitch("Switch.System.Windows.Controls.Text.UseAdornerForTextboxSelectionRendering", false);
            AppContext.SetSwitch("Switch.System.Net.DontEnableSystemDefaultTlsVersions", false);
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            // .NET Framework 4.8: use OS Schannel SystemDefault (TLS 1.2/1.3) cleanly without breaking older Win10
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault; }
            catch { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
            ServicePointManager.DefaultConnectionLimit = 24;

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
                    if (!SystemIntegrationService.TryBringExistingWindowToFront("МайорКрафт — Лаунчер")
                        && !SystemIntegrationService.TryBringExistingWindowToFront("MajorCraft Launcher"))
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

                // 19: DXGI GPU classifier (strong discrete -> Ultra, mid discrete / modern APU -> Fast, older iGPU / <1.8GB -> Off for fast startup & spawn FPS)
                var rtx = GpuService.ClassifyAdapter("NVIDIA GeForce RTX 4060", 0x10DE, 8192, 8192, false);
                var gtx1050 = GpuService.ClassifyAdapter("NVIDIA GeForce GTX 1050", 0x10DE, 2048, 4096, false);
                var gt710 = GpuService.ClassifyAdapter("NVIDIA GeForce GT 710", 0x10DE, 1024, 4096, false);
                var uhd = GpuService.ClassifyAdapter("Intel(R) UHD Graphics 630", 0x8086, 128, 4096, false);
                var irisXe = GpuService.ClassifyAdapter("Intel(R) Iris(R) Xe Graphics", 0x8086, 128, 8192, false);
                var r780 = GpuService.ClassifyAdapter("AMD Radeon 780M Graphics", 0x1002, 512, 8192, false);
                var swGpu = GpuService.ClassifyAdapter("Microsoft Basic Render Driver", 0x1414, 0, 4096, true);
                if (!rtx.IsDiscrete || rtx.RecommendedPreset != GpuService.PresetUltra) return 19;
                if (!gtx1050.IsDiscrete || gtx1050.RecommendedPreset != GpuService.PresetFast) return 19;
                if (gt710.RecommendedPreset != GpuService.PresetOff) return 19;
                if (uhd.IsDiscrete || uhd.RecommendedPreset != GpuService.PresetOff) return 19;
                if (irisXe.RecommendedPreset != GpuService.PresetFast) return 19;
                if (r780.RecommendedPreset != GpuService.PresetFast) return 19;
                if (!swGpu.IsSoftware || swGpu.RecommendedPreset != GpuService.PresetOff) return 19;
                if (!GpuService.IsLowEndHardware(uhd, 8, 16384) || !GpuService.IsLowEndHardware(rtx, 4, 16384) || GpuService.IsLowEndHardware(rtx, 8, 16384)) return 19;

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

                // 29: Ensure options.txt always includes version:3955 (prevents MC 1.21.1 DataFixer NumberFormatException),
                // disables narrator onboarding/hotkey, applies Dark Glass resource pack, and migrates broken legacy options.txt
                string optsNewDir = Path.Combine(tempDir, "opts-new");
                Directory.CreateDirectory(Path.Combine(optsNewDir, "resourcepacks"));
                File.WriteAllBytes(Path.Combine(optsNewDir, "resourcepacks", "MajorCraft-RU.zip"), new byte[] { 0x50, 0x4B });
                MinecraftInstaller.EnsureDefaultOptions(optsNewDir);
                string newOptsText = File.ReadAllText(Path.Combine(optsNewDir, "options.txt"), LauncherConfig.Utf8NoBom);
                if (!newOptsText.StartsWith("version:3955", StringComparison.Ordinal)
                    || !newOptsText.Contains("lang:ru_ru")
                    || !newOptsText.Contains("onboardAccessibility:false")
                    || !newOptsText.Contains("narrator:0")
                    || !newOptsText.Contains("narratorHotkey:false")
                    || !newOptsText.Contains("joinedFirstServer:true")
                    || !newOptsText.Contains("file/MajorCraft-RU.zip")
                    || !newOptsText.Contains("key_key.voice_chat_group:key.keyboard.u")
                    || newOptsText.Contains("key_key.voice_chat_group:key.keyboard.j"))
                    return 29;
                string optsMigDir = Path.Combine(tempDir, "opts-mig");
                Directory.CreateDirectory(Path.Combine(optsMigDir, "resourcepacks"));
                File.WriteAllBytes(Path.Combine(optsMigDir, "resourcepacks", "MajorCraft-RU.zip"), new byte[] { 0x50, 0x4B });
                File.WriteAllText(Path.Combine(optsMigDir, "options.txt"), "lang:en_us\nonboardAccessibility:true\njoinedFirstServer:false\nresourcePacks:[\"vanilla\"]\nincompatibleResourcePacks:[\"file/MajorCraft-RU.zip\"]\nkey_key.voice_chat_group:key.keyboard.j\n", LauncherConfig.Utf8NoBom);
                MinecraftInstaller.EnsureDefaultOptions(optsMigDir);
                string migOptsText = File.ReadAllText(Path.Combine(optsMigDir, "options.txt"), LauncherConfig.Utf8NoBom);
                if (!migOptsText.StartsWith("version:3955", StringComparison.Ordinal)
                    || !migOptsText.Contains("lang:ru_ru")
                    || !migOptsText.Contains("onboardAccessibility:false")
                    || !migOptsText.Contains("joinedFirstServer:true")
                    || !migOptsText.Contains("file/MajorCraft-RU.zip")
                    || migOptsText.Contains("incompatibleResourcePacks:[\"file/MajorCraft-RU.zip\"]")
                    || !migOptsText.Contains("key_key.voice_chat_group:key.keyboard.u")
                    || migOptsText.Contains("key_key.voice_chat_group:key.keyboard.j"))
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

                // 32: Adaptive ZGC/G1GC selection for old vs modern PCs & custom JVM arg parser
                if (GameLauncher.ShouldUseZgc(j21, true, 4096, 4)) return 32;
                if (GameLauncher.ShouldUseZgc(j21, true, 3072, 8)) return 32;
                if (!GameLauncher.ShouldUseZgc(j21, true, 4096, 8)) return 32;
                var g1Args = GameLauncher.BuildGcArgs(j21, false);
                if (!g1Args.Contains("-XX:+UseG1GC") || !g1Args.Contains("-XX:MaxGCPauseMillis=30")) return 32;
                var customJvm = GameLauncher.ParseCustomJvmArgs("-XX:+AlwaysPreTouch \"-Dfoo=bar baz\" -Dtest=1");
                if (customJvm.Count != 3 || customJvm[1] != "-Dfoo=bar baz") return 32;

                // 33: RU / EN localization dictionary
                if (LocalizationService.T("ru", "NavHome") != "Главная" || LocalizationService.T("en", "NavHome") != "Home") return 33;
                if (LocalizationService.NormalizeLang("EN") != "en" || LocalizationService.NormalizeLang("unknown") != "ru") return 33;

                // 34: Sanitized GitHub Bug Report URL builder
                string bugUrl = MajorCraftLauncher.MainWindow.BuildBugReportUrl("2.3.3", "RTX 4060", 16384, "Crash at C:\\Users\\SecretUser\\log --accessToken tok123");
                if (!bugUrl.StartsWith("https://github.com/Sanarakal/MajorCraft-Launcher/issues/new?") || bugUrl.Contains("SecretUser") || bugUrl.Contains("tok123"))
                    return 34;

                // 35: Low-end PC client auto-tuning (renderDistance:8, Fast graphics, Sodium chunk_builder_threads:1, Blur off)
                string lowEndDir = Path.Combine(tempDir, "low-end");
                Directory.CreateDirectory(Path.Combine(lowEndDir, "config"));
                MinecraftInstaller.EnsureDefaultOptions(lowEndDir);
                File.WriteAllText(Path.Combine(lowEndDir, "config", "blur.json"), "{\"useBlur\": true}\n", LauncherConfig.Utf8NoBom);
                MinecraftInstaller.ApplyLowEndTuning(lowEndDir, 4);
                string lowOpts = File.ReadAllText(Path.Combine(lowEndDir, "options.txt"), LauncherConfig.Utf8NoBom);
                string lowSod = File.ReadAllText(Path.Combine(lowEndDir, "config", "sodium-options.json"), LauncherConfig.Utf8NoBom);
                string lowBlur = File.ReadAllText(Path.Combine(lowEndDir, "config", "blur.json"), LauncherConfig.Utf8NoBom);
                if (!lowOpts.Contains("renderDistance:8") || !lowOpts.Contains("graphicsMode:0") || !lowOpts.Contains("entityShadows:false")
                    || !lowSod.Contains("\"chunk_builder_threads\": 1") || !lowSod.Contains("\"leaves_quality\": \"FAST\"")
                    || !lowBlur.Contains("\"useBlur\": false"))
                    return 35;

                // 36: CrashAnalyzer must NOT misclassify ordinary Java crashes whose System Details mention "OpenGL: ..."
                var dNpeWithSysInfo = CrashAnalyzer.Analyze(1, "java.lang.NullPointerException: Cannot invoke method\n-- System Details --\nOpenGL: NVIDIA GeForce RTX 4060 OpenGL 3.2", null, 4096);
                if (dNpeWithSysInfo == null || dNpeWithSysInfo.SuggestDisableShaders)
                    return 36;

                // 37: OpenUrl scheme whitelist blocks file://, javascript:, and arbitrary executables
                if (!MajorCraftLauncher.MainWindow.IsSafeHttpUrl("https://world404.ru/cabinet")
                    || MajorCraftLauncher.MainWindow.IsSafeHttpUrl("file:///C:/Windows/System32/calc.exe")
                    || MajorCraftLauncher.MainWindow.IsSafeHttpUrl("javascript:alert(1)")
                    || MajorCraftLauncher.MainWindow.IsSafeHttpUrl("C:\\Windows\\notepad.exe"))
                    return 37;

                // 38: Updater path restrictions & HTTPS-only ResolveUrl
                string fakeUpdatesDir = Path.Combine(tempDir, "updates");
                if (!UpdaterService.IsSafeCleanupPath(Path.Combine(fakeUpdatesDir, "MajorCraft-2.3.5.exe"), fakeUpdatesDir)
                    || UpdaterService.IsSafeCleanupPath("C:\\Windows\\notepad.exe", fakeUpdatesDir)
                    || UpdaterService.IsSafeApplyTargetPath("C:\\Windows\\System32\\cmd.exe")
                    || UpdaterService.ResolveUrl("https://world404.ru", "http://world404.ru/downloads/MajorCraft.exe") != null
                    || UpdaterService.ResolveUrl("https://world404.ru", "https://world404.ru/downloads/MajorCraft.exe") == null)
                    return 38;

                // 39: Realms JWT token redaction & non-false-positive CrashAnalyzer on normal authlib/iris startup lines
                string jwtClean = CrashAnalyzer.SanitizeText("Failed to parse into SignedJWT: abcdef0123456789deadbeef");
                if (jwtClean.Contains("abcdef0123456789")) return 39;
                var dNormalAuthLog = CrashAnalyzer.Analyze(1, "[authlib-injector] Version: 1.2.8\n[INFO] Loaded net.irisshaders config\njava.lang.IllegalStateException: Custom error", null, 4096);
                if (dNormalAuthLog == null || dNormalAuthLog.Title.IndexOf("авторизации", StringComparison.OrdinalIgnoreCase) >= 0 || dNormalAuthLog.SuggestDisableShaders)
                    return 39;

                // 40: Deep-link trailing slash normalization & Win11 UserGpuPreferences preservation
                var reqSlash = SystemIntegrationService.ParseProtocolUri("majorcraft://play?profile=hitech/");
                if (reqSlash == null || reqSlash.Action != "play" || reqSlash.ProfileId != "hitech")
                    return 40;
                string mergedGpu = GpuService.MergeHighPerfGpuPreference("AutoHDREnable=1;SwapEffectUpgradeEnable=1;");
                if (!mergedGpu.Contains("AutoHDREnable=1") || !mergedGpu.Contains("GpuPreference=2;"))
                    return 40;

                // 41: RulesAllowWindows rejects arm64 natives on x64 Windows
                var armRule = new object[]
                {
                    new System.Collections.Generic.Dictionary<string, object>
                    {
                        { "action", "allow" },
                        { "os", new System.Collections.Generic.Dictionary<string, object> { { "name", "windows" }, { "arch", "arm64" } } }
                    }
                };
                if (MinecraftInstaller.RulesAllowWindows(armRule))
                    return 41;

                // 42: IsWindowsX64NativeJar inspects file name only (never fails for usernames containing "x86" or "arm64")
                if (!MinecraftInstaller.IsWindowsX64NativeJar(@"C:\Users\arm64_x86_player\AppData\Local\MajorCraft\libraries\lwjgl-natives-windows.jar")
                    || MinecraftInstaller.IsWindowsX64NativeJar(@"C:\libs\lwjgl-natives-windows-arm64.jar")
                    || MinecraftInstaller.IsWindowsX64NativeJar(@"C:\libs\lwjgl-natives-windows-x86.jar"))
                    return 42;

                // 43: IPv6 & IPv4 host/port parsing
                if (MinecraftInstaller.ExtractHostFromAddress("[2001:db8::1]:25565") != "2001:db8::1"
                    || MinecraftInstaller.ExtractHostFromAddress("world404.ru:25565") != "world404.ru"
                    || !ServerPingService.ParseHostAndPort("[::1]:25566", out string v6Host, out int v6Port)
                    || v6Host != "::1" || v6Port != 25566)
                    return 43;

                // 44: Empty Authenticode subject must never match as compatible
                var emptySig1 = new AuthenticodeInfo { IsValid = true, SignerSubject = "", SignerDisplayName = "" };
                var emptySig2 = new AuthenticodeInfo { IsValid = true, SignerSubject = "", SignerDisplayName = "" };
                if (UpdaterService.AreSignersCompatible(emptySig1, emptySig2))
                    return 44;

                // 45: CrashAnalyzer forward-slash Windows path masking, Bearer +/= masking, and System Details boundary reset
                string clean2 = CrashAnalyzer.SanitizeText("Path C:/Users/SecretSlash/mc Authorization: Bearer abc+def/ghi== --accessToken=eqtok999");
                if (clean2.Contains("SecretSlash") || clean2.Contains("abc+def/ghi==") || clean2.Contains("eqtok999"))
                    return 45;
                var dCrashSectionReset = CrashAnalyzer.Analyze(1,
                    "-- System Details --\nSomething\n---- Minecraft Crash Report ----\njava.lang.OutOfMemoryError: Java heap space",
                    null, 2048);
                if (dCrashSectionReset == null || dCrashSectionReset.Title.IndexOf("памяти", StringComparison.OrdinalIgnoreCase) < 0)
                    return 45;

                // 46: UserPreferences DataContractJsonSerializer [OnDeserializing] preserves true defaults on partial JSON
                var partialPrefs = LauncherConfig.ReadJsonBytes<UserPreferences>(LauncherConfig.Utf8NoBom.GetBytes("{}"));
                if (partialPrefs == null || !partialPrefs.AutoConnect || !partialPrefs.HideOnLaunch || !partialPrefs.MinimizeToTray
                    || !partialPrefs.UseZgc || !partialPrefs.HighPerfGpu || !partialPrefs.DiscordRpc)
                    return 46;

                // 47: Full RU/EN localization parity (every key present & non-empty in both dictionaries)
                if (!LocalizationService.ValidateCompleteness(out _))
                    return 47;

                // 48: Portal & Player 3D Passport URL builders
                if (LauncherConfig.BuildPortalUrl("https://world404.ru/", "/forum") != "https://world404.ru/forum"
                    || LauncherConfig.BuildPortalUrl("javascript:alert(1)", "/map/") != "https://world404.ru/map/"
                    || LauncherConfig.BuildPlayerPassportUrl("https://world404.ru", "Alex Player") != "https://world404.ru/player/Alex%20Player")
                    return 48;

                // 49: Modpack install/update status detector (NotInstalled -> UpToDate -> UpdateAvailable)
                var packProfile = new ServerProfile { Id = "hitech_test", PackVersion = "0.5.20", PackSha256 = "aaaa1111" };
                var st0 = testCfg.GetPackInstallStatus(packProfile);
                if (st0.State != PackInstallState.NotInstalled) return 49;
                string instDir = testCfg.GetInstanceDir(packProfile);
                LauncherConfig.WriteJson(Path.Combine(instDir, ".pack-state.json"), new PackInstanceState { PackVersion = "0.5.20", PackSha256 = "aaaa1111" });
                var st1 = testCfg.GetPackInstallStatus(packProfile);
                if (st1.State != PackInstallState.UpToDate) return 49;
                packProfile.PackVersion = "0.5.21";
                packProfile.PackSha256 = "bbbb2222";
                var st2 = testCfg.GetPackInstallStatus(packProfile);
                if (st2.State != PackInstallState.UpdateAvailable || st2.InstalledVersion != "0.5.20" || st2.LatestVersion != "0.5.21") return 49;

                // 50: Window size validator rejects out-of-range / non-numeric input
                if (!LauncherConfig.TryValidateWindowSize("1280", "720", out int vw, out int vh) || vw != 1280 || vh != 720
                    || LauncherConfig.TryValidateWindowSize("400", "720", out _, out _)
                    || LauncherConfig.TryValidateWindowSize("abc", "720", out _, out _)
                    || LauncherConfig.TryValidateWindowSize("1280", "99999", out _, out _))
                    return 50;

                // 51: Bilingual GPU preset names (RU + EN)
                if (!GpuService.GetPresetDisplayName(GpuService.PresetOff, rtx, "en").Contains("No Shaders")
                    || !GpuService.GetPresetDisplayName(GpuService.PresetAuto, rtx, "en").StartsWith("Auto (")
                    || GpuService.GetPresetShortName(GpuService.PresetOff, "en") != "No Shaders")
                    return 51;

                // 52: Verify unused legacy image assets are NOT bloated into compiled WPF .g.resources
                using (var resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("MajorCraft.g.resources"))
                {
                    if (resStream != null)
                    {
                        using (var rr = new System.Resources.ResourceReader(resStream))
                        {
                            var enumerator = rr.GetEnumerator();
                            while (enumerator.MoveNext())
                            {
                                string key = (enumerator.Key as string ?? "").ToLowerInvariant();
                                if (key.Contains("hero-bg.jpg") || key.Contains("portal-squad.jpg") || key.Contains("majorcraft.ico"))
                                    return 52;
                            }
                        }
                    }
                }

                // 53: SeasonService calendar window & live server override
                if (!SeasonService.IsWinterSeasonActive(new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc), null)
                    || SeasonService.IsWinterSeasonActive(new DateTime(2027, 2, 10, 12, 0, 0, DateTimeKind.Utc), null)
                    || !SeasonService.IsWinterSeasonActive(new DateTime(2027, 7, 1, 12, 0, 0, DateTimeKind.Utc), true)
                    || SeasonService.IsWinterSeasonActive(new DateTime(2026, 12, 31, 20, 0, 0, DateTimeKind.Utc), false))
                    return 53;

                // 54: UserPreferences defaults WinterTheme=true even when deserializing legacy JSON without winterTheme key
                var legacyWinterPrefs = LauncherConfig.ReadJsonBytes<UserPreferences>(System.Text.Encoding.UTF8.GetBytes("{\"ramMb\":4096,\"language\":\"ru\"}"));
                if (legacyWinterPrefs == null || !legacyWinterPrefs.WinterTheme)
                    return 54;

                // 55: Bilingual Winter 2027 localization strings (RU + EN)
                if (!LocalizationService.T("ru", "WinterBannerTitle").Contains("2027")
                    || !LocalizationService.T("en", "WinterBannerTitle").Contains("2027")
                    || !SeasonService.FormatBannerSubtitle("en", new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc)).Contains("2027"))
                    return 55;

                // 56: Strict HTTPS trusted-origin allowlist rejects plaintext HTTP, spoofing subdomains, and credentials in URI
                if (!LauncherConfig.IsTrustedOriginUrl("https://world404.ru/api/authlib-injector", false)
                    || !LauncherConfig.IsTrustedOriginUrl("https://github.com/Sanarakal/MajorCraft-Launcher", true)
                    || LauncherConfig.IsTrustedOriginUrl("https://github.com/Sanarakal/MajorCraft-Launcher", false)
                    || LauncherConfig.IsTrustedOriginUrl("http://world404.ru/api/authlib-injector", false)
                    || LauncherConfig.IsTrustedOriginUrl("https://world404.ru.evil.example/a", true)
                    || LauncherConfig.IsTrustedOriginUrl("https://user:pass@world404.ru/a", true))
                    return 56;

                // 57: UpdaterService.ResolveUrl blocks arbitrary third-party HTTPS domains and protocol-relative paths
                if (UpdaterService.ResolveUrl("https://world404.ru", "/downloads/MajorCraft-2.5.1.exe") != "https://world404.ru/downloads/MajorCraft-2.5.1.exe"
                    || UpdaterService.ResolveUrl("https://world404.ru", "https://evil.example/MajorCraft.exe") != null
                    || UpdaterService.ResolveUrl("https://world404.ru", "//evil.example/MajorCraft.exe") != null
                    || UpdaterService.ResolveUrl("http://world404.ru", "/downloads/MajorCraft.exe") != null)
                    return 57;

                // 58: UpdaterService.AreSignersCompatible rejects unrelated SignPath Foundation projects
                var sigMine = new AuthenticodeInfo { IsValid = true, SignerSubject = "CN=MajorCraft Launcher, O=SignPath Foundation", SignerDisplayName = "MajorCraft Launcher" };
                var sigOther = new AuthenticodeInfo { IsValid = true, SignerSubject = "CN=Other OSS Project, O=SignPath Foundation", SignerDisplayName = "Other OSS Project" };
                if (UpdaterService.AreSignersCompatible(sigMine, sigOther)
                    || !UpdaterService.AreSignersCompatible(sigMine, new AuthenticodeInfo { IsValid = true, SignerSubject = sigMine.SignerSubject, SignerDisplayName = sigMine.SignerDisplayName }))
                    return 58;

                // 59: MinecraftInstaller strict version/hash/mainClass/ExtraJvmArgs allowlist guards
                if (!MinecraftInstaller.IsSafeVersionToken("1.21.1")
                    || MinecraftInstaller.IsSafeVersionToken("../evil")
                    || MinecraftInstaller.IsSafeVersionToken("1.21\\..\\x")
                    || !MinecraftInstaller.IsSafeHexHash("0123456789abcdef0123456789abcdef01234567", 40)
                    || MinecraftInstaller.IsSafeHexHash("../0123456789abcdef0123456789abcdef01234", 40)
                    || !MinecraftInstaller.IsSafeMainClass("net.fabricmc.loader.impl.launch.knot.KnotClient")
                    || MinecraftInstaller.IsSafeMainClass("-javaagent:evil.jar")
                    || !MinecraftInstaller.IsSafeFabricExtraJvmArg("-DFabricMcEmu=net.minecraft.client.main.Main")
                    || MinecraftInstaller.IsSafeFabricExtraJvmArg("-javaagent:C:\\evil.jar")
                    || MinecraftInstaller.IsSafeFabricExtraJvmArg("-XX:OnOutOfMemoryError=calc.exe"))
                    return 59;

                // 60: GameLauncher strips control chars (\0/\r/\n/\v) and safely quotes \r/\v
                if (GameLauncher.SanitizeLaunchArg("world404.ru\r\n-javaagent:x\0") != "world404.ru-javaagent:x"
                    || GameLauncher.SanitizeLaunchArg(null) != ""
                    || GameLauncher.QuoteArgument("a\rb") != "\"a\rb\""
                    || GameLauncher.QuoteArgument("a\vb") != "\"a\vb\"")
                    return 60;

                // 61: SafeCombineUnderRoot blocks path traversal on cache & version directories
                bool blockedTraversal = false;
                try { LauncherConfig.SafeCombineUnderRoot(tempDir, "..\\escape.jar"); }
                catch (Exception) { blockedTraversal = true; }
                if (!blockedTraversal) return 61;

                // 62: ReadStreamWithCap enforces strict byte limit (zip-bomb / OOM guard)
                using (var okStream = new MemoryStream(new byte[128]))
                {
                    if (MinecraftInstaller.ReadStreamWithCap(okStream, 256, "self-test").Length != 128)
                        return 62;
                }
                bool blockedOverflow = false;
                using (var bigStream = new MemoryStream(new byte[300]))
                {
                    try { MinecraftInstaller.ReadStreamWithCap(bigStream, 256, "self-test-overflow"); }
                    catch (InvalidDataException) { blockedOverflow = true; }
                }
                if (!blockedOverflow) return 62;

                // 63: Named Pipe IPC server enforces bounded read timeout
                int ipcTimeout = SystemIntegrationService.IpcReadTimeoutMs;
                if (ipcTimeout < 500 || ipcTimeout > 5000)
                    return 63;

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
