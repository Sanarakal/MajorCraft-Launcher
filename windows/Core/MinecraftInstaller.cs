using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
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
        private const int CurrentConfigRev = 2;
        private const string MojangManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
        private const string MojangResourcesBase = "https://resources.download.minecraft.net/";
        private const string FabricMetaBase = "https://meta.fabricmc.net/v2/versions/loader/";
        private const string DefaultMavenBase = "https://repo1.maven.org/maven2/";

        private static readonly HttpClient Http = CreateHttpClient();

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
            var handler = new HttpClientHandler { AllowAutoRedirect = true };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MajorCraftLauncher/" + UpdaterService.GetCurrentVersionString());
            return client;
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
            string fabricVersion = profile?.FabricLoaderVersion ?? "0.20.1";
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

            var ctx = new PreparedGameContext
            {
                MinecraftVersion = mcVersion,
                FabricVersion = fabricVersion,
                InstanceDir = instanceDir,
                MainClass = GetStr(fabricDict, "mainClass") ?? "net.fabricmc.loader.impl.launch.knot.KnotClient",
                NativesDir = Path.Combine(config.VersionsDir, mcVersion, "natives")
            };
            Directory.CreateDirectory(ctx.NativesDir);

            var libDownloads = new List<DownloadItem>();
            var nativeJarsToExtract = new List<string>();
            var cpByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var cpOrder = new List<string>();

            // Client JAR
            string clientJar = Path.Combine(config.VersionsDir, mcVersion, mcVersion + ".jar");
            var downloadsNode = GetDict(vanillaDict, "downloads");
            var clientNode = GetDict(downloadsNode, "client");
            string clientUrl = GetStr(clientNode, "url");
            string clientSha1 = GetStr(clientNode, "sha1");
            long clientSize = GetLong(clientNode, "size");
            if (!RuntimeManager.MatchesSha1(clientJar, clientSha1))
            {
                var item = new DownloadItem
                {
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
                            if (!RuntimeManager.MatchesSha1(dest, sha1))
                            {
                                var item = new DownloadItem { Destination = dest, Sha1 = sha1, Size = size, Label = Path.GetFileName(dest) };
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
                                if (!RuntimeManager.MatchesSha1(dest, sha1))
                                {
                                    var item = new DownloadItem { Destination = dest, Sha1 = sha1, Size = GetLong(nativeArt, "size"), Label = Path.GetFileName(dest) };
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
                    bool ok = !string.IsNullOrWhiteSpace(sha1)
                        ? RuntimeManager.MatchesSha1(dest, sha1)
                        : (File.Exists(dest) && new FileInfo(dest).Length > 0);
                    if (!ok)
                    {
                        var item = new DownloadItem
                        {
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

            // Fabric extra JVM args
            var fabricArgs = GetDict(fabricDict, "arguments");
            var fabricJvm = GetArr(fabricArgs, "jvm");
            if (fabricJvm != null)
            {
                foreach (var item in fabricJvm)
                {
                    if (item is string s && !string.IsNullOrWhiteSpace(s))
                        ctx.ExtraJvmArgs.Add(s);
                }
            }

            if (libDownloads.Count > 0)
            {
                log(string.Format("[Install] Скачиваем {0} библиотек Minecraft и Fabric…", libDownloads.Count));
                await DownloadBatchAsync(libDownloads, "Шаг 2/5 · Minecraft " + mcVersion + " и Fabric " + fabricVersion, progress, ct, concurrency: 6).ConfigureAwait(false);
            }
            else
            {
                log("[Install] Все библиотеки Minecraft и Fabric проверены.");
            }

            // Extract native DLLs (on forceRepair clean old natives first)
            foreach (string cpJar in cpByKey.Values)
            {
                if (cpJar.IndexOf("natives-windows", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    cpJar.IndexOf("arm64", StringComparison.OrdinalIgnoreCase) < 0 &&
                    cpJar.IndexOf("x86", StringComparison.OrdinalIgnoreCase) < 0)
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
            await EnsureModpackAsync(profile, instanceDir, gpu, forceRepair, progress, ct).ConfigureAwait(false);
            EnsureDefaultOptions(instanceDir);
            EnsureDefaultServersDat(instanceDir, profile);

            // Apply chosen/auto graphics preset safely to iris.properties
            string effectivePreset = GpuService.ResolveEffectivePreset(config.Preferences.GraphicsPreset, gpu);
            GpuService.ApplyIrisPreset(instanceDir, effectivePreset, log);

            return ctx;
        }

        private async Task<Dictionary<string, object>> EnsureVanillaVersionJsonAsync(string mcVersion, bool forceRefresh, CancellationToken ct)
        {
            var json = CreateJson();
            string versionDir = Path.Combine(config.VersionsDir, mcVersion);
            string jsonPath = Path.Combine(versionDir, mcVersion + ".json");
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

            byte[] raw = await GetBytesWithCancelAsync(versionUrl, ct).ConfigureAwait(false);
            LauncherConfig.AtomicWriteBytes(jsonPath, raw);
            if (!string.IsNullOrWhiteSpace(versionSha1) && !RuntimeManager.MatchesSha1(jsonPath, versionSha1))
                throw new InvalidDataException("SHA-1 файла версии Minecraft " + mcVersion + " не совпал.");

            return json.DeserializeObject(LauncherConfig.Utf8NoBom.GetString(raw)) as Dictionary<string, object>;
        }

        private async Task<Dictionary<string, object>> EnsureFabricProfileJsonAsync(string mcVersion, string fabricVersion, bool forceRefresh, CancellationToken ct)
        {
            var json = CreateJson();
            string profileId = "fabric-loader-" + fabricVersion + "-" + mcVersion;
            string jsonPath = Path.Combine(config.VersionsDir, profileId, profileId + ".json");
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
            string indexId = GetStr(assetIndexNode, "id") ?? "17";
            string indexUrl = GetStr(assetIndexNode, "url");
            string indexSha1 = GetStr(assetIndexNode, "sha1");

            string indexesDir = Path.Combine(config.AssetsDir, "indexes");
            string objectsDir = Path.Combine(config.AssetsDir, "objects");
            Directory.CreateDirectory(indexesDir);
            Directory.CreateDirectory(objectsDir);

            string indexPath = Path.Combine(indexesDir, indexId + ".json");
            if (!RuntimeManager.MatchesSha1(indexPath, indexSha1))
            {
                progress?.Report(new ProgressUpdate
                {
                    StageTitle = "Шаг 3/5 · Ресурсы и звуки",
                    Detail = "Загружаем индекс ассетов " + indexId + "…",
                    Percent = 5
                });
                byte[] raw = await GetBytesWithCancelAsync(indexUrl, ct).ConfigureAwait(false);
                LauncherConfig.AtomicWriteBytes(indexPath, raw);
            }

            var indexDict = json.DeserializeObject(File.ReadAllText(indexPath, LauncherConfig.Utf8NoBom)) as Dictionary<string, object>;
            var objects = GetDict(indexDict, "objects");
            if (objects == null) return;

            var missing = new List<DownloadItem>();
            foreach (var kvp in objects)
            {
                var entry = kvp.Value as Dictionary<string, object>;
                string hash = GetStr(entry, "hash");
                long size = GetLong(entry, "size");
                if (string.IsNullOrWhiteSpace(hash) || hash.Length < 4) continue;
                string prefix = hash.Substring(0, 2);
                string dest = Path.Combine(objectsDir, prefix, hash);
                bool ok = File.Exists(dest)
                    && (size <= 0 || new FileInfo(dest).Length == size)
                    && (!verifyHashes || RuntimeManager.MatchesSha1(dest, hash));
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
                    missing.Add(item);
                }
            }

            if (missing.Count > 0)
            {
                log(string.Format("[Assets] Загружаем {0} ресурсов Minecraft…", missing.Count));
                await DownloadBatchAsync(missing, "Шаг 3/5 · Ресурсы и звуки", progress, ct, concurrency: 10).ConfigureAwait(false);
            }
            else
            {
                log("[Assets] Все игровые ресурсы и звуки проверены.");
            }
        }

        public async Task<string> EnsureMrpackAsync(ServerProfile profile, IProgress<ProgressUpdate> progress, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(profile?.PackSha256))
                throw new InvalidOperationException("В каталоге не указан SHA-256 сборки.");

            string sha = profile.PackSha256.Trim().ToLowerInvariant();
            string cached = Path.Combine(config.PacksCacheDir, sha + ".mrpack");
            if (RuntimeManager.MatchesSha256(cached, sha))
                return cached;

            string bundled = Path.Combine(config.AppBaseDir, "packs", sha + ".mrpack");
            if (File.Exists(bundled) && RuntimeManager.MatchesSha256(bundled, sha))
            {
                File.Copy(bundled, cached, true);
                return cached;
            }

            Uri catalogUri = new Uri(config.Bootstrap.CatalogUrl);
            Uri packUri = new Uri(catalogUri, profile.PackUrl);
            log("[Modpack] Скачиваем сборку " + packUri + "…");
            string tmp = cached + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, packUri))
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? 0;
                    var sw = Stopwatch.StartNew();
                    long received = 0;
                    long lastMs = 0;
                    using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = File.Create(tmp))
                    {
                        var buf = new byte[65536];
                        while (true)
                        {
                            int n = await input.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                            if (n == 0) break;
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
                    }
                }

                if (!RuntimeManager.MatchesSha256(tmp, sha))
                    throw new InvalidDataException("Контрольная сумма .mrpack не совпадает с каталогом.");

                LauncherConfig.AtomicMoveFile(tmp, cached);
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
                    if (!string.IsNullOrWhiteSpace(u) && !urls.Contains(u, StringComparer.OrdinalIgnoreCase))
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

                if (!string.IsNullOrWhiteSpace(mirrorUrl) && !urls.Contains(mirrorUrl, StringComparer.OrdinalIgnoreCase))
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

        private async Task EnsureModpackAsync(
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

            using (var zip = ZipFile.OpenRead(mrpackPath))
            {
                var idxEntry = zip.GetEntry("modrinth.index.json");
                if (idxEntry == null)
                    throw new InvalidDataException("В .mrpack отсутствует modrinth.index.json.");

                string idxText;
                using (var sr = new StreamReader(idxEntry.Open(), LauncherConfig.Utf8NoBom))
                    idxText = sr.ReadToEnd();

                var manifest = json.DeserializeObject(idxText) as Dictionary<string, object>;
                var files = GetArr(manifest, "files");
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

                        bool valid = false;
                        if (!forceRepair && verifyCache.IsMatch(relPath, dest, sha512, sha1))
                        {
                            valid = true;
                            cacheHits++;
                        }
                        else
                        {
                            valid = !string.IsNullOrWhiteSpace(sha512)
                                ? RuntimeManager.MatchesSha512(dest, sha512)
                                : (!string.IsNullOrWhiteSpace(sha1) ? RuntimeManager.MatchesSha1(dest, sha1) : File.Exists(dest));
                            if (valid)
                            {
                                verifyCache.Record(relPath, dest, sha512, sha1);
                                verifyCacheDirty = true;
                            }
                        }

                        if (!valid)
                        {
                            var dlArr = GetArr(f, "downloads");
                            var primaryUrls = dlArr != null ? dlArr.Select(x => x?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)) : Enumerable.Empty<string>();
                            var urls = BuildDualMirrorUrls(relPath, primaryUrls, siteOrigin);
                            if (urls.Count == 0)
                                throw new InvalidDataException("Нет ссылки для загрузки мода " + relPath);
                            modDownloads.Add(new DownloadItem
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
                }

                // Extract overrides and client-overrides with Zip-Slip protection & user-friendly config policy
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
                    bool isFirstInstallOnly = sub.Equals("config/iris.properties", StringComparison.OrdinalIgnoreCase)
                        || sub.Equals("config/sodium-options.json", StringComparison.OrdinalIgnoreCase)
                        || sub.Equals("config/voicechat/voicechat-client.properties", StringComparison.OrdinalIgnoreCase)
                        || sub.Equals("servers.dat", StringComparison.OrdinalIgnoreCase)
                        || sub.StartsWith("config/xaero/", StringComparison.OrdinalIgnoreCase)
                        || sub.Equals("config/jade/jade.json", StringComparison.OrdinalIgnoreCase)
                        || sub.Equals("config/emi.css", StringComparison.OrdinalIgnoreCase)
                        || sub.EndsWith(".zip.txt", StringComparison.OrdinalIgnoreCase);

                    bool shouldWrite = !File.Exists(target)
                        || alwaysSyncManaged
                        || (isPackOrRevUpdated && !isFirstInstallOnly && sub.StartsWith("config/", StringComparison.OrdinalIgnoreCase));

                    if (shouldWrite)
                    {
                        using (var src = entry.Open())
                        using (var ms = new MemoryStream())
                        {
                            src.CopyTo(ms);
                            LauncherConfig.AtomicWriteBytes(target, ms.ToArray());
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
                    string oldPath = Path.Combine(modsDir, oldMod);
                    try
                    {
                        if (File.Exists(oldPath))
                        {
                            File.Delete(oldPath);
                            log("[Modpack] Удалён устаревший мод: " + oldMod);
                        }
                    }
                    catch { }
                }
            }

            var newState = new PackInstanceState
            {
                PackVersion = profile.PackVersion,
                PackSha256 = profile.PackSha256,
                ConfigRev = CurrentConfigRev,
                ManagedMods = expectedModFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
                InitialGraphicsApplied = true
            };
            LauncherConfig.WriteJson(statePath, newState);
            LauncherConfig.AtomicWriteBytes(legacyMarker, LauncherConfig.Utf8NoBom.GetBytes(string.Join("\n", newState.ManagedMods)));

            if (modDownloads.Count > 0)
            {
                log(string.Format("[Modpack] Скачиваем {0} файлов сборки (Dual-Mirror CDN)…", modDownloads.Count));
                await DownloadBatchAsync(modDownloads, "Шаг 4/5 · Моды «" + profile.Name + "»", progress, ct, concurrency: 4).ConfigureAwait(false);
                foreach (var dl in modDownloads)
                {
                    if (!string.IsNullOrWhiteSpace(dl.RelPath))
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
            if (verifyCacheDirty)
            {
                try { verifyCache.Save(verifyCachePath); } catch { }
            }
        }

        internal static void EnsureDefaultOptions(string instanceDir)
        {
            string optionsPath = Path.Combine(instanceDir, "options.txt");
            bool hasRuPack = File.Exists(Path.Combine(instanceDir, "resourcepacks", "MajorCraft-RU.zip"));
            if (!File.Exists(optionsPath))
            {
                string defaults = string.Join("\n", new[]
                {
                    "lang:ru_ru",
                    hasRuPack ? "resourcePacks:[\"vanilla\",\"fabric\",\"file/MajorCraft-RU.zip\"]" : "resourcePacks:[\"vanilla\",\"fabric\"]",
                    "soundCategory_music:0.25",
                    "skipMultiplayerWarning:true",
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
                bool foundPacks = false;
                bool foundTutorial = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    if (lines[i].StartsWith("highContrast:true", StringComparison.Ordinal))
                    {
                        lines[i] = "highContrast:false";
                        changed = true;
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
            string hostOnly = serverAddress.Contains(":") ? serverAddress.Substring(0, serverAddress.IndexOf(':')) : serverAddress;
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
                            long cur = Interlocked.Add(ref downloadedBytes, n);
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
                        long curBytes = Interlocked.Read(ref downloadedBytes);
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
                    catch
                    {
                        try { batchCts.Cancel(); } catch { }
                        throw;
                    }
                    finally
                    {
                        sem.Release();
                    }
                }).ToArray();

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }

        private async Task DownloadSingleWithMirrorsAndRetryAsync(DownloadItem item, Action<int> onBytes, CancellationToken ct)
        {
            Exception lastErr = null;
            string siteOrigin = (config.Bootstrap?.SiteUrl ?? "https://world404.ru").TrimEnd('/');
            var orderedUrls = OrderUrlsWithStickyMirror(item.Urls, preferSiteMirror, siteOrigin);
            bool externalFailed = false;

            for (int uIdx = 0; uIdx < orderedUrls.Count; uIdx++)
            {
                string url = orderedUrls[uIdx];
                bool isSiteMirror = url.StartsWith(siteOrigin, StringComparison.OrdinalIgnoreCase);
                bool hasFallback = uIdx < orderedUrls.Count - 1;
                int maxAttempts = (!isSiteMirror && hasFallback) ? 1 : 2;

                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    string dir = Path.GetDirectoryName(item.Destination);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string tmp = item.Destination + "." + Guid.NewGuid().ToString("N") + ".part";
                    try
                    {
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
                                using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                using (var output = File.Create(tmp))
                                {
                                    var buf = new byte[65536];
                                    while (true)
                                    {
                                        int n = await input.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                                        if (n == 0) break;
                                        await output.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                                        onBytes?.Invoke(n);
                                    }
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(item.Sha512) && !RuntimeManager.MatchesSha512(tmp, item.Sha512))
                            throw new InvalidDataException("SHA-512 не совпал: " + item.Label);
                        if (!string.IsNullOrWhiteSpace(item.Sha1) && !RuntimeManager.MatchesSha1(tmp, item.Sha1))
                            throw new InvalidDataException("SHA-1 не совпал: " + item.Label);

                        LauncherConfig.AtomicMoveFile(tmp, item.Destination);
                        if (isSiteMirror && externalFailed && !preferSiteMirror)
                        {
                            preferSiteMirror = true;
                            log("[CDN] Внешний CDN медленный/недоступен — переключаем остальные загрузки сразу на зеркало " + siteOrigin);
                        }
                        return;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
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
            using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        private static async Task<byte[]> GetBytesWithCancelAsync(string url, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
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

            foreach (string jar in jarPaths)
            {
                if (!File.Exists(jar)) continue;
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
                                try { entry.ExtractToFile(target, true); } catch { }
                            }
                        }
                    }
                }
                catch { }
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
                    if (!string.IsNullOrWhiteSpace(osArch) && osArch.Equals("x86", StringComparison.OrdinalIgnoreCase))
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
