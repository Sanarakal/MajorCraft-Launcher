using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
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
        private const string MojangManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
        private const string MojangResourcesBase = "https://resources.download.minecraft.net/";
        private const string FabricMetaBase = "https://meta.fabricmc.net/v2/versions/loader/";
        private const string DefaultMavenBase = "https://repo1.maven.org/maven2/";

        private readonly LauncherConfig config;
        private readonly Action<string> log;
        private readonly HttpClient http;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };

        private sealed class DownloadItem
        {
            public string Url;
            public string Destination;
            public string Sha1;
            public string Sha512;
            public long Size;
            public string Label;
        }

        public MinecraftInstaller(LauncherConfig config, Action<string> log)
        {
            this.config = config;
            this.log = log ?? (_ => { });
            var handler = new HttpClientHandler { AllowAutoRedirect = true };
            http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MajorCraftLauncher/2.0");
        }

        public async Task<PreparedGameContext> PrepareAllAsync(ServerProfile profile, IProgress<ProgressUpdate> progress, CancellationToken ct)
        {
            string mcVersion = string.IsNullOrWhiteSpace(profile?.Minecraft) ? "1.21.1" : profile.Minecraft.Trim();
            string fabricVersion = profile?.FabricLoaderVersion ?? "0.20.1";
            string instanceDir = config.GetInstanceDir(profile);

            // Step 2/5: Vanilla Minecraft 1.21.1 metadata + client + libraries + natives
            progress?.Report(new ProgressUpdate
            {
                StageTitle = "Шаг 2/5 · Minecraft " + mcVersion,
                Detail = "Загружаем манифест версии Mojang…",
                Percent = 5
            });
            var vanillaDict = await EnsureVanillaVersionJsonAsync(mcVersion, ct).ConfigureAwait(false);
            var fabricDict = await EnsureFabricProfileJsonAsync(mcVersion, fabricVersion, ct).ConfigureAwait(false);

            var ctx = new PreparedGameContext
            {
                MinecraftVersion = mcVersion,
                FabricVersion = fabricVersion,
                InstanceDir = instanceDir,
                MainClass = GetStr(fabricDict, "mainClass") ?? "net.fabricmc.loader.impl.launch.knot.KnotClient",
                NativesDir = Path.Combine(config.VersionsDir, mcVersion, "natives")
            };
            Directory.CreateDirectory(ctx.NativesDir);

            // Collect downloads for client jar + libraries (Fabric overrides vanilla libs by group:artifact)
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
                libDownloads.Add(new DownloadItem
                {
                    Url = clientUrl,
                    Destination = clientJar,
                    Sha1 = clientSha1,
                    Size = clientSize,
                    Label = "Minecraft " + mcVersion + ".jar"
                });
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
                            string dest = Path.Combine(config.LibrariesDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                            RegisterClasspath(cpByKey, cpOrder, MavenCoordKey(name, relPath), dest);
                            if (!RuntimeManager.MatchesSha1(dest, sha1))
                                libDownloads.Add(new DownloadItem { Url = url, Destination = dest, Sha1 = sha1, Size = size, Label = Path.GetFileName(dest) });
                        }
                    }

                    // Legacy classifiers natives (if present)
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
                                string dest = Path.Combine(config.LibrariesDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                                nativeJarsToExtract.Add(dest);
                                if (!RuntimeManager.MatchesSha1(dest, sha1))
                                    libDownloads.Add(new DownloadItem { Url = url, Destination = dest, Sha1 = sha1, Size = GetLong(nativeArt, "size"), Label = Path.GetFileName(dest) });
                            }
                        }
                    }
                }
            }

            // Fabric libraries (override matching vanilla coordinates, e.g., org.ow2.asm:asm)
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
                    string dest = Path.Combine(config.LibrariesDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                    string sha1 = GetStr(lib, "sha1");
                    RegisterClasspath(cpByKey, cpOrder, MavenCoordKey(name, relPath), dest);
                    bool ok = !string.IsNullOrWhiteSpace(sha1) ? RuntimeManager.MatchesSha1(dest, sha1) : (File.Exists(dest) && new FileInfo(dest).Length > 0);
                    if (!ok)
                    {
                        libDownloads.Add(new DownloadItem
                        {
                            Url = baseUrl + relPath,
                            Destination = dest,
                            Sha1 = sha1,
                            Size = GetLong(lib, "size"),
                            Label = Path.GetFileName(dest)
                        });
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
                log(string.Format("[Install] Скачиваем {0} библиотек Minecraft & Fabric…", libDownloads.Count));
                await DownloadBatchAsync(libDownloads, "Шаг 2/5 · Minecraft " + mcVersion + " и Fabric " + fabricVersion, progress, ct).ConfigureAwait(false);
            }
            else
            {
                log("[Install] Все библиотеки Minecraft и Fabric уже проверены.");
            }

            // Extract any native DLLs from natives-windows jars on classpath as well as classifiers
            foreach (string cpJar in cpByKey.Values)
            {
                if (cpJar.IndexOf("natives-windows", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    cpJar.IndexOf("arm64", StringComparison.OrdinalIgnoreCase) < 0 &&
                    cpJar.IndexOf("x86", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    nativeJarsToExtract.Add(cpJar);
                }
            }
            await Task.Run(() => ExtractNatives(nativeJarsToExtract.Distinct(StringComparer.OrdinalIgnoreCase), ctx.NativesDir), ct).ConfigureAwait(false);

            // Build final classpath: Fabric + Vanilla libraries + client.jar
            foreach (string key in cpOrder)
                ctx.ClasspathJars.Add(cpByKey[key]);
            ctx.ClasspathJars.Add(clientJar);

            // Step 3/5: Assets
            var assetIndexNode = GetDict(vanillaDict, "assetIndex");
            ctx.AssetIndexId = GetStr(assetIndexNode, "id") ?? "17";
            await EnsureAssetsAsync(assetIndexNode, progress, ct).ConfigureAwait(false);

            // Step 4/5: Modpack (.mrpack) + client mods + overrides + options.txt + servers.dat
            await EnsureModpackAsync(profile, instanceDir, progress, ct).ConfigureAwait(false);
            EnsureDefaultOptions(instanceDir);
            EnsureDefaultServersDat(instanceDir, profile);

            return ctx;
        }

        private async Task<Dictionary<string, object>> EnsureVanillaVersionJsonAsync(string mcVersion, CancellationToken ct)
        {
            string versionDir = Path.Combine(config.VersionsDir, mcVersion);
            string jsonPath = Path.Combine(versionDir, mcVersion + ".json");
            if (File.Exists(jsonPath))
            {
                try
                {
                    var cached = json.DeserializeObject(File.ReadAllText(jsonPath, LauncherConfig.Utf8NoBom)) as Dictionary<string, object>;
                    if (cached != null && GetStr(cached, "id") == mcVersion) return cached;
                }
                catch { }
            }

            log("[Install] Загружаем version_manifest_v2.json Mojang…");
            string manifestText = await http.GetStringAsync(MojangManifestUrl).ConfigureAwait(false);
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

            byte[] raw = await http.GetByteArrayAsync(versionUrl).ConfigureAwait(false);
            LauncherConfig.AtomicWriteBytes(jsonPath, raw);
            if (!string.IsNullOrWhiteSpace(versionSha1) && !RuntimeManager.MatchesSha1(jsonPath, versionSha1))
                throw new InvalidDataException("SHA-1 файла версии Minecraft " + mcVersion + " не совпал.");

            return json.DeserializeObject(LauncherConfig.Utf8NoBom.GetString(raw)) as Dictionary<string, object>;
        }

        private async Task<Dictionary<string, object>> EnsureFabricProfileJsonAsync(string mcVersion, string fabricVersion, CancellationToken ct)
        {
            string profileId = "fabric-loader-" + fabricVersion + "-" + mcVersion;
            string jsonPath = Path.Combine(config.VersionsDir, profileId, profileId + ".json");
            if (File.Exists(jsonPath))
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
            byte[] raw = await http.GetByteArrayAsync(url).ConfigureAwait(false);
            LauncherConfig.AtomicWriteBytes(jsonPath, raw);
            return json.DeserializeObject(LauncherConfig.Utf8NoBom.GetString(raw)) as Dictionary<string, object>;
        }

        private async Task EnsureAssetsAsync(Dictionary<string, object> assetIndexNode, IProgress<ProgressUpdate> progress, CancellationToken ct)
        {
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
                byte[] raw = await http.GetByteArrayAsync(indexUrl).ConfigureAwait(false);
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
                if (!File.Exists(dest) || (size > 0 && new FileInfo(dest).Length != size))
                {
                    missing.Add(new DownloadItem
                    {
                        Url = MojangResourcesBase + prefix + "/" + hash,
                        Destination = dest,
                        Sha1 = hash,
                        Size = size,
                        Label = kvp.Key
                    });
                }
            }

            if (missing.Count > 0)
            {
                log(string.Format("[Assets] Загружаем {0} ресурсов Minecraft…", missing.Count));
                await DownloadBatchAsync(missing, "Шаг 3/5 · Ресурсы и звуки", progress, ct, concurrency: 10).ConfigureAwait(false);
            }
            else
            {
                log("[Assets] Все игровые ресурсы и звуки уже на месте.");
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

            // Check bundled packs directory next to exe
            string bundled = Path.Combine(config.AppBaseDir, "packs", sha + ".mrpack");
            if (File.Exists(bundled) && RuntimeManager.MatchesSha256(bundled, sha))
            {
                File.Copy(bundled, cached, true);
                return cached;
            }

            // Download from site
            Uri catalogUri = new Uri(config.Bootstrap.CatalogUrl);
            Uri packUri = new Uri(catalogUri, profile.PackUrl);
            log("[Modpack] Скачиваем сборку " + packUri + "…");
            progress?.Report(new ProgressUpdate
            {
                StageTitle = "Шаг 4/5 · Сборка " + profile.Name,
                Detail = "Скачиваем архив .mrpack…",
                Percent = 10
            });
            byte[] data = await http.GetByteArrayAsync(packUri).ConfigureAwait(false);
            LauncherConfig.AtomicWriteBytes(cached, data);
            if (!RuntimeManager.MatchesSha256(cached, sha))
                throw new InvalidDataException("Контрольная сумма .mrpack не совпадает с каталогом.");
            return cached;
        }

        private async Task EnsureModpackAsync(ServerProfile profile, string instanceDir, IProgress<ProgressUpdate> progress, CancellationToken ct)
        {
            progress?.Report(new ProgressUpdate
            {
                StageTitle = "Шаг 4/5 · Моды «" + profile.Name + "»",
                Detail = "Проверяем состав модпака…",
                Percent = 5
            });

            string mrpackPath = await EnsureMrpackAsync(profile, progress, ct).ConfigureAwait(false);
            string modsDir = Path.Combine(instanceDir, "mods");
            Directory.CreateDirectory(modsDir);

            var modDownloads = new List<DownloadItem>();
            var expectedModFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
                        if (string.IsNullOrWhiteSpace(relPath) || relPath.Contains("..") || Path.IsPathRooted(relPath))
                            continue;

                        string dest = Path.Combine(instanceDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                        if (relPath.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                            expectedModFiles.Add(Path.GetFileName(dest));

                        var hashes = GetDict(f, "hashes");
                        string sha512 = GetStr(hashes, "sha512");
                        string sha1 = GetStr(hashes, "sha1");
                        long size = GetLong(f, "fileSize");

                        bool valid = !string.IsNullOrWhiteSpace(sha512)
                            ? RuntimeManager.MatchesSha512(dest, sha512)
                            : (!string.IsNullOrWhiteSpace(sha1) ? RuntimeManager.MatchesSha1(dest, sha1) : File.Exists(dest));

                        if (!valid)
                        {
                            var dlUrls = GetArr(f, "downloads");
                            string url = dlUrls != null && dlUrls.Length > 0 ? dlUrls[0]?.ToString() : null;
                            if (string.IsNullOrWhiteSpace(url))
                                throw new InvalidDataException("Нет ссылки для загрузки мода " + relPath);
                            modDownloads.Add(new DownloadItem
                            {
                                Url = url,
                                Destination = dest,
                                Sha1 = sha1,
                                Sha512 = sha512,
                                Size = size,
                                Label = Path.GetFileName(dest)
                            });
                        }
                    }
                }

                // Extract overrides and client-overrides
                foreach (var entry in zip.Entries)
                {
                    string fn = entry.FullName.Replace('\\', '/');
                    if (fn.EndsWith("/")) continue;
                    string sub = null;
                    if (fn.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase))
                        sub = fn.Substring("overrides/".Length);
                    else if (fn.StartsWith("client-overrides/", StringComparison.OrdinalIgnoreCase))
                        sub = fn.Substring("client-overrides/".Length);
                    if (string.IsNullOrWhiteSpace(sub) || sub.Contains("..")) continue;
                    string target = Path.Combine(instanceDir, sub.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    // Never clobber user-editable shader/video configs once created,
                    // but always update managed pack configs, localization packs, and tuned shader presets
                    bool overwriteConfig = (sub.StartsWith("config/", StringComparison.OrdinalIgnoreCase)
                            && !sub.Equals("config/iris.properties", StringComparison.OrdinalIgnoreCase)
                            && !sub.Equals("config/sodium-options.json", StringComparison.OrdinalIgnoreCase)
                            && !sub.Equals("config/voicechat/voicechat-client.properties", StringComparison.OrdinalIgnoreCase))
                        || sub.StartsWith("mods/majorcraft-", StringComparison.OrdinalIgnoreCase)
                        || sub.Equals("resourcepacks/MajorCraft-RU.zip", StringComparison.OrdinalIgnoreCase)
                        || sub.EndsWith(".zip.txt", StringComparison.OrdinalIgnoreCase);
                    if (!File.Exists(target) || overwriteConfig)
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

            // Clean up old managed mods that are no longer in the pack
            string managedMarker = Path.Combine(instanceDir, ".managed-mods.txt");
            if (File.Exists(managedMarker))
            {
                foreach (string oldMod in File.ReadAllLines(managedMarker, LauncherConfig.Utf8NoBom))
                {
                    if (!string.IsNullOrWhiteSpace(oldMod) && !expectedModFiles.Contains(oldMod.Trim()))
                    {
                        string oldPath = Path.Combine(modsDir, oldMod.Trim());
                        try { if (File.Exists(oldPath)) File.Delete(oldPath); } catch { }
                    }
                }
            }
            LauncherConfig.AtomicWriteBytes(managedMarker, LauncherConfig.Utf8NoBom.GetBytes(string.Join("\n", expectedModFiles)));

            if (modDownloads.Count > 0)
            {
                log(string.Format("[Modpack] Скачиваем {0} модов сборки…", modDownloads.Count));
                await DownloadBatchAsync(modDownloads, "Шаг 4/5 · Моды «" + profile.Name + "»", progress, ct, concurrency: 4).ConfigureAwait(false);
            }
            else
            {
                log("[Modpack] Все моды сборки проверены и актуальны.");
            }
        }

        private static void EnsureDefaultOptions(string instanceDir)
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
                    "key_key.voice_chat_group:key.keyboard.j",
                    "key_key.disable_voice_chat:key.keyboard.unknown",
                    "key_key.hide_icons:key.keyboard.unknown"
                }) + "\n";
                LauncherConfig.AtomicWriteBytes(optionsPath, LauncherConfig.Utf8NoBom.GetBytes(defaults));
                return;
            }

            // Ensure Russian UI + MajorCraft-RU.zip localization pack are enabled on existing installs
            try
            {
                var lines = File.ReadAllLines(optionsPath, LauncherConfig.Utf8NoBom).ToList();
                bool changed = false;
                bool foundPacks = false;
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
                    { "key_key.voice_chat_group", "key.keyboard.j" },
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
                        || (kv.Key == "key_key.voice_chat_group" && lines[idx] == prefix + "key.keyboard.g"))
                    {
                        lines[idx] = prefix + kv.Value;
                        changed = true;
                    }
                }
                if (changed)
                {
                    LauncherConfig.AtomicWriteBytes(optionsPath, LauncherConfig.Utf8NoBom.GetBytes(string.Join("\n", lines) + "\n"));
                }
            }
            catch { }
        }

        private void EnsureDefaultServersDat(string instanceDir, ServerProfile profile)
        {
            string serversPath = Path.Combine(instanceDir, "servers.dat");
            string addr = config.GetEffectiveServerAddress(profile);
            if (string.IsNullOrWhiteSpace(addr)) addr = "world404.ru:25565";
            string hostOnly = addr.Contains(":") ? addr.Substring(0, addr.IndexOf(':')) : addr;
            try
            {
                if (File.Exists(serversPath) && new FileInfo(serversPath).Length > 16)
                {
                    string rawText = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(serversPath));
                    if (rawText.IndexOf(hostOnly, StringComparison.OrdinalIgnoreCase) >= 0)
                        return;
                }
                using (var ms = new MemoryStream())
                {
                    Action<string> writeUtf = s =>
                    {
                        byte[] b = System.Text.Encoding.UTF8.GetBytes(s);
                        ms.WriteByte((byte)((b.Length >> 8) & 0xFF));
                        ms.WriteByte((byte)(b.Length & 0xFF));
                        ms.Write(b, 0, b.Length);
                    };
                    ms.WriteByte(10); writeUtf("");
                    ms.WriteByte(9); writeUtf("servers");
                    ms.WriteByte(10);
                    ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(1);
                    ms.WriteByte(1); writeUtf("acceptTextures"); ms.WriteByte(1);
                    ms.WriteByte(1); writeUtf("hidden"); ms.WriteByte(0);
                    ms.WriteByte(8); writeUtf("ip"); writeUtf(addr);
                    ms.WriteByte(8); writeUtf("name"); writeUtf("\u00a76\u00a7lМайорКрафт \u00a78\u00b7 \u00a7fЛёгкий HiTech");
                    ms.WriteByte(0);
                    ms.WriteByte(0);
                    LauncherConfig.AtomicWriteBytes(serversPath, ms.ToArray());
                }
            }
            catch { }
        }

        private async Task DownloadBatchAsync(List<DownloadItem> items, string stageTitle, IProgress<ProgressUpdate> progress, CancellationToken ct, int concurrency = 8)
        {
            int completed = 0;
            int total = items.Count;
            using (var sem = new SemaphoreSlim(concurrency))
            {
                var tasks = items.Select(async item =>
                {
                    await sem.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await DownloadSingleWithRetryAsync(item, ct).ConfigureAwait(false);
                        int done = Interlocked.Increment(ref completed);
                        progress?.Report(new ProgressUpdate
                        {
                            StageTitle = stageTitle,
                            Detail = string.Format("{0} / {1} · {2}", done, total, item.Label),
                            Percent = Math.Min(100.0, done * 100.0 / total)
                        });
                    }
                    finally
                    {
                        sem.Release();
                    }
                }).ToArray();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }

        private async Task DownloadSingleWithRetryAsync(DownloadItem item, CancellationToken ct)
        {
            Exception lastErr = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string dir = Path.GetDirectoryName(item.Destination);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string tmp = item.Destination + "." + Guid.NewGuid().ToString("N") + ".part";
                    try
                    {
                        using (var resp = await http.GetAsync(item.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                        {
                            resp.EnsureSuccessStatusCode();
                            using (var input = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var output = File.Create(tmp))
                                await input.CopyToAsync(output, 65536, ct).ConfigureAwait(false);
                        }

                        if (!string.IsNullOrWhiteSpace(item.Sha512) && !RuntimeManager.MatchesSha512(tmp, item.Sha512))
                            throw new InvalidDataException("SHA-512 не совпал: " + item.Label);
                        if (!string.IsNullOrWhiteSpace(item.Sha1) && !RuntimeManager.MatchesSha1(tmp, item.Sha1))
                            throw new InvalidDataException("SHA-1 не совпал: " + item.Label);

                        if (File.Exists(item.Destination)) File.Replace(tmp, item.Destination, null);
                        else File.Move(tmp, item.Destination);
                        return;
                    }
                    finally
                    {
                        if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    lastErr = ex;
                    if (attempt < 3) await Task.Delay(500 * attempt, ct).ConfigureAwait(false);
                }
            }
            throw new IOException("Не удалось скачать " + item.Label + ": " + (lastErr?.Message ?? "ошибка сети"), lastErr);
        }

        private static void ExtractNatives(IEnumerable<string> jarPaths, string nativesDir)
        {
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
                            string target = Path.Combine(nativesDir, name);
                            if (!File.Exists(target) || new FileInfo(target).Length != entry.Length)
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
