using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace MajorCraftLauncher.Core
{
    public sealed class PreparedGameContext
    {
        public string MinecraftVersion { get; set; }
        public string FabricVersion { get; set; }
        public string MainClass { get; set; }
        public string AssetIndexId { get; set; }
        public string NativesDir { get; set; }
        public string InstanceDir { get; set; }
        public List<string> ClasspathJars { get; set; } = new List<string>();
        public List<string> ExtraJvmArgs { get; set; } = new List<string>();
    }

    public sealed class MinecraftInstaller
    {
        private const int CurrentConfigRev = 4;
        private const string MojangManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
        private const string MojangResourcesBase = "https://resources.download.minecraft.net/";
        private const string FabricMetaBase = "https://meta.fabricmc.net/v2/versions/loader/";
        private const string DefaultMavenBase = "https://repo1.maven.org/maven2/";

        private static readonly HttpClient Http = CreateHttpClient();
        private static readonly Regex SafeVersionTokenRegex = new Regex("^[A-Za-z0-9._+-]{1,48}$", RegexOptions.Compiled);
        private static readonly Regex SafeHexHashRegex = new Regex("^[0-9a-fA-F]+$", RegexOptions.Compiled);
        private static readonly Regex SafeMainClassRegex = new Regex("^[A-Za-z_][A-Za-z0-9_$.]{1,180}$", RegexOptions.Compiled);

        private const long MaxManifestJsonBytes = 16L * 1024 * 1024;
        private const long MaxBinaryFetchBytes = 32L * 1024 * 1024;
        private const long MaxOverrideEntryBytes = 64L * 1024 * 1024;
        private const long MaxTotalOverridesBytes = 256L * 1024 * 1024;

        public static byte[] ReadStreamWithCap(Stream stream, long maxBytes, string label = "stream")
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            using (var ms = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                long total = 0;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                        throw new InvalidDataException($"Превышен безопасный лимит размера ({maxBytes} байт) при чтении {label}.");
                    ms.Write(buffer, 0, read);
                }
                return ms.ToArray();
            }
        }

        private static async Task<byte[]> ReadHttpBytesWithCapAsync(HttpResponseMessage resp, long maxBytes, string label, CancellationToken ct)
        {
            if (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value > maxBytes)
                throw new InvalidDataException($"Ответ сервера для {label} превышает лимит {maxBytes} байт.");
            using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var ms = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                        throw new InvalidDataException($"Поток ответа для {label} превысил лимит {maxBytes} байт.");
                    ms.Write(buffer, 0, read);
                }
                return ms.ToArray();
            }
        }

        public static bool IsSafeVersionToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string s = value.Trim();
            if (s.Contains("..") || s.StartsWith(".") || s.EndsWith(".")) return false;
            return SafeVersionTokenRegex.IsMatch(s);
        }

        public static bool IsSafeHexHash(string value, int exactLen)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string s = value.Trim();
            return s.Length == exactLen && SafeHexHashRegex.IsMatch(s);
        }

        public static bool IsSafeMainClass(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            return SafeMainClassRegex.IsMatch(value.Trim());
        }

        public static bool IsSafeFabricExtraJvmArg(string arg)
        {
            if (string.IsNullOrWhiteSpace(arg)) return false;
            string s = arg.Trim();
            if (s.Length > 180) return false;
            foreach (char c in s)
            {
                if (c < 0x20 || c == '"' || c == '\'' || c == '`' || c == ';') return false;
            }
            if (s.StartsWith("-DFabric", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("-Dlog4j", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("-Djava.awt.headless=", StringComparison.OrdinalIgnoreCase)
                || s.Equals("--add-opens=java.base/java.lang=ALL-UNNAMED", StringComparison.Ordinal))
            {
                return true;
            }
            return false;
        }

        private readonly LauncherConfig config;
        private readonly Action<string> log;
        private volatile bool preferSiteMirror;

        internal sealed class VerifyCacheEntry
        {
            public long Size { get; set; }
            public long MtimeTicks { get; set; }
            public string Sha512 { get; set; }
            public string Sha1 { get; set; }
        }

        internal sealed class ModVerifyCache
        {
            private readonly object gate = new object();
            private readonly Dictionary<string, VerifyCacheEntry> entries = new Dictionary<string, VerifyCacheEntry>(StringComparer.OrdinalIgnoreCase);

            public static ModVerifyCache Load(string path)
            {
                var cache = new ModVerifyCache();
                if (!File.Exists(path)) return cache;
                try
                {
                    var dict = CreateJson().DeserializeObject(File.ReadAllText(path, LauncherConfig.Utf8NoBom)) as Dictionary<string, object>;
                    if (dict != null)
                    {
                        foreach (var kv in dict)
                        {
                            var e = kv.Value as Dictionary<string, object>;
                            if (e == null) continue;
                            cache.entries[kv.Key] = new VerifyCacheEntry
                            {
                                Size = GetLong(e, "size"),
                                MtimeTicks = GetLong(e, "mtimeTicks"),
                                Sha512 = GetStr(e, "sha512"),
                                Sha1 = GetStr(e, "sha1")
                            };
                        }
                    }
                }
                catch { }
                return cache;
            }

            public bool IsMatch(string relPath, string fullPath, string expectedSha512, string expectedSha1)
            {
                if (!File.Exists(fullPath)) return false;
                VerifyCacheEntry entry;
                lock (gate)
                {
                    if (!entries.TryGetValue(relPath, out entry) || entry == null) return false;
                }
                try
                {
                    var fi = new FileInfo(fullPath);
                    if (fi.Length != entry.Size || fi.LastWriteTimeUtc.Ticks != entry.MtimeTicks) return false;
                    if (!string.IsNullOrWhiteSpace(expectedSha512))
                        return string.Equals(entry.Sha512, expectedSha512, StringComparison.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(expectedSha1))
                        return string.Equals(entry.Sha1, expectedSha1, StringComparison.OrdinalIgnoreCase);
                    return true;
                }
                catch { return false; }
            }

            public void Record(string relPath, string fullPath, string sha512, string sha1)
            {
                try
                {
                    var fi = new FileInfo(fullPath);
                    if (!fi.Exists) return;
                    lock (gate)
                    {
                        entries[relPath] = new VerifyCacheEntry
                        {
                            Size = fi.Length,
                            MtimeTicks = fi.LastWriteTimeUtc.Ticks,
                            Sha512 = sha512,
                            Sha1 = sha1
                        };
                    }
                }
                catch { }
            }

            public void Save(string path)
            {
                Dictionary<string, Dictionary<string, object>> snapshot;
                lock (gate)
                {
                    snapshot = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in entries)
                    {
                        snapshot[kv.Key] = new Dictionary<string, object>
                        {
                            { "size", kv.Value.Size },
                            { "mtimeTicks", kv.Value.MtimeTicks },
                            { "sha512", kv.Value.Sha512 ?? "" },
                            { "sha1", kv.Value.Sha1 ?? "" }
                        };
                    }
                }
                string raw = CreateJson().Serialize(snapshot);
                LauncherConfig.AtomicWriteBytes(path, LauncherConfig.Utf8NoBom.GetBytes(raw));
            }
        }

        private sealed class DownloadItem
        {
            public List<string> Urls = new List<string>();
            public string RelPath;
            public string Destination;
            public string Sha1;
            public string Sha512;
            public long Size;
            public string Label;
        }

        private static HttpClient CreateHttpClient()
        {
            if (ServicePointManager.DefaultConnectionLimit < 24)
                ServicePointManager.DefaultConnectionLimit = 24;
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MajorCraftLauncher/" + UpdaterService.GetCurrentVersionString());
            return client;
        }

        internal static bool IsAllowedDownloadUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri uri)) return false;
            if (uri.Scheme == Uri.UriSchemeHttps) return true;
            if (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) return true;
            return false;
        }

        internal static bool IsWindowsX64NativeJar(string jarPath)
        {
            if (string.IsNullOrWhiteSpace(jarPath)) return false;
            string name = Path.GetFileName(jarPath);
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("natives-windows", StringComparison.OrdinalIgnoreCase) >= 0
                && name.IndexOf("arm64", StringComparison.OrdinalIgnoreCase) < 0
                && name.IndexOf("x86", StringComparison.OrdinalIgnoreCase) < 0;
        }

        private static JavaScriptSerializer CreateJson() =>
            new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };

        public MinecraftInstaller(LauncherConfig config, Action<string> log)
        {
            this.config = config;
            this.log = log ?? (_ => { });
        }

        public async Task<PreparedGameContext> PrepareAllAsync(
            ServerProfile profile,
            GpuAdapterInfo gpu,
            IProgress<ProgressUpdate> progress,
            CancellationToken ct,
            bool forceRepair = false)
        {
            string mcVersion = string.IsNullOrWhiteSpace(profile?.Minecraft) ? "1.21.1" : profile.Minecraft.Trim();
            string fabricVersion = string.IsNullOrWhiteSpace(profile?.FabricLoaderVersion) ? "0.20.1" : profile.FabricLoaderVersion.Trim();
            if (!IsSafeVersionToken(mcVersion))
                throw new InvalidDataException("Некорректная версия Minecraft в профиле: " + mcVersion);
            if (!IsSafeVersionToken(fabricVersion))
                throw new InvalidDataException("Некорректная версия Fabric Loader в профиле: " + fabricVersion);
            string instanceDir = config.GetInstanceDir(profile);

            // Step 2/5: Vanilla Minecraft + Fabric metadata, client jar, libraries, natives
            progress?.Report(new ProgressUpdate
            {
                StageTitle = "Шаг 2/5 · Minecraft " + mcVersion,
                Detail = "Проверяем манифесты Mojang и Fabric…",
                Percent = 5
            });
            var vanillaDict = await EnsureVanillaVersionJsonAsync(mcVersion, forceRepair, ct).ConfigureAwait(false);
            var fabricDict = await EnsureFabricProfileJsonAsync(mcVersion, fabricVersion, forceRepair, ct).ConfigureAwait(false);

            string mainClass = GetStr(fabricDict, "mainClass") ?? "net.fabricmc.loader.impl.launch.knot.KnotClient";
            if (!IsSafeMainClass(mainClass))
                throw new InvalidDataException("Некорректный mainClass в профиле Fabric: " + mainClass);

            var ctx = new PreparedGameContext
            {
                MinecraftVersion = mcVersion,
                FabricVersion = fabricVersion,
                InstanceDir = instanceDir,
                MainClass = mainClass,
                NativesDir = LauncherConfig.SafeCombineUnderRoot(config.VersionsDir, mcVersion + "/natives")
            };
            Directory.CreateDirectory(ctx.NativesDir);

            var libDownloads = new List<DownloadItem>();
            var nativeJarsToExtract = new List<string>();
            var cpByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var cpOrder = new List<string>();

            string runtimeCachePath = Path.Combine(config.DataDir, ".runtime-verify-cache.json");
            var runtimeCache = forceRepair ? new ModVerifyCache() : ModVerifyCache.Load(runtimeCachePath);
            bool runtimeCacheDirty = forceRepair;
            Func<string, string, string, bool> isLibValid = (cacheKey, destPath, expectedSha1) =>
            {
                if (!forceRepair && runtimeCache.IsMatch(cacheKey, destPath, null, expectedSha1))
                    return true;
                bool ok = !string.IsNullOrWhiteSpace(expectedSha1)
                    ? RuntimeManager.MatchesSha1(destPath, expectedSha1)
                    : (File.Exists(destPath) && new FileInfo(destPath).Length > 0);
                if (ok)
                {
                    runtimeCache.Record(cacheKey, destPath, null, expectedSha1 ?? "");
                    runtimeCacheDirty = true;
                }
                return ok;
            };

            // Client JAR
            string clientJar = LauncherConfig.SafeCombineUnderRoot(config.VersionsDir, mcVersion + "/" + mcVersion + ".jar");
            var downloadsNode = GetDict(vanillaDict, "downloads");
            var clientNode = GetDict(downloadsNode, "client");
            string clientUrl = GetStr(clientNode, "url");
            string clientSha1 = GetStr(clientNode, "sha1");
            long clientSize = GetLong(clientNode, "size");
            if (!isLibValid("client:" + mcVersion, clientJar, clientSha1))
            {
                var item = new DownloadItem
                {
                    RelPath = "client:" + mcVersion,
                    Destination = clientJar,
                    Sha1 = clientSha1,
                    Size = clientSize,
                    Label = "Minecraft " + mcVersion + ".jar"
                };
                item.Urls.Add(clientUrl);
                libDownloads.Add(item);
            }

            // Vanilla libraries
            var vanillaLibs = GetArr(vanillaDict, "libraries");
            if (vanillaLibs != null)
            {
                foreach (var obj in vanillaLibs)
                {
                    var lib = obj as Dictionary<string, object>;
                    if (lib == null || !RulesAllowWindows(GetArr(lib, "rules"))) continue;

                    string name = GetStr(lib, "name") ?? "";
                    var libDl = GetDict(lib, "downloads");
                    var artifact = GetDict(libDl, "artifact");
                    if (artifact != null)
                    {
                        string relPath = GetStr(artifact, "path");
                        string url = GetStr(artifact, "url");
                        string sha1 = GetStr(artifact, "sha1");
                        long size = GetLong(artifact, "size");
                        if (!string.IsNullOrWhiteSpace(relPath) && !string.IsNullOrWhiteSpace(url))
                        {
                            string dest = LauncherConfig.SafeCombineUnderRoot(config.LibrariesDir, relPath);
                            RegisterClasspath(cpByKey, cpOrder, MavenCoordKey(name, relPath), dest);
                            if (!isLibValid("lib:" + relPath, dest, sha1))
                            {
                                var item = new DownloadItem { RelPath = "lib:" + relPath, Destination = dest, Sha1 = sha1, Size = size, Label = Path.GetFileName(dest) };
                                item.Urls.Add(url);
                                libDownloads.Add(item);
                            }
                        }
                    }

                    var nativesMap = GetDict(lib, "natives");
                    var classifiers = GetDict(libDl, "classifiers");
                    if (nativesMap != null && classifiers != null && nativesMap.ContainsKey("windows"))
                    {
                        string classifierKey = (nativesMap["windows"]?.ToString() ?? "").Replace("${arch}", "64");
                        var nativeArt = GetDict(classifiers, classifierKey);
                        if (nativeArt != null)
                        {
                            string relPath = GetStr(nativeArt, "path");
                            string url = GetStr(nativeArt, "url");
                            string sha1 = GetStr(nativeArt, "sha1");
                            if (!string.IsNullOrWhiteSpace(relPath) && !string.IsNullOrWhiteSpace(url))
                            {
                                string dest = LauncherConfig.SafeCombineUnderRoot(config.LibrariesDir, relPath);
                                nativeJarsToExtract.Add(dest);
                                if (!isLibValid("lib:" + relPath, dest, sha1))
                                {
                                    var item = new DownloadItem { RelPath = "lib:" + relPath, Destination = dest, Sha1 = sha1, Size = GetLong(nativeArt, "size"), Label = Path.GetFileName(dest) };
                                    item.Urls.Add(url);
                                    libDownloads.Add(item);
                                }
                            }
                        }
                    }
                }
            }

            // Fabric libraries
            var fabricLibs = GetArr(fabricDict, "libraries");
            if (fabricLibs != null)
            {
                foreach (var obj in fabricLibs)
                {
                    var lib = obj as Dictionary<string, object>;
                    if (lib == null) continue;
                    string name = GetStr(lib, "name");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    string baseUrl = GetStr(lib, "url") ?? DefaultMavenBase;
                    if (!baseUrl.EndsWith("/")) baseUrl += "/";
                    string relPath = MavenToPath(name);
                    if (relPath == null) continue;
                    string dest = LauncherConfig.SafeCombineUnderRoot(config.LibrariesDir, relPath);
                    string sha1 = GetStr(lib, "sha1");
                    RegisterClasspath(cpByKey, cpOrder, MavenCoordKey(name, relPath), dest);
                    if (!isLibValid("lib:" + relPath, dest, sha1))
                    {
                        var item = new DownloadItem
                        {
                            RelPath = "lib:" + relPath,
                            Destination = dest,
                            Sha1 = sha1,
                            Size = GetLong(lib, "size"),
                            Label = Path.GetFileName(dest)
                        };
                        item.Urls.Add(baseUrl + relPath);
                        if (!baseUrl.Equals(DefaultMavenBase, StringComparison.OrdinalIgnoreCase))
                            item.Urls.Add(DefaultMavenBase + relPath);
                        libDownloads.Add(item);
                    }
                }
            }

            // Fabric extra JVM args (strictly allowlisted to prevent untrusted JVM flag injection)
            var fabricArgs = GetDict(fabricDict, "arguments");
            var fabricJvm = GetArr(fabricArgs, "jvm");
            if (fabricJvm != null)
            {
                foreach (var item in fabricJvm)
                {
                    if (item is string s && IsSafeFabricExtraJvmArg(s))
                        ctx.ExtraJvmArgs.Add(s.Trim());
                }
            }

            try
            {
                if (libDownloads.Count > 0)
                {
                    log(string.Format("[Install] Скачиваем {0} библиотек Minecraft и Fabric…", libDownloads.Count));
                    await DownloadBatchAsync(libDownloads, "Шаг 2/5 · Minecraft " + mcVersion + " и Fabric " + fabricVersion, progress, ct, concurrency: 6).ConfigureAwait(false);
                    foreach (var dl in libDownloads)
                    {
                        if (!string.IsNullOrWhiteSpace(dl.RelPath) && File.Exists(dl.Destination))
                        {
                            runtimeCache.Record(dl.RelPath, dl.Destination, null, dl.Sha1 ?? "");
                            runtimeCacheDirty = true;
                        }
                    }
                }
                else
                {
                    log("[Install] Все библиотеки Minecraft и Fabric проверены (быстрый кэш).");
                }
            }
            finally
            {
                if (runtimeCacheDirty)
                {
                    try { runtimeCache.Save(runtimeCachePath); } catch { }
                }
            }

            // Extract native DLLs (on forceRepair clean old natives first)
            foreach (string cpJar in cpByKey.Values)
            {
                if (IsWindowsX64NativeJar(cpJar))
                {
                    nativeJarsToExtract.Add(cpJar);
                }
            }
            await Task.Run(() => ExtractNatives(nativeJarsToExtract.Distinct(StringComparer.OrdinalIgnoreCase), ctx.NativesDir, forceRepair), ct).ConfigureAwait(false);

            foreach (string key in cpOrder)
                ctx.ClasspathJars.Add(cpByKey[key]);
            ctx.ClasspathJars.Add(clientJar);

            // Step 3/5: Assets
            var assetIndexNode = GetDict(vanillaDict, "assetIndex");
            ctx.AssetIndexId = GetStr(assetIndexNode, "id") ?? "17";
            await EnsureAssetsAsync(assetIndexNode, forceRepair, progress, ct).ConfigureAwait(false);

            // Step 4/5: Modpack (.mrpack) + Dual-Mirror CDN + Versioned Config Migration + GPU Preset + servers.dat NBT merge
            var packOutcome = await EnsureModpackAsync(profile, instanceDir, gpu, forceRepair, progress, ct).ConfigureAwait(false);
            EnsureDefaultOptions(instanceDir);
            EnsureDefaultServersDat(instanceDir, profile);

            // Apply chosen graphics preset, or auto-detect on fresh install / configRev upgrade / missing iris.properties
            string configuredPreset = (config.Preferences.GraphicsPreset ?? GpuService.PresetAuto).Trim().ToLowerInvariant();
            string irisCfgPath = Path.Combine(instanceDir, "config", "iris.properties");
            if (configuredPreset != GpuService.PresetAuto || packOutcome.AutoGraphicsNeeded || !File.Exists(irisCfgPath))
            {
                string effectivePreset = GpuService.ResolveEffectivePreset(configuredPreset, gpu);
                GpuService.ApplyIrisPreset(instanceDir, effectivePreset, log);
            }

            // On older / low-end PCs, apply lightweight render distance, Sodium & Blur defaults on fresh install / configRev upgrade
            if (packOutcome.AutoGraphicsNeeded && configuredPreset == GpuService.PresetAuto
                && GpuService.IsLowEndHardware(gpu, Environment.ProcessorCount, LauncherConfig.GetTotalPhysicalMemoryMb()))
            {
                ApplyLowEndTuning(instanceDir, Environment.ProcessorCount, log);
            }

            // Persist finalized .pack-state.json strictly AFTER downloads, options, GPU preset & low-end tuning succeed
            packOutcome.State.InitialGraphicsApplied = true;
            LauncherConfig.WriteJson(packOutcome.StatePath, packOutcome.State);
            LauncherConfig.AtomicWriteBytes(packOutcome.LegacyMarkerPath, LauncherConfig.Utf8NoBom.GetBytes(string.Join("\n", packOutcome.State.ManagedMods)));

            return ctx;
        }

        private async Task<Dictionary<string, object>> EnsureVanillaVersionJsonAsync(string mcVersion, bool forceRefresh, CancellationToken ct)
        {
            var json = CreateJson();
            string versionDir = LauncherConfig.SafeCombineUnderRoot(config.VersionsDir, mcVersion);
            string jsonPath = LauncherConfig.SafeCombineUnderRoot(versionDir, mcVersion + ".json");
            if (!forceRefresh && File.Exists(jsonPath))
            {
                try
                {
                    var cached = json.DeserializeObject(File.ReadAllText(jsonPath, LauncherConfig.Utf8NoBom)) as Dictionary<string, object>;
                    if (cached != null && GetStr(cached, "id") == mcVersion) return cached;
                }
                catch { }
            }

            log("[Install] Загружаем version_manifest_v2.json Mojang…");
            string manifestText = await GetStringWithCancelAsync(MojangManifestUrl, ct).ConfigureAwait(false);
            var manifest = json.DeserializeObject(manifestText) as Dictionary<string, object>;
            var versions = GetArr(manifest, "versions");
            string versionUrl = null;
            string versionSha1 = null;
            if (versions != null)
            {
                foreach (var obj in versions)
                {
                    var v = obj as Dictionary<string, object>;
                    if (GetStr(v, "id") == mcVersion)
                    {
                        versionUrl = GetStr(v, "url");
                        versionSha1 = GetStr(v, "sha1");
                        break;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(versionUrl))
                throw new InvalidOperationException("Версия Minecraft " + mcVersion + " не найдена в манифесте Mojang.");
            if (!IsAllowedDownloadUrl(versionUrl))
                throw new InvalidDataException("Небезопасный URL манифеста версии Minecraft: " + versionUrl);

            byte[] raw = await GetBytesWithCancelAsync(versionUrl, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(versionSha1) && !MatchesSha1Bytes(raw, versionSha1))
                throw new InvalidDataException("SHA-1 файла версии Minecraft " + mcVersion + " не совпал.");
            LauncherConfig.AtomicWriteBytes(jsonPath, raw);

            return json.DeserializeObject(LauncherConfig.Utf8NoBom.GetString(raw)) as Dictionary<string, object>;
        }

        private async Task<Dictionary<string, object>> EnsureFabricProfileJsonAsync(string mcVersion, string fabricVersion, bool forceRefresh, CancellationToken ct)
        {
            var json = CreateJson();
            string profileId = "fabric-loader-" + fabricVersion + "-" + mcVersion;
            string jsonPath = LauncherConfig.SafeCombineUnderRoot(config.VersionsDir, profileId + "/" + profileId + ".json");
            if (!forceRefresh && File.Exists(jsonPath))
            {
                try
                {
                    var cached = json.DeserializeObject(File.ReadAllText(jsonPath, LauncherConfig.Utf8NoBom)) as Dictionary<string, object>;
                    if (cached != null && !string.IsNullOrWhiteSpace(GetStr(cached, "mainClass"))) return cached;
                }
                catch { }
            }

            string url = FabricMetaBase + Uri.EscapeDataString(mcVersion) + "/" + Uri.EscapeDataString(fabricVersion) + "/profile/json";
            log("[Install] Загружаем профиль Fabric " + fabricVersion + "…");
            byte[] raw = await GetBytesWithCancelAsync(url, ct).ConfigureAwait(false);
            LauncherConfig.AtomicWriteBytes(jsonPath, raw);
            return json.DeserializeObject(LauncherConfig.Utf8NoBom.GetString(raw)) as Dictionary<string, object>;
        }

        private async Task EnsureAssetsAsync(Dictionary<string, object> assetIndexNode, bool verifyHashes, IProgress<ProgressUpdate> progress, CancellationToken ct)
        {
            var json = CreateJson();
            string indexId = (GetStr(assetIndexNode, "id") ?? "17").Trim();
            if (!IsSafeVersionToken(indexId))
                throw new InvalidDataException("Некорректный идентификатор индекса ассетов: " + indexId);
            string indexUrl = GetStr(assetIndexNode, "url");
            string indexSha1 = GetStr(assetIndexNode, "sha1");

            string indexesDir = Path.Combine(config.AssetsDir, "indexes");
            string objectsDir = Path.Combine(config.AssetsDir, "objects");
            Directory.CreateDirectory(indexesDir);
            Directory.CreateDirectory(objectsDir);

            string indexPath = LauncherConfig.SafeCombineUnderRoot(indexesDir, indexId + ".json");
            string verifiedMarkerPath = LauncherConfig.SafeCombineUnderRoot(indexesDir, indexId + ".verified");
            if (!verifyHashes && File.Exists(indexPath) && File.Exists(verifiedMarkerPath) && Directory.Exists(objectsDir))
            {
                try
                {
                    string marker = File.ReadAllText(verifiedMarkerPath, LauncherConfig.Utf8NoBom).Trim();
                    string expectedPrefix = (indexSha1 ?? "").ToLowerInvariant() + ":";
                    if (!string.IsNullOrWhiteSpace(indexSha1) && marker.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)
                        && Directory.EnumerateDirectories(objectsDir).Any())
                    {
                        log("[Assets] Все игровые ресурсы и звуки проверены (быстрый кэш).");
                        return;
                    }
                }
                catch { }
            }

            if (verifyHashes || !File.Exists(indexPath) || !RuntimeManager.MatchesSha1(indexPath, indexSha1))
            {
                progress?.Report(new ProgressUpdate
                {
                    StageTitle = "Шаг 3/5 · Ресурсы и звуки",
                    Detail = "Загружаем индекс ассетов " + indexId + "…",
                    Percent = 5
                });
                if (!IsAllowedDownloadUrl(indexUrl))
                    throw new InvalidDataException("Небезопасный URL индекса ассетов: " + indexUrl);
                byte[] raw = await GetBytesWithCancelAsync(indexUrl, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(indexSha1) && !MatchesSha1Bytes(raw, indexSha1))
                    throw new InvalidDataException("SHA-1 индекса ассетов " + indexId + " не совпал.");
                LauncherConfig.AtomicWriteBytes(indexPath, raw);
            }

            var indexDict = json.DeserializeObject(File.ReadAllText(indexPath, LauncherConfig.Utf8NoBom)) as Dictionary<string, object>;
            var objects = GetDict(indexDict, "objects");
            if (objects == null) return;

            var missingBag = new ConcurrentBag<DownloadItem>();
            var pairs = objects.ToList();
            if (verifyHashes)
            {
                Parallel.ForEach(pairs, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount), CancellationToken = ct }, kvp =>
                {
                    var entry = kvp.Value as Dictionary<string, object>;
                    string hash = GetStr(entry, "hash");
                    long size = GetLong(entry, "size");
                    if (!IsSafeHexHash(hash, 40)) return;
                    hash = hash.Trim().ToLowerInvariant();
                    string prefix = hash.Substring(0, 2);
                    string dest = LauncherConfig.SafeCombineUnderRoot(objectsDir, prefix + "/" + hash);
                    bool ok = File.Exists(dest)
                        && (size <= 0 || new FileInfo(dest).Length == size)
                        && RuntimeManager.MatchesSha1(dest, hash);
                    if (!ok)
                    {
                        var item = new DownloadItem
                        {
                            Destination = dest,
                            Sha1 = hash,
                            Size = size,
                            Label = kvp.Key
                        };
                        item.Urls.Add(MojangResourcesBase + prefix + "/" + hash);
                        missingBag.Add(item);
                    }
                });
            }
            else
            {
                foreach (var kvp in pairs)
                {
                    var entry = kvp.Value as Dictionary<string, object>;
                    string hash = GetStr(entry, "hash");
                    long size = GetLong(entry, "size");
                    if (!IsSafeHexHash(hash, 40)) continue;
                    hash = hash.Trim().ToLowerInvariant();
                    string prefix = hash.Substring(0, 2);
                    string dest = LauncherConfig.SafeCombineUnderRoot(objectsDir, prefix + "/" + hash);
                    bool ok = File.Exists(dest)
                        && (size <= 0 || new FileInfo(dest).Length == size);
                    if (!ok)
                    {
                        var item = new DownloadItem
                        {
                            Destination = dest,
                            Sha1 = hash,
                            Size = size,
                            Label = kvp.Key
                        };
                        item.Urls.Add(MojangResourcesBase + prefix + "/" + hash);
                        missingBag.Add(item);
                    }
                }
            }
            var missing = missingBag.ToList();

            if (missing.Count > 0)
            {
                log(string.Format("[Assets] Загружаем {0} ресурсов Minecraft…", missing.Count));
                await DownloadBatchAsync(missing, "Шаг 3/5 · Ресурсы и звуки", progress, ct, concurrency: 14).ConfigureAwait(false);
            }
            else
            {
                log("[Assets] Все игровые ресурсы и звуки проверены.");
            }
            try
            {
                if (!string.IsNullOrWhiteSpace(indexSha1))
                    LauncherConfig.AtomicWriteBytes(verifiedMarkerPath, LauncherConfig.Utf8NoBom.GetBytes(indexSha1.ToLowerInvariant() + ":" + objects.Count));
            }
            catch { }
        }

        public async Task<string> EnsureMrpackAsync(ServerProfile profile, IProgress<ProgressUpdate> progress, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(profile?.PackSha256))
                throw new InvalidOperationException("В каталоге не указан SHA-256 сборки.");

            string sha = profile.PackSha256.Trim().ToLowerInvariant();
            if (!IsSafeHexHash(sha, 64))
                throw new InvalidDataException("Некорректный формат SHA-256 сборки в каталоге.");
            string cached = LauncherConfig.SafeCombineUnderRoot(config.PacksCacheDir, sha + ".mrpack");
            string packVerifyMeta = cached + ".verified";
            if (File.Exists(cached))
            {
                try
                {
                    var fi = new FileInfo(cached);
                    string expectedSig = sha + ":" + fi.Length + ":" + fi.LastWriteTimeUtc.Ticks;
                    if (File.Exists(packVerifyMeta) && string.Equals(File.ReadAllText(packVerifyMeta, LauncherConfig.Utf8NoBom).Trim(), expectedSig, StringComparison.Ordinal))
                        return cached;
                    if (RuntimeManager.MatchesSha256(cached, sha))
                    {
                        try { LauncherConfig.AtomicWriteBytes(packVerifyMeta, LauncherConfig.Utf8NoBom.GetBytes(expectedSig)); } catch { }
                        return cached;
                    }
                }
                catch { }
            }

            string bundled = LauncherConfig.SafeCombineUnderRoot(config.AppBaseDir, "packs/" + sha + ".mrpack");
            if (File.Exists(bundled) && RuntimeManager.MatchesSha256(bundled, sha))
            {
                File.Copy(bundled, cached, true);
                return cached;
            }

            Uri catalogUri = new Uri(config.Bootstrap.CatalogUrl);
            Uri packUri = new Uri(catalogUri, profile.PackUrl);
            if (!IsAllowedDownloadUrl(packUri.AbsoluteUri))
                throw new InvalidOperationException("Небезопасный URL модпака (требуется HTTPS): " + packUri);
            log("[Modpack] Скачиваем сборку " + packUri + "…");
            string tmp = cached + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                string computedSha;
                using (var req = new HttpRequestMessage(HttpMethod.Get, packUri))
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? 0;
                    var sw = Stopwatch.StartNew();
                    long received = 0;
                    long lastMs = 0;
                    using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = File.Create(tmp))
                    {
                        var buf = new byte[65536];
                        while (true)
                        {
                            int n = await ReadWithTimeoutAsync(input, buf, 0, buf.Length, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                            if (n == 0) break;
                            hasher.AppendData(buf, 0, n);
                            await output.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                            received += n;
                            long ms = sw.ElapsedMilliseconds;
                            if (ms - lastMs >= 120 || (total > 0 && received >= total))
                            {
                                lastMs = ms;
                                double speed = ms > 100 ? (received * 1000.0 / ms) : 0;
                                double eta = (speed > 1024 && total > received) ? (total - received) / speed : -1;
                                progress?.Report(new ProgressUpdate
                                {
                                    StageTitle = "Шаг 4/5 · Сборка " + profile.Name,
                                    Detail = total > 0
                                        ? string.Format("Архив .mrpack · {0:F1} / {1:F1} МБ", received / 1048576.0, total / 1048576.0)
                                        : string.Format("Архив .mrpack · {0:F1} МБ", received / 1048576.0),
                                    Percent = total > 0 ? Math.Min(25.0, received * 25.0 / total) : 10,
                                    SpeedBytesPerSec = speed,
                                    EtaSeconds = eta
                                });
                            }
                        }
                        computedSha = BitConverter.ToString(hasher.GetHashAndReset()).Replace("-", "").ToLowerInvariant();
                    }
                }

                if (!string.Equals(computedSha, sha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма .mrpack не совпадает с каталогом.");

                LauncherConfig.AtomicMoveFile(tmp, cached);
                try
                {
                    var fi = new FileInfo(cached);
                    LauncherConfig.AtomicWriteBytes(packVerifyMeta, LauncherConfig.Utf8NoBom.GetBytes(sha + ":" + fi.Length + ":" + fi.LastWriteTimeUtc.Ticks));
                }
                catch { }
                PruneOldCachedPacks(config.PacksCacheDir, sha);
                return cached;
            }
            finally
            {
                if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            }
        }

        public static List<string> BuildDualMirrorUrls(string relPath, IEnumerable<string> manifestUrls, string siteOrigin)
        {
            var urls = new List<string>();
            if (manifestUrls != null)
            {
                foreach (string u in manifestUrls)
                {
                    if (!string.IsNullOrWhiteSpace(u) && IsAllowedDownloadUrl(u) && !urls.Contains(u.Trim(), StringComparer.OrdinalIgnoreCase))
                        urls.Add(u.Trim());
                }
            }

            string cleanOrigin = (siteOrigin ?? "https://world404.ru").TrimEnd('/');
            string normPath = (relPath ?? "").Replace('\\', '/');
            string fileName = Path.GetFileName(normPath);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                string encoded = Uri.EscapeDataString(fileName);
                string mirrorUrl = null;
                if (normPath.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                    mirrorUrl = cleanOrigin + "/downloads/mods/" + encoded;
                else if (normPath.StartsWith("shaderpacks/", StringComparison.OrdinalIgnoreCase))
                    mirrorUrl = cleanOrigin + "/downloads/shaderpacks/" + encoded;

                if (!string.IsNullOrWhiteSpace(mirrorUrl) && IsAllowedDownloadUrl(mirrorUrl) && !urls.Contains(mirrorUrl, StringComparer.OrdinalIgnoreCase))
                    urls.Add(mirrorUrl);
            }

            return urls;
        }

        public static List<string> OrderUrlsWithStickyMirror(IList<string> urls, bool preferMirror, string siteOrigin)
        {
            var result = new List<string>(urls?.Count ?? 0);
            if (urls == null || urls.Count == 0) return result;
            string cleanOrigin = (siteOrigin ?? "https://world404.ru").TrimEnd('/');
            if (preferMirror && urls.Count > 1)
            {
                foreach (string u in urls)
                    if (u.StartsWith(cleanOrigin, StringComparison.OrdinalIgnoreCase)) result.Add(u);
                foreach (string u in urls)
                    if (!u.StartsWith(cleanOrigin, StringComparison.OrdinalIgnoreCase)) result.Add(u);
                return result;
            }
            result.AddRange(urls);
            return result;
        }

        private sealed class ModpackInstallOutcome
        {
            public bool AutoGraphicsNeeded;
            public string StatePath;
            public string LegacyMarkerPath;
            public PackInstanceState State;
        }

        private static bool StreamEqualsBytes(string path, byte[] desired)
        {
            if (!File.Exists(path)) return false;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Length != desired.Length) return false;
                byte[] buf = new byte[Math.Min(65536, Math.Max(1, desired.Length))];
                int offset = 0;
                using (var fs = File.OpenRead(path))
                {
                    while (offset < desired.Length)
                    {
                        int n = fs.Read(buf, 0, Math.Min(buf.Length, desired.Length - offset));
                        if (n <= 0) return false;
                        for (int i = 0; i < n; i++)
                            if (buf[i] != desired[offset + i]) return false;
                        offset += n;
                    }
                }
                return true;
            }
            catch { return false; }
        }

        private async Task<ModpackInstallOutcome> EnsureModpackAsync(
            ServerProfile profile,
            string instanceDir,
            GpuAdapterInfo gpu,
            bool forceRepair,
            IProgress<ProgressUpdate> progress,
            CancellationToken ct)
        {
            var json = CreateJson();
            progress?.Report(new ProgressUpdate
            {
                StageTitle = "Шаг 4/5 · Моды «" + profile.Name + "»",
                Detail = "Проверяем состав модпака…",
                Percent = 5
            });

            string mrpackPath = await EnsureMrpackAsync(profile, progress, ct).ConfigureAwait(false);
            string modsDir = Path.Combine(instanceDir, "mods");
            Directory.CreateDirectory(modsDir);

            // Load previous versioned pack state (prevents clobbering user shader/Xaero/Jade/EMI configs on every launch!)
            string statePath = Path.Combine(instanceDir, ".pack-state.json");
            PackInstanceState prevState = null;
            if (File.Exists(statePath))
            {
                try { prevState = LauncherConfig.ReadJson<PackInstanceState>(statePath); } catch { }
            }
            bool isPackOrRevUpdated = forceRepair
                || prevState == null
                || !string.Equals(prevState.PackSha256, profile.PackSha256, StringComparison.OrdinalIgnoreCase)
                || prevState.ConfigRev < CurrentConfigRev;

            var modDownloads = new List<DownloadItem>();
            var expectedModFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string siteOrigin = config.Bootstrap?.SiteUrl ?? "https://world404.ru";
            string verifyCachePath = Path.Combine(instanceDir, ".verify-cache.json");
            var verifyCache = forceRepair ? new ModVerifyCache() : ModVerifyCache.Load(verifyCachePath);
            bool verifyCacheDirty = forceRepair;
            int cacheHits = 0;

            try
            {
                using (var zip = ZipFile.OpenRead(mrpackPath))
                {
                    var idxEntry = zip.GetEntry("modrinth.index.json");
                    if (idxEntry == null)
                        throw new InvalidDataException("В .mrpack отсутствует modrinth.index.json.");

                    string idxText;
                    using (var idxStream = idxEntry.Open())
                    {
                        byte[] idxBytes = ReadStreamWithCap(idxStream, MaxManifestJsonBytes, "modrinth.index.json");
                        idxText = LauncherConfig.Utf8NoBom.GetString(idxBytes);
                    }

                    var manifest = json.DeserializeObject(idxText) as Dictionary<string, object>;
                    var files = GetArr(manifest, "files");
                    var toHashCheck = new List<DownloadItem>();
                    if (files != null)
                    {
                        foreach (var obj in files)
                        {
                            var f = obj as Dictionary<string, object>;
                            if (f == null) continue;
                            var env = GetDict(f, "env");
                            if (string.Equals(GetStr(env, "client"), "unsupported", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string relPath = (GetStr(f, "path") ?? "").Replace('\\', '/');
                            if (string.IsNullOrWhiteSpace(relPath)) continue;

                            string dest = LauncherConfig.SafeCombineUnderRoot(instanceDir, relPath);
                            if (relPath.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                                expectedModFiles.Add(Path.GetFileName(dest));

                            var hashes = GetDict(f, "hashes");
                            string sha512 = GetStr(hashes, "sha512");
                            string sha1 = GetStr(hashes, "sha1");
                            long size = GetLong(f, "fileSize");

                            if (!forceRepair && verifyCache.IsMatch(relPath, dest, sha512, sha1))
                            {
                                cacheHits++;
                                continue;
                            }

                            var dlArr = GetArr(f, "downloads");
                            var primaryUrls = dlArr != null ? dlArr.Select(x => x?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)) : Enumerable.Empty<string>();
                            var urls = BuildDualMirrorUrls(relPath, primaryUrls, siteOrigin);
                            if (urls.Count == 0)
                                throw new InvalidDataException("Нет безопасной HTTPS-ссылки для загрузки мода " + relPath);

                            toHashCheck.Add(new DownloadItem
                            {
                                Urls = urls,
                                RelPath = relPath,
                                Destination = dest,
                                Sha1 = sha1,
                                Sha512 = sha512,
                                Size = size,
                                Label = Path.GetFileName(dest)
                            });
                        }
                    }

                    if (toHashCheck.Count > 0)
                    {
                        var missingBag = new ConcurrentBag<DownloadItem>();
                        int dirtyFlag = 0;
                        Parallel.ForEach(toHashCheck, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount), CancellationToken = ct }, item =>
                        {
                            bool valid = !string.IsNullOrWhiteSpace(item.Sha512)
                                ? RuntimeManager.MatchesSha512(item.Destination, item.Sha512)
                                : (!string.IsNullOrWhiteSpace(item.Sha1) ? RuntimeManager.MatchesSha1(item.Destination, item.Sha1) : File.Exists(item.Destination));
                            if (valid)
                            {
                                verifyCache.Record(item.RelPath, item.Destination, item.Sha512, item.Sha1);
                                Interlocked.Exchange(ref dirtyFlag, 1);
                            }
                            else
                            {
                                missingBag.Add(item);
                            }
                        });
                        if (dirtyFlag != 0) verifyCacheDirty = true;
                        modDownloads.AddRange(missingBag);
                    }

                    // Extract overrides and client-overrides with Zip-Slip & decompression-bomb protection & user-friendly config policy
                    long totalOverridesRead = 0;
                    foreach (var entry in zip.Entries)
                    {
                        string fn = entry.FullName.Replace('\\', '/');
                        if (fn.EndsWith("/")) continue;
                        string sub = null;
                        if (fn.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase))
                            sub = fn.Substring("overrides/".Length);
                        else if (fn.StartsWith("client-overrides/", StringComparison.OrdinalIgnoreCase))
                            sub = fn.Substring("client-overrides/".Length);
                        if (string.IsNullOrWhiteSpace(sub)) continue;

                        string target = LauncherConfig.SafeCombineUnderRoot(instanceDir, sub);

                        // Track override mods (like majorcraft-ui-1.0.0.jar) in managed mods list too!
                        if (sub.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) && sub.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                            expectedModFiles.Add(Path.GetFileName(target));

                        // Always keep managed binary packs/mods synced; NEVER clobber user-editable configs after initial install!
                        bool alwaysSyncManaged = sub.StartsWith("mods/majorcraft-", StringComparison.OrdinalIgnoreCase)
                            || sub.Equals("resourcepacks/MajorCraft-RU.zip", StringComparison.OrdinalIgnoreCase)
                            || sub.Equals("config/modernfix-mixins.properties", StringComparison.OrdinalIgnoreCase);

                        // Update non-user-customizable system configs only when packVersion / configRev actually changes
                        bool isFirstInstallOnly = sub.Equals("options.txt", StringComparison.OrdinalIgnoreCase)
                            || sub.Equals("config/iris.properties", StringComparison.OrdinalIgnoreCase)
                            || sub.Equals("config/sodium-options.json", StringComparison.OrdinalIgnoreCase)
                            || sub.Equals("config/voicechat/voicechat-client.properties", StringComparison.OrdinalIgnoreCase)
                            || sub.Equals("servers.dat", StringComparison.OrdinalIgnoreCase)
                            || sub.StartsWith("config/xaero/", StringComparison.OrdinalIgnoreCase)
                            || sub.Equals("config/jade/jade.json", StringComparison.OrdinalIgnoreCase)
                            || sub.Equals("config/emi.css", StringComparison.OrdinalIgnoreCase)
                            || sub.EndsWith(".zip.txt", StringComparison.OrdinalIgnoreCase);

                        bool shouldWrite = !File.Exists(target)
                            || alwaysSyncManaged
                            || (forceRepair && (sub.Equals("config/blur.json", StringComparison.OrdinalIgnoreCase)
                                || sub.Equals("config/sodium-options.json", StringComparison.OrdinalIgnoreCase)
                                || sub.StartsWith("config/inventoryprofilesnext/", StringComparison.OrdinalIgnoreCase)))
                            || (isPackOrRevUpdated && !isFirstInstallOnly && sub.StartsWith("config/", StringComparison.OrdinalIgnoreCase));

                        if (shouldWrite)
                        {
                            using (var src = entry.Open())
                            {
                                byte[] desired = ReadStreamWithCap(src, MaxOverrideEntryBytes, sub);
                                totalOverridesRead += desired.Length;
                                if (totalOverridesRead > MaxTotalOverridesBytes)
                                    throw new InvalidDataException("Суммарный размер распакованных overrides превысил безопасный лимит.");
                                if (!StreamEqualsBytes(target, desired))
                                    LauncherConfig.AtomicWriteBytes(target, desired);
                            }
                        }
                    }
                }

                // Clean up old managed mods that are no longer in the pack (merge legacy .managed-mods.txt + new .pack-state.json)
                var previousManaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (prevState?.ManagedMods != null)
                {
                    foreach (string m in prevState.ManagedMods)
                        if (!string.IsNullOrWhiteSpace(m)) previousManaged.Add(m.Trim());
                }
                string legacyMarker = Path.Combine(instanceDir, ".managed-mods.txt");
                if (File.Exists(legacyMarker))
                {
                    try
                    {
                        foreach (string oldMod in File.ReadAllLines(legacyMarker, LauncherConfig.Utf8NoBom))
                            if (!string.IsNullOrWhiteSpace(oldMod)) previousManaged.Add(oldMod.Trim());
                    }
                    catch { }
                }

                foreach (string oldMod in previousManaged)
                {
                    if (!expectedModFiles.Contains(oldMod))
                    {
                        try
                        {
                            string oldPath = LauncherConfig.SafeCombineUnderRoot(modsDir, oldMod);
                            if (File.Exists(oldPath))
                            {
                                File.Delete(oldPath);
                                log("[Modpack] Удалён устаревший мод: " + oldMod);
                            }
                        }
                        catch { }
                    }
                }

                if (modDownloads.Count > 0)
                {
                    log(string.Format("[Modpack] Скачиваем {0} файлов сборки (Dual-Mirror CDN)…", modDownloads.Count));
                    await DownloadBatchAsync(modDownloads, "Шаг 4/5 · Моды «" + profile.Name + "»", progress, ct, concurrency: 6).ConfigureAwait(false);
                    foreach (var dl in modDownloads)
                    {
                        if (!string.IsNullOrWhiteSpace(dl.RelPath) && File.Exists(dl.Destination))
                        {
                            verifyCache.Record(dl.RelPath, dl.Destination, dl.Sha512, dl.Sha1);
                            verifyCacheDirty = true;
                        }
                    }
                }
                else
                {
                    log(string.Format("[Modpack] Все {0} модов сборки проверены и актуальны (быстрый кэш: {1}).", expectedModFiles.Count, cacheHits));
                }

                var newState = new PackInstanceState
                {
                    PackVersion = profile.PackVersion,
                    PackSha256 = profile.PackSha256,
                    ConfigRev = CurrentConfigRev,
                    ManagedMods = expectedModFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
                    InitialGraphicsApplied = false
                };

                return new ModpackInstallOutcome
                {
                    AutoGraphicsNeeded = forceRepair || prevState == null || prevState.ConfigRev < CurrentConfigRev || !prevState.InitialGraphicsApplied,
                    StatePath = statePath,
                    LegacyMarkerPath = legacyMarker,
                    State = newState
                };
            }
            finally
            {
                if (verifyCacheDirty)
                {
                    try { verifyCache.Save(verifyCachePath); } catch { }
                }
            }
        }

        // @feature:first-launch-options-and-lowend — version:3955 обязателен в options.txt (без него 1.21.1 сбрасывает язык, диктора и MajorCraft-RU.zip)
        internal static void EnsureDefaultOptions(string instanceDir)
        {
            string optionsPath = Path.Combine(instanceDir, "options.txt");
            bool hasRuPack = File.Exists(Path.Combine(instanceDir, "resourcepacks", "MajorCraft-RU.zip"));
            if (!File.Exists(optionsPath))
            {
                string defaults = string.Join("\n", new[]
                {
                    "version:3955",
                    "lang:ru_ru",
                    hasRuPack ? "resourcePacks:[\"vanilla\",\"fabric\",\"file/MajorCraft-RU.zip\"]" : "resourcePacks:[\"vanilla\",\"fabric\"]",
                    "incompatibleResourcePacks:[]",
                    "narrator:0",
                    "narratorHotkey:false",
                    "soundCategory_music:0.25",
                    "skipMultiplayerWarning:true",
                    "joinedFirstServer:true",
                    "realmsNotifications:false",
                    "highContrast:false",
                    "onboardAccessibility:false",
                    "tutorialStep:none",
                    "renderDistance:12",
                    "simulationDistance:8",
                    "maxFps:140",
                    "enableVsync:false",
                    "pauseOnLostFocus:false",
                    "key_key.push_to_talk:key.keyboard.caps.lock",
                    "key_key.voice_chat:key.keyboard.v",
                    "key_key.mute_microphone:key.keyboard.h",
                    "key_key.voice_chat_group:key.keyboard.u",
                    "key_key.disable_voice_chat:key.keyboard.unknown",
                    "key_key.hide_icons:key.keyboard.unknown"
                }) + "\n";
                LauncherConfig.AtomicWriteBytes(optionsPath, LauncherConfig.Utf8NoBom.GetBytes(defaults));
                return;
            }

            try
            {
                var lines = File.ReadAllLines(optionsPath, LauncherConfig.Utf8NoBom).ToList();
                bool changed = false;
                bool foundVersion = false;
                bool versionWasLegacy = false;
                bool onboardWasTrue = false;
                bool foundOnboard = false;
                bool foundPacks = false;
                bool foundTutorial = false;
                bool foundJoined = false;
                bool foundSkipMp = false;
                bool foundNarrator = false;
                bool foundNarratorHotkey = false;
                int langIdx = -1;
                int narratorIdx = -1;
                int narratorHotkeyIdx = -1;

                for (int i = 0; i < lines.Count; i++)
                {
                    if (lines[i].StartsWith("version:", StringComparison.Ordinal))
                    {
                        foundVersion = true;
                        if (!int.TryParse(lines[i].Substring("version:".Length).Trim(), out int ver) || ver < 3955)
                        {
                            lines[i] = "version:3955";
                            versionWasLegacy = true;
                            changed = true;
                        }
                    }
                    else if (lines[i].StartsWith("lang:", StringComparison.Ordinal))
                    {
                        langIdx = i;
                    }
                    else if (lines[i].StartsWith("narrator:", StringComparison.Ordinal))
                    {
                        foundNarrator = true;
                        narratorIdx = i;
                    }
                    else if (lines[i].StartsWith("narratorHotkey:", StringComparison.Ordinal))
                    {
                        foundNarratorHotkey = true;
                        narratorHotkeyIdx = i;
                    }
                    else if (lines[i].StartsWith("onboardAccessibility:", StringComparison.Ordinal))
                    {
                        foundOnboard = true;
                        if (!lines[i].Equals("onboardAccessibility:false", StringComparison.Ordinal))
                        {
                            onboardWasTrue = true;
                            lines[i] = "onboardAccessibility:false";
                            changed = true;
                        }
                    }
                    else if (lines[i].StartsWith("highContrast:true", StringComparison.Ordinal))
                    {
                        lines[i] = "highContrast:false";
                        changed = true;
                    }
                    else if (lines[i].StartsWith("joinedFirstServer:", StringComparison.Ordinal))
                    {
                        foundJoined = true;
                        if (!lines[i].Equals("joinedFirstServer:true", StringComparison.Ordinal))
                        {
                            lines[i] = "joinedFirstServer:true";
                            changed = true;
                        }
                    }
                    else if (lines[i].StartsWith("skipMultiplayerWarning:", StringComparison.Ordinal))
                    {
                        foundSkipMp = true;
                        if (!lines[i].Equals("skipMultiplayerWarning:true", StringComparison.Ordinal))
                        {
                            lines[i] = "skipMultiplayerWarning:true";
                            changed = true;
                        }
                    }
                    else if (lines[i].StartsWith("realmsNotifications:true", StringComparison.Ordinal))
                    {
                        lines[i] = "realmsNotifications:false";
                        changed = true;
                    }
                    else if (lines[i].StartsWith("tutorialStep:", StringComparison.Ordinal))
                    {
                        foundTutorial = true;
                        if (!lines[i].Equals("tutorialStep:none", StringComparison.Ordinal))
                        {
                            lines[i] = "tutorialStep:none";
                            changed = true;
                        }
                    }
                    else if (lines[i].StartsWith("incompatibleResourcePacks:", StringComparison.Ordinal))
                    {
                        if (lines[i].Contains("file/MajorCraft-RU.zip"))
                        {
                            lines[i] = lines[i]
                                .Replace(",\"file/MajorCraft-RU.zip\"", "")
                                .Replace("\"file/MajorCraft-RU.zip\",", "")
                                .Replace("\"file/MajorCraft-RU.zip\"", "");
                            changed = true;
                        }
                    }
                    else if (lines[i].StartsWith("resourcePacks:", StringComparison.Ordinal))
                    {
                        foundPacks = true;
                        string cur = lines[i];
                        if (cur.Contains("\"high_contrast\""))
                        {
                            cur = cur.Replace(",\"high_contrast\"", "").Replace("\"high_contrast\",", "").Replace("\"high_contrast\"", "");
                            lines[i] = cur;
                            changed = true;
                        }
                        if (hasRuPack && !lines[i].Contains("file/MajorCraft-RU.zip"))
                        {
                            string val = lines[i].Substring("resourcePacks:".Length).Trim();
                            if (val.StartsWith("[") && val.EndsWith("]"))
                            {
                                string inner = val.Substring(1, val.Length - 2).Trim();
                                lines[i] = "resourcePacks:[" + (string.IsNullOrEmpty(inner) ? "\"file/MajorCraft-RU.zip\"" : inner + ",\"file/MajorCraft-RU.zip\"") + "]";
                                changed = true;
                            }
                        }
                    }
                }

                bool brokenFirstLaunch = !foundVersion || versionWasLegacy || onboardWasTrue || !foundOnboard;
                if (brokenFirstLaunch)
                {
                    if (langIdx >= 0 && lines[langIdx].Equals("lang:en_us", StringComparison.OrdinalIgnoreCase))
                    {
                        lines[langIdx] = "lang:ru_ru";
                        changed = true;
                    }
                    if (narratorIdx >= 0 && !lines[narratorIdx].Equals("narrator:0", StringComparison.Ordinal))
                    {
                        lines[narratorIdx] = "narrator:0";
                        changed = true;
                    }
                    if (narratorHotkeyIdx >= 0 && !lines[narratorHotkeyIdx].Equals("narratorHotkey:false", StringComparison.Ordinal))
                    {
                        lines[narratorHotkeyIdx] = "narratorHotkey:false";
                        changed = true;
                    }
                }

                if (!foundVersion)
                {
                    lines.Insert(0, "version:3955");
                    changed = true;
                }
                if (!foundOnboard)
                {
                    lines.Add("onboardAccessibility:false");
                    changed = true;
                }
                if (!foundNarrator)
                {
                    lines.Add("narrator:0");
                    changed = true;
                }
                if (!foundNarratorHotkey)
                {
                    lines.Add("narratorHotkey:false");
                    changed = true;
                }
                if (!foundSkipMp)
                {
                    lines.Add("skipMultiplayerWarning:true");
                    changed = true;
                }
                if (!foundJoined)
                {
                    lines.Add("joinedFirstServer:true");
                    changed = true;
                }
                if (!foundTutorial)
                {
                    lines.Add("tutorialStep:none");
                    changed = true;
                }
                if (hasRuPack && !foundPacks)
                {
                    lines.Add("resourcePacks:[\"vanilla\",\"fabric\",\"file/MajorCraft-RU.zip\"]");
                    changed = true;
                }
                var voiceKeys = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    { "key_key.push_to_talk", "key.keyboard.caps.lock" },
                    { "key_key.voice_chat", "key.keyboard.v" },
                    { "key_key.mute_microphone", "key.keyboard.h" },
                    { "key_key.voice_chat_group", "key.keyboard.u" },
                    { "key_key.disable_voice_chat", "key.keyboard.unknown" },
                    { "key_key.hide_icons", "key.keyboard.unknown" }
                };
                foreach (var kv in voiceKeys)
                {
                    string prefix = kv.Key + ":";
                    int idx = lines.FindIndex(l => l.StartsWith(prefix, StringComparison.Ordinal));
                    if (idx < 0)
                    {
                        lines.Add(prefix + kv.Value);
                        changed = true;
                    }
                    else if ((kv.Key == "key_key.mute_microphone" && lines[idx] == prefix + "key.keyboard.m")
                        || (kv.Key == "key_key.voice_chat_group" && (lines[idx] == prefix + "key.keyboard.g" || lines[idx] == prefix + "key.keyboard.j")))
                    {
                        lines[idx] = prefix + kv.Value;
                        changed = true;
                    }
                }
                if (changed)
                    LauncherConfig.AtomicWriteBytes(optionsPath, LauncherConfig.Utf8NoBom.GetBytes(string.Join("\n", lines) + "\n"));
            }
            catch { }
        }

        internal static void ApplyLowEndTuning(string instanceDir, int processorCount, Action<string> log = null)
        {
            if (string.IsNullOrWhiteSpace(instanceDir)) return;
            try
            {
                // 1. Lightweight options.txt defaults for smooth spawn FPS on older/integrated GPUs
                string optionsPath = Path.Combine(instanceDir, "options.txt");
                if (File.Exists(optionsPath))
                {
                    var lines = File.ReadAllLines(optionsPath, LauncherConfig.Utf8NoBom).ToList();
                    var lowEndOpts = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "renderDistance", "8" },
                        { "simulationDistance", "6" },
                        { "entityDistanceScaling", "0.75" },
                        { "graphicsMode", "0" },
                        { "particles", "1" },
                        { "clouds", "\"fast\"" },
                        { "entityShadows", "false" },
                        { "biomeBlendRadius", "1" }
                    };
                    bool changed = false;
                    foreach (var kv in lowEndOpts)
                    {
                        string prefix = kv.Key + ":";
                        int idx = lines.FindIndex(l => l.StartsWith(prefix, StringComparison.Ordinal));
                        if (idx >= 0)
                        {
                            if (!lines[idx].Equals(prefix + kv.Value, StringComparison.Ordinal))
                            {
                                lines[idx] = prefix + kv.Value;
                                changed = true;
                            }
                        }
                        else
                        {
                            lines.Add(prefix + kv.Value);
                            changed = true;
                        }
                    }
                    if (changed)
                        LauncherConfig.AtomicWriteBytes(optionsPath, LauncherConfig.Utf8NoBom.GetBytes(string.Join("\n", lines) + "\n"));
                }

                // 2. Tune Sodium (fast leaves/weather, disable vignette, cap chunk builder threads on <= 4-core CPUs)
                string configDir = Path.Combine(instanceDir, "config");
                Directory.CreateDirectory(configDir);
                string sodiumPath = Path.Combine(configDir, "sodium-options.json");
                int chunkThreads = (processorCount > 0 && processorCount <= 4) ? 1 : 0;
                string sodiumJson = "{\n"
                    + "  \"quality\": {\n"
                    + "    \"weather_quality\": \"FAST\",\n"
                    + "    \"leaves_quality\": \"FAST\",\n"
                    + "    \"enable_vignette\": false\n"
                    + "  },\n"
                    + "  \"advanced\": {\n"
                    + "    \"enable_memory_tracing\": false,\n"
                    + "    \"use_advanced_staging_buffers\": true,\n"
                    + "    \"cpu_render_ahead_limit\": 2\n"
                    + "  },\n"
                    + "  \"performance\": {\n"
                    + "    \"chunk_builder_threads\": " + chunkThreads + ",\n"
                    + "    \"always_defer_chunk_updates\": true,\n"
                    + "    \"animate_only_visible_textures\": true,\n"
                    + "    \"use_entity_culling\": true,\n"
                    + "    \"use_fog_occlusion\": true,\n"
                    + "    \"use_block_face_culling\": true,\n"
                    + "    \"use_no_error_g_l_context\": true\n"
                    + "  },\n"
                    + "  \"notifications\": {\n"
                    + "    \"has_cleared_donation_button\": true,\n"
                    + "    \"has_seen_donation_prompt\": true\n"
                    + "  }\n"
                    + "}\n";
                LauncherConfig.AtomicWriteBytes(sodiumPath, LauncherConfig.Utf8NoBom.GetBytes(sodiumJson));

                // 3. Disable background blur pass on weak iGPUs to keep inventory & spawn menus snappy
                string blurPath = Path.Combine(configDir, "blur.json");
                if (File.Exists(blurPath))
                {
                    string blurRaw = File.ReadAllText(blurPath, LauncherConfig.Utf8NoBom);
                    string updatedBlur = blurRaw
                        .Replace("\"useBlur\": true", "\"useBlur\": false")
                        .Replace("\"blurContainers\": true", "\"blurContainers\": false")
                        .Replace("\"blurBooks\": true", "\"blurBooks\": false")
                        .Replace("\"blurSigns\": true", "\"blurSigns\": false");
                    if (!string.Equals(updatedBlur, blurRaw, StringComparison.Ordinal))
                        LauncherConfig.AtomicWriteBytes(blurPath, LauncherConfig.Utf8NoBom.GetBytes(updatedBlur));
                }

                log?.Invoke("[GPU] Применён лёгкий FPS-профиль для старого/компактного ПК (render=8, Fast графика, Sodium Low-End).");
            }
            catch { }
        }

        private void EnsureDefaultServersDat(string instanceDir, ServerProfile profile)
        {
            string serversPath = Path.Combine(instanceDir, "servers.dat");
            string addr = config.GetEffectiveServerAddress(profile);
            if (string.IsNullOrWhiteSpace(addr)) addr = "world404.ru:25565";
            string serverTitle = "\u00a76\u00a7lМайорКрафт \u00a78\u00b7 \u00a7f" + (profile?.Name ?? "Лёгкий HiTech");
            try
            {
                EnsureServerEntryInServersDat(serversPath, serverTitle, addr);
            }
            catch { }
        }

        /// <summary>
        /// Safely inserts our server into Minecraft's uncompressed NBT servers.dat without erasing other user servers.
        /// </summary>
        public static void EnsureServerEntryInServersDat(string serversPath, string serverName, string serverAddress)
        {
            string hostOnly = ExtractHostFromAddress(serverAddress);
            byte[] existingBytes = File.Exists(serversPath) ? File.ReadAllBytes(serversPath) : null;
            if (existingBytes != null && existingBytes.Length > 16)
            {
                string rawText = Encoding.UTF8.GetString(existingBytes);
                if (rawText.IndexOf(hostOnly, StringComparison.OrdinalIgnoreCase) >= 0)
                    return;

                // Try non-destructive NBT prepend into existing TAG_List "servers"
                byte[] merged = TryPrependServerToNbt(existingBytes, serverName, serverAddress);
                if (merged != null)
                {
                    LauncherConfig.AtomicWriteBytes(serversPath, merged);
                    return;
                }
            }

            // Create fresh servers.dat
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(10); WriteNbtUtf(ms, "");
                ms.WriteByte(9); WriteNbtUtf(ms, "servers");
                ms.WriteByte(10); // list element type = TAG_Compound
                WriteBigEndianInt(ms, 1);
                WriteServerCompoundBody(ms, serverName, serverAddress);
                ms.WriteByte(0); // TAG_End root
                LauncherConfig.AtomicWriteBytes(serversPath, ms.ToArray());
            }
        }

        private static byte[] TryPrependServerToNbt(byte[] nbt, string serverName, string serverAddress)
        {
            try
            {
                // Standard Minecraft servers.dat header: 0x0A 0x00 0x00 0x09 0x00 0x07 "servers" 0x0A <int32 count> <entries...> 0x00
                byte[] marker = new byte[] { 0x09, 0x00, 0x07, (byte)'s', (byte)'e', (byte)'r', (byte)'v', (byte)'e', (byte)'r', (byte)'s', 0x0A };
                int pos = IndexOfBytes(nbt, marker);
                if (pos < 0 || pos + marker.Length + 4 > nbt.Length) return null;

                int countOffset = pos + marker.Length;
                int oldCount = (nbt[countOffset] << 24) | (nbt[countOffset + 1] << 16) | (nbt[countOffset + 2] << 8) | nbt[countOffset + 3];
                if (oldCount < 0 || oldCount > 200) return null;

                using (var ms = new MemoryStream())
                {
                    ms.Write(nbt, 0, countOffset);
                    WriteBigEndianInt(ms, oldCount + 1);
                    WriteServerCompoundBody(ms, serverName, serverAddress);
                    ms.Write(nbt, countOffset + 4, nbt.Length - (countOffset + 4));
                    return ms.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        private static void WriteServerCompoundBody(Stream ms, string name, string ip)
        {
            ms.WriteByte(1); WriteNbtUtf(ms, "acceptTextures"); ms.WriteByte(1);
            ms.WriteByte(1); WriteNbtUtf(ms, "hidden"); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtUtf(ms, "ip"); WriteNbtUtf(ms, ip);
            ms.WriteByte(8); WriteNbtUtf(ms, "name"); WriteNbtUtf(ms, name);
            ms.WriteByte(0); // TAG_End compound
        }

        private static void WriteNbtUtf(Stream ms, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            ms.WriteByte((byte)((b.Length >> 8) & 0xFF));
            ms.WriteByte((byte)(b.Length & 0xFF));
            ms.Write(b, 0, b.Length);
        }

        private static void WriteBigEndianInt(Stream ms, int v)
        {
            ms.WriteByte((byte)((v >> 24) & 0xFF));
            ms.WriteByte((byte)((v >> 16) & 0xFF));
            ms.WriteByte((byte)((v >> 8) & 0xFF));
            ms.WriteByte((byte)(v & 0xFF));
        }

        private static int IndexOfBytes(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j]) { match = false; break; }
                }
                if (match) return i;
            }
            return -1;
        }

        internal static string ExtractHostFromAddress(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) return "";
            string trimmed = address.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                int close = trimmed.IndexOf(']');
                if (close > 1) return trimmed.Substring(1, close - 1);
            }
            int firstColon = trimmed.IndexOf(':');
            int lastColon = trimmed.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon)
                return trimmed.Substring(0, firstColon);
            return trimmed;
        }

        private async Task DownloadBatchAsync(
            List<DownloadItem> items,
            string stageTitle,
            IProgress<ProgressUpdate> progress,
            CancellationToken ct,
            int concurrency = 8)
        {
            int completed = 0;
            int total = items.Count;
            long totalExpectedBytes = items.Sum(x => Math.Max(0L, x.Size));
            long downloadedBytes = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;
            Exception firstFailure = null;

            using (var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (var sem = new SemaphoreSlim(concurrency))
            {
                var tasks = items.Select(async item =>
                {
                    await sem.WaitAsync(batchCts.Token).ConfigureAwait(false);
                    try
                    {
                        await DownloadSingleWithMirrorsAndRetryAsync(item, n =>
                        {
                            long cur = Math.Max(0L, Interlocked.Add(ref downloadedBytes, n));
                            if (n <= 0) return;
                            long ms = sw.ElapsedMilliseconds;
                            long prev = Interlocked.Read(ref lastReportMs);
                            if (ms - prev >= 150 && Interlocked.CompareExchange(ref lastReportMs, ms, prev) == prev)
                            {
                                double speed = ms > 150 ? (cur * 1000.0 / ms) : 0;
                                double eta = (speed > 1024 && totalExpectedBytes > cur) ? (totalExpectedBytes - cur) / speed : -1;
                                double pct = totalExpectedBytes > 0
                                    ? Math.Min(99.5, cur * 100.0 / totalExpectedBytes)
                                    : Math.Min(99.5, Volatile.Read(ref completed) * 100.0 / Math.Max(1, total));
                                progress?.Report(new ProgressUpdate
                                {
                                    StageTitle = stageTitle,
                                    Detail = string.Format("{0} / {1} · {2}", Volatile.Read(ref completed), total, item.Label),
                                    Percent = pct,
                                    SpeedBytesPerSec = speed,
                                    EtaSeconds = eta
                                });
                            }
                        }, batchCts.Token).ConfigureAwait(false);

                        int done = Interlocked.Increment(ref completed);
                        long curBytes = Math.Max(0L, Interlocked.Read(ref downloadedBytes));
                        long elapsed = Math.Max(1, sw.ElapsedMilliseconds);
                        double spd = elapsed > 120 ? (curBytes * 1000.0 / elapsed) : 0;
                        double etaSec = (spd > 1024 && totalExpectedBytes > curBytes) ? (totalExpectedBytes - curBytes) / spd : -1;
                        progress?.Report(new ProgressUpdate
                        {
                            StageTitle = stageTitle,
                            Detail = string.Format("{0} / {1} · {2}", done, total, item.Label),
                            Percent = totalExpectedBytes > 0 ? Math.Min(100.0, curBytes * 100.0 / totalExpectedBytes) : Math.Min(100.0, done * 100.0 / total),
                            SpeedBytesPerSec = spd,
                            EtaSeconds = etaSec
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref firstFailure, ex, null);
                        try { batchCts.Cancel(); } catch { }
                        throw;
                    }
                    finally
                    {
                        sem.Release();
                    }
                }).ToArray();

                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch
                {
                    if (firstFailure != null && !ct.IsCancellationRequested)
                        ExceptionDispatchInfo.Capture(firstFailure).Throw();
                    throw;
                }
            }
        }

        private async Task DownloadSingleWithMirrorsAndRetryAsync(DownloadItem item, Action<long> onBytes, CancellationToken ct)
        {
            Exception lastErr = null;
            string siteOrigin = (config.Bootstrap?.SiteUrl ?? "https://world404.ru").TrimEnd('/');
            var orderedUrls = OrderUrlsWithStickyMirror(item.Urls, preferSiteMirror, siteOrigin);
            bool externalFailed = false;

            for (int uIdx = 0; uIdx < orderedUrls.Count; uIdx++)
            {
                string url = orderedUrls[uIdx];
                if (!IsAllowedDownloadUrl(url)) continue;
                bool isSiteMirror = url.StartsWith(siteOrigin, StringComparison.OrdinalIgnoreCase);
                bool hasFallback = uIdx < orderedUrls.Count - 1;
                int maxAttempts = (!isSiteMirror && hasFallback) ? 1 : 2;

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    string dir = Path.GetDirectoryName(item.Destination);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string tmp = item.Destination + "." + Guid.NewGuid().ToString("N") + ".part";
                    long attemptBytes = 0;
                    try
                    {
                        string computedSha512 = null;
                        string computedSha1 = null;
                        using (var headerCts = (!isSiteMirror && hasFallback)
                            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                            : null)
                        {
                            if (headerCts != null) headerCts.CancelAfter(TimeSpan.FromSeconds(12));
                            CancellationToken headerToken = headerCts != null ? headerCts.Token : ct;
                            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                            using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerToken).ConfigureAwait(false))
                            {
                                resp.EnsureSuccessStatusCode();
                                using (var h512 = !string.IsNullOrWhiteSpace(item.Sha512) ? IncrementalHash.CreateHash(HashAlgorithmName.SHA512) : null)
                                using (var h1 = !string.IsNullOrWhiteSpace(item.Sha1) ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null)
                                using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                using (var output = File.Create(tmp))
                                {
                                    var buf = new byte[65536];
                                    while (true)
                                    {
                                        int n = await ReadWithTimeoutAsync(input, buf, 0, buf.Length, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                                        if (n == 0) break;
                                        h512?.AppendData(buf, 0, n);
                                        h1?.AppendData(buf, 0, n);
                                        await output.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                                        attemptBytes += n;
                                        onBytes?.Invoke(n);
                                    }
                                    if (h512 != null) computedSha512 = BitConverter.ToString(h512.GetHashAndReset()).Replace("-", "");
                                    if (h1 != null) computedSha1 = BitConverter.ToString(h1.GetHashAndReset()).Replace("-", "");
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(item.Sha512) && !string.Equals(computedSha512, item.Sha512.Trim(), StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("SHA-512 не совпал: " + item.Label);
                        if (!string.IsNullOrWhiteSpace(item.Sha1) && !string.Equals(computedSha1, item.Sha1.Trim(), StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("SHA-1 не совпал: " + item.Label);

                        LauncherConfig.AtomicMoveFile(tmp, item.Destination);
                        if (isSiteMirror && externalFailed && !preferSiteMirror)
                        {
                            preferSiteMirror = true;
                            log("[CDN] Внешний CDN медленный/недоступен — переключаем остальные загрузки сразу на зеркало " + siteOrigin);
                        }
                        return;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        if (attemptBytes > 0) onBytes?.Invoke(-attemptBytes);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (attemptBytes > 0) onBytes?.Invoke(-attemptBytes);
                        lastErr = ex;
                        if (!isSiteMirror) externalFailed = true;
                        if (attempt < maxAttempts) await Task.Delay(350 * attempt, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
                    }
                }
                if (hasFallback)
                    log("[CDN] Переключаемся на резервное зеркало для " + item.Label + "…");
            }

            throw new IOException("Не удалось скачать " + item.Label + ": " + (lastErr?.Message ?? "ошибка сети"), lastErr);
        }

        private static async Task<string> GetStringWithCancelAsync(string url, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                byte[] bytes = await ReadHttpBytesWithCapAsync(resp, MaxManifestJsonBytes, url, ct).ConfigureAwait(false);
                return LauncherConfig.Utf8NoBom.GetString(bytes);
            }
        }

        private static async Task<byte[]> GetBytesWithCancelAsync(string url, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                return await ReadHttpBytesWithCapAsync(resp, MaxBinaryFetchBytes, url, ct).ConfigureAwait(false);
            }
        }

        private static void ExtractNatives(IEnumerable<string> jarPaths, string nativesDir, bool cleanFirst)
        {
            if (cleanFirst && Directory.Exists(nativesDir))
            {
                foreach (string f in Directory.GetFiles(nativesDir, "*.dll"))
                    try { File.Delete(f); } catch { }
            }
            Directory.CreateDirectory(nativesDir);

            var jarList = jarPaths.Where(File.Exists).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            var sigSb = new StringBuilder();
            foreach (string j in jarList)
            {
                try
                {
                    var fi = new FileInfo(j);
                    sigSb.Append(Path.GetFileName(j)).Append(':').Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
                }
                catch { }
            }
            string sig = sigSb.ToString();
            string sigPath = Path.Combine(nativesDir, ".natives-sig");
            if (!cleanFirst && File.Exists(sigPath) && Directory.EnumerateFiles(nativesDir, "*.dll").Any())
            {
                try
                {
                    if (string.Equals(File.ReadAllText(sigPath, LauncherConfig.Utf8NoBom).Trim(), sig, StringComparison.Ordinal))
                        return;
                }
                catch { }
            }

            bool allOk = true;
            foreach (string jar in jarList)
            {
                try
                {
                    using (var zip = ZipFile.OpenRead(jar))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            string name = entry.Name;
                            if (string.IsNullOrEmpty(name)) continue;
                            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                            if (entry.FullName.IndexOf("x86/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                entry.FullName.IndexOf("arm64/", StringComparison.OrdinalIgnoreCase) >= 0)
                                continue;
                            string target = LauncherConfig.SafeCombineUnderRoot(nativesDir, name);
                            if (cleanFirst || !File.Exists(target) || new FileInfo(target).Length != entry.Length)
                            {
                                string tmpDll = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                                try
                                {
                                    entry.ExtractToFile(tmpDll, true);
                                    LauncherConfig.AtomicMoveFile(tmpDll, target);
                                }
                                catch
                                {
                                    allOk = false;
                                }
                                finally
                                {
                                    if (File.Exists(tmpDll)) try { File.Delete(tmpDll); } catch { }
                                }
                            }
                        }
                    }
                }
                catch { allOk = false; }
            }
            if (allOk)
            {
                try { LauncherConfig.AtomicWriteBytes(sigPath, LauncherConfig.Utf8NoBom.GetBytes(sig)); } catch { }
            }
        }

        private static void RegisterClasspath(Dictionary<string, string> cpByKey, List<string> order, string key, string path)
        {
            if (!cpByKey.ContainsKey(key)) order.Add(key);
            cpByKey[key] = path;
        }

        private static string MavenCoordKey(string mavenName, string fallbackPath)
        {
            if (string.IsNullOrWhiteSpace(mavenName)) return fallbackPath;
            string[] parts = mavenName.Split(':');
            if (parts.Length >= 4) return parts[0] + ":" + parts[1] + ":" + parts[3];
            if (parts.Length >= 2) return parts[0] + ":" + parts[1];
            return mavenName;
        }

        public static string MavenToPath(string coord)
        {
            if (string.IsNullOrWhiteSpace(coord)) return null;
            string[] parts = coord.Split(':');
            if (parts.Length < 3) return null;
            string group = parts[0].Replace('.', '/');
            string artifact = parts[1];
            string version = parts[2];
            string classifier = parts.Length >= 4 ? "-" + parts[3] : "";
            return string.Format("{0}/{1}/{2}/{1}-{2}{3}.jar", group, artifact, version, classifier);
        }

        private static bool MatchesSha1Bytes(byte[] bytes, string expectedHex)
        {
            if (bytes == null || string.IsNullOrWhiteSpace(expectedHex)) return false;
            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                string actual = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
                return actual.Equals(expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void PruneOldCachedPacks(string packsDir, string keepSha)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(packsDir) || !Directory.Exists(packsDir)) return;
                string keepFile = (keepSha ?? "").Trim().ToLowerInvariant() + ".mrpack";
                var files = Directory.GetFiles(packsDir, "*.mrpack")
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();
                int kept = 0;
                foreach (var fi in files)
                {
                    if (string.Equals(fi.Name, keepFile, StringComparison.OrdinalIgnoreCase))
                    {
                        kept++;
                        continue;
                    }
                    if (kept < 2)
                    {
                        kept++;
                        continue;
                    }
                    try { fi.Delete(); } catch { }
                    try { if (File.Exists(fi.FullName + ".verified")) File.Delete(fi.FullName + ".verified"); } catch { }
                }
            }
            catch { }
        }

        internal static async Task<int> ReadWithTimeoutAsync(Stream stream, byte[] buffer, int offset, int count, TimeSpan timeout, CancellationToken ct)
        {
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var readTask = stream.ReadAsync(buffer, offset, count, timeoutCts.Token);
                var delayTask = Task.Delay(timeout, timeoutCts.Token);
                var completed = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
                if (completed != readTask)
                {
                    timeoutCts.Cancel();
                    _ = readTask.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException("Таймаут чтения данных от сервера загрузки.");
                }
                timeoutCts.Cancel();
                return await readTask.ConfigureAwait(false);
            }
        }

        public static bool RulesAllowWindows(object[] rules)
        {
            if (rules == null || rules.Length == 0) return true;
            bool allow = false;
            foreach (var obj in rules)
            {
                var rule = obj as Dictionary<string, object>;
                if (rule == null) continue;
                string action = GetStr(rule, "action");
                var os = GetDict(rule, "os");
                bool matches = true;
                if (os != null)
                {
                    string osName = GetStr(os, "name");
                    if (!string.IsNullOrWhiteSpace(osName) && !osName.Equals("windows", StringComparison.OrdinalIgnoreCase))
                        matches = false;
                    string osArch = GetStr(os, "arch");
                    if (!string.IsNullOrWhiteSpace(osArch)
                        && !osArch.Equals("x86_64", StringComparison.OrdinalIgnoreCase)
                        && !osArch.Equals("amd64", StringComparison.OrdinalIgnoreCase)
                        && !osArch.Equals("x64", StringComparison.OrdinalIgnoreCase))
                        matches = false;
                }
                if (matches)
                    allow = string.Equals(action, "allow", StringComparison.OrdinalIgnoreCase);
            }
            return allow;
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key) =>
            d != null && d.ContainsKey(key) ? d[key] as Dictionary<string, object> : null;

        private static object[] GetArr(Dictionary<string, object> d, string key) =>
            d != null && d.ContainsKey(key) ? d[key] as object[] : null;

        private static string GetStr(Dictionary<string, object> d, string key) =>
            d != null && d.ContainsKey(key) && d[key] != null ? d[key].ToString() : null;

        private static long GetLong(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return 0;
            return Convert.ToInt64(d[key]);
        }
    }
}
