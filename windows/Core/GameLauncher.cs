using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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

        public Process StartMinecraft(
            string javaPath,
            string authlibInjectorJar,
            PreparedGameContext ctx,
            ServerProfile profile,
            ActiveAccount account,
            Action<string> onLogLine,
            Action<int> onExited)
        {
            if (account == null)
                throw new InvalidOperationException("Сначала войди в аккаунт МайорКрафт.");

            int ramMb = config.GetEffectiveRamMb();
            int minRamMb = Math.Min(ramMb, 1024);
            string authUrl = config.GetAuthlibUrl(profile);
            string serverAddress = config.GetEffectiveServerAddress(profile);

            var args = new List<string>();
            // JVM memory & GC
            args.Add("-Xms" + minRamMb + "M");
            args.Add("-Xmx" + ramMb + "M");
            if (config.Preferences.UseZgc)
            {
                args.Add("-XX:+UseZGC");
                args.Add("-XX:+ZGenerational");
            }
            else
            {
                args.Add("-XX:+UseG1GC");
            }
            args.Add("-XX:+UnlockExperimentalVMOptions");
            args.Add("-Dfile.encoding=UTF-8");
            args.Add("-Dstdout.encoding=UTF-8");
            args.Add("-Dstderr.encoding=UTF-8");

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
            var psi = new ProcessStartInfo(javaPath, commandLine)
            {
                WorkingDirectory = ctx.InstanceDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            onLogLine?.Invoke("[Launch] Запускаем Minecraft " + ctx.MinecraftVersion + " (Fabric " + ctx.FabricVersion + "), RAM " + ramMb + " МБ…");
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
