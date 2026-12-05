using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;

namespace MajorCraftLauncher.Core
{
    public sealed class GameLauncher
    {
        private readonly LauncherConfig config;

        public GameLauncher(LauncherConfig config)
        {
            this.config = config;
        }

        public static List<string> BuildGcArgs(JavaInstallation java, bool preferZgc)
        {
            var gc = new List<string>();
            if (preferZgc && java != null && java.SupportsZgc)
            {
                gc.Add("-XX:+UseZGC");
                if (java.SupportsExplicitZGenerational)
                    gc.Add("-XX:+ZGenerational");
            }
            else if (java == null || java.IsHotSpot)
            {
                gc.Add("-XX:+UseG1GC");
                gc.Add("-XX:MaxGCPauseMillis=30");
                gc.Add("-XX:G1NewSizePercent=20");
                gc.Add("-XX:G1ReservePercent=20");
            }
            return gc;
        }

        public static List<string> ParseCustomJvmArgs(string raw)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return result;
            var current = new StringBuilder();
            bool inQuotes = false;
            foreach (char c in raw)
            {
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }
                if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (current.Length > 0)
                    {
                        result.Add(current.ToString());
                        current.Clear();
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            if (current.Length > 0) result.Add(current.ToString());
            return result;
        }

        public Process StartMinecraft(
            JavaInstallation java,
            string authlibInjectorJar,
            PreparedGameContext ctx,
            ServerProfile profile,
            ActiveAccount account,
            GpuAdapterInfo gpu,
            Action<string> onLogLine,
            Action<int> onExited)
        {
            if (account == null)
                throw new InvalidOperationException("Сначала войди в аккаунт МайорКрафт.");
            if (java == null || string.IsNullOrWhiteSpace(java.JavawPath))
                throw new InvalidOperationException("Не найдена подходящая Java 21 x64.");

            // Route javaw.exe to discrete GPU on hybrid laptops (Optimus / AMD Switchable)
            if (config.Preferences.HighPerfGpu && gpu != null && gpu.IsDiscrete)
            {
                GpuService.EnsureHighPerformanceGpuPreference(java.JavawPath, onLogLine);
            }

            int ramMb = config.GetEffectiveRamMb();
            int minRamMb = Math.Min(ramMb, 1024);
            string authUrl = config.GetAuthlibUrl(profile);
            string serverAddress = config.GetEffectiveServerAddress(profile);
            string serverDisplayName = "\u00a76\u00a7lМайорКрафт \u00a78\u00b7 \u00a7f" + (profile?.Name ?? "Лёгкий HiTech");

            var args = new List<string>();
            // JVM memory & GC (adaptive to Java 21-22 vs Java 23+ vs OpenJ9)
            args.Add("-Xms" + minRamMb + "M");
            args.Add("-Xmx" + ramMb + "M");
            args.AddRange(BuildGcArgs(java, config.Preferences.UseZgc));
            if (java.IsHotSpot)
                args.Add("-XX:+UnlockExperimentalVMOptions");
            args.Add("-Dfile.encoding=UTF-8");
            args.Add("-Dstdout.encoding=UTF-8");
            args.Add("-Dstderr.encoding=UTF-8");

            // Pass active server address to MajorCraftUiMod (title screen quick-play button)
            if (!string.IsNullOrWhiteSpace(serverAddress))
                args.Add("-Dmajorcraft.server=" + serverAddress);
            args.Add("-Dmajorcraft.serverName=" + serverDisplayName);

            // Authlib-Injector agent for unified MajorCraft accounts & skins
            args.Add("-javaagent:" + authlibInjectorJar + "=" + authUrl);
            args.Add("-Dauthlibinjector.side=client");

            // Natives & launcher brand
            args.Add("-Djava.library.path=" + ctx.NativesDir);
            args.Add("-Djna.tmpdir=" + ctx.NativesDir);
            args.Add("-Dorg.lwjgl.system.SharedLibraryExtractPath=" + ctx.NativesDir);
            args.Add("-Dio.netty.native.workdir=" + ctx.NativesDir);
            args.Add("-Dminecraft.launcher.brand=MajorCraft");
            args.Add("-Dminecraft.launcher.version=" + UpdaterService.GetCurrentVersionString());

            // Fabric JVM flags
            foreach (string extra in ctx.ExtraJvmArgs)
            {
                if (!args.Contains(extra))
                    args.Add(extra);
            }

            // User-configured custom JVM flags (advanced settings)
            foreach (string custom in ParseCustomJvmArgs(config.Preferences?.CustomJvmArgs))
            {
                if (!args.Contains(custom))
                    args.Add(custom);
            }

            // Classpath
            args.Add("-cp");
            args.Add(string.Join(";", ctx.ClasspathJars));

            // Main class
            args.Add(ctx.MainClass);

            // Game arguments
            args.Add("--username");
            args.Add(account.Username);
            args.Add("--version");
            args.Add("MajorCraft-" + ctx.MinecraftVersion);
            args.Add("--gameDir");
            args.Add(ctx.InstanceDir);
            args.Add("--assetsDir");
            args.Add(config.AssetsDir);
            args.Add("--assetIndex");
            args.Add(ctx.AssetIndexId);
            args.Add("--uuid");
            args.Add(account.Uuid.Replace("-", ""));
            args.Add("--accessToken");
            args.Add(account.AccessToken);
            args.Add("--userType");
            args.Add("mojang");
            args.Add("--versionType");
            args.Add("МайорКрафт");

            if (config.Preferences.Fullscreen)
            {
                args.Add("--fullscreen");
            }
            else
            {
                args.Add("--width");
                args.Add(Math.Max(854, config.Preferences.WindowWidth).ToString());
                args.Add("--height");
                args.Add(Math.Max(480, config.Preferences.WindowHeight).ToString());
            }

            if (config.Preferences.AutoConnect && !string.IsNullOrWhiteSpace(serverAddress))
            {
                args.Add("--quickPlayMultiplayer");
                args.Add(serverAddress);
            }

            string commandLine = string.Join(" ", args.Select(QuoteArgument));
            var psi = new ProcessStartInfo(java.JavawPath, commandLine)
            {
                WorkingDirectory = ctx.InstanceDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            string gcLabel = config.Preferences.UseZgc && java.SupportsZgc ? "ZGC" : "G1GC";
            onLogLine?.Invoke(string.Format("[Launch] Запускаем Minecraft {0} (Fabric {1}), Java {2} ({3}), RAM {4} МБ…",
                ctx.MinecraftVersion, ctx.FabricVersion, java.MajorVersion, gcLabel, ramMb));
            if (config.Preferences.AutoConnect && !string.IsNullOrWhiteSpace(serverAddress))
                onLogLine?.Invoke("[Launch] Автоподключение: " + serverAddress);

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) onLogLine?.Invoke(e.Data); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) onLogLine?.Invoke("[STDERR] " + e.Data); };
            proc.Exited += (s, e) =>
            {
                int code = -1;
                try { code = proc.ExitCode; } catch { }
                onExited?.Invoke(code);
            };

            if (!proc.Start())
                throw new InvalidOperationException("Не удалось запустить процесс Java для Minecraft.");

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            return proc;
        }

        public static string QuoteArgument(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '"', '\n' }) < 0) return arg;
            var sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}
