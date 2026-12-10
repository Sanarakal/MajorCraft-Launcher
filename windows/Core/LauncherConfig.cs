using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MajorCraftLauncher.Core
{
    public enum PackInstallState
    {
        NotInstalled = 0,
        UpdateAvailable = 1,
        UpToDate = 2
    }

    public sealed class PackStatusInfo
    {
        public PackInstallState State { get; set; }
        public string InstalledVersion { get; set; }
        public string LatestVersion { get; set; }
    }

    public sealed class LauncherConfig
    {
        public static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public string AppBaseDir { get; }
        public string DataDir { get; }
        public string RuntimeDir { get; }
        public string AssetsDir { get; }
        public string LibrariesDir { get; }
        public string VersionsDir { get; }
        public string InstancesDir { get; }
        public string PacksCacheDir { get; }
        public string LogsDir { get; }

        public LauncherBootstrapConfig Bootstrap { get; private set; }
        public ServerCatalog Catalog { get; private set; }
        public UserPreferences Preferences { get; private set; }

        private string PreferencesPath => Path.Combine(DataDir, "preferences.json");
        private string LegacySessionPath => Path.Combine(DataDir, "session.json");
        private string AccountsPath => Path.Combine(DataDir, "accounts.json");
        private string CachedCatalogPath => Path.Combine(DataDir, "catalog-cache.json");
        private readonly object accountsLock = new object();

        public LauncherConfig(string customDataDir = null)
        {
            AppBaseDir = AppDomain.CurrentDomain.BaseDirectory;
            string envDir = Environment.GetEnvironmentVariable("MAJORCRAFT_DATA_DIR")
                ?? Environment.GetEnvironmentVariable("VOXELGATE_DATA_DIR");
            DataDir = !string.IsNullOrWhiteSpace(customDataDir)
                ? Path.GetFullPath(customDataDir)
                : (!string.IsNullOrWhiteSpace(envDir) && Path.IsPathRooted(envDir)
                    ? Path.GetFullPath(envDir)
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MajorCraft"));

            RuntimeDir = Path.Combine(DataDir, "runtime");
            AssetsDir = Path.Combine(DataDir, "assets");
            LibrariesDir = Path.Combine(DataDir, "libraries");
            VersionsDir = Path.Combine(DataDir, "versions");
            InstancesDir = Path.Combine(DataDir, "instances");
            PacksCacheDir = Path.Combine(DataDir, "packs");
            LogsDir = Path.Combine(DataDir, "logs");

            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(RuntimeDir);
            Directory.CreateDirectory(AssetsDir);
            Directory.CreateDirectory(LibrariesDir);
            Directory.CreateDirectory(VersionsDir);
            Directory.CreateDirectory(InstancesDir);
            Directory.CreateDirectory(PacksCacheDir);
            Directory.CreateDirectory(LogsDir);

            Bootstrap = LoadBootstrap();
            Catalog = LoadInitialCatalog();
            Preferences = LoadPreferences();
        }

        public ServerProfile GetSelectedProfile()
        {
            if (Catalog?.Profiles == null || Catalog.Profiles.Length == 0)
                Catalog = CreateFallbackCatalog();
            string wanted = Preferences?.SelectedProfileId;
            if (!string.IsNullOrWhiteSpace(wanted))
            {
                var match = Catalog.Profiles.FirstOrDefault(p =>
                    string.Equals(p.Id, wanted, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }
            return Catalog.Profiles[0];
        }

        public string GetInstanceDir(ServerProfile profile)
        {
            string id = string.IsNullOrWhiteSpace(profile?.Id) ? "hitech" : profile.Id.Trim();
            string dir = SafeCombineUnderRoot(InstancesDir, id);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public PackStatusInfo GetPackInstallStatus(ServerProfile profile)
        {
            string latestVer = profile?.PackVersion ?? "";
            string expectedSha = (profile?.PackSha256 ?? "").Trim();
            if (profile == null)
            {
                return new PackStatusInfo { State = PackInstallState.NotInstalled, LatestVersion = latestVer };
            }
            try
            {
                string id = string.IsNullOrWhiteSpace(profile.Id) ? "hitech" : profile.Id.Trim();
                string instanceDir = SafeCombineUnderRoot(InstancesDir, id);
                string statePath = Path.Combine(instanceDir, ".pack-state.json");
                if (!File.Exists(statePath))
                {
                    return new PackStatusInfo { State = PackInstallState.NotInstalled, LatestVersion = latestVer };
                }
                var state = ReadJson<PackInstanceState>(statePath);
                if (state == null || string.IsNullOrWhiteSpace(state.PackSha256))
                {
                    return new PackStatusInfo { State = PackInstallState.NotInstalled, LatestVersion = latestVer };
                }
                bool matches = !string.IsNullOrWhiteSpace(expectedSha)
                    && string.Equals(state.PackSha256.Trim(), expectedSha, StringComparison.OrdinalIgnoreCase);
                return new PackStatusInfo
                {
                    State = matches ? PackInstallState.UpToDate : PackInstallState.UpdateAvailable,
                    InstalledVersion = state.PackVersion ?? "",
                    LatestVersion = latestVer
                };
            }
            catch
            {
                return new PackStatusInfo { State = PackInstallState.NotInstalled, LatestVersion = latestVer };
            }
        }

        public static string BuildPortalUrl(string siteUrl, string relativePath)
        {
            string origin = string.IsNullOrWhiteSpace(siteUrl) ? "https://world404.ru" : siteUrl.Trim().TrimEnd('/');
            if (!origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !origin.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                origin = "https://world404.ru";
            }
            string rel = (relativePath ?? "").Trim();
            if (string.IsNullOrEmpty(rel)) return origin;
            if (!rel.StartsWith("/")) rel = "/" + rel;
            return origin + rel;
        }

        public static string BuildPlayerPassportUrl(string siteUrl, string username)
        {
            string nick = (username ?? "").Trim();
            if (string.IsNullOrEmpty(nick)) return BuildPortalUrl(siteUrl, "/cabinet");
            return BuildPortalUrl(siteUrl, "/player/" + Uri.EscapeDataString(nick));
        }

        public static bool TryValidateWindowSize(string widthText, string heightText, out int width, out int height)
        {
            width = 1280;
            height = 720;
            if (!int.TryParse((widthText ?? "").Trim(), out int w)) return false;
            if (!int.TryParse((heightText ?? "").Trim(), out int h)) return false;
            if (w < 854 || w > 7680 || h < 480 || h > 4320) return false;
            width = w;
            height = h;
            return true;
        }

        public string GetEffectiveServerAddress(ServerProfile profile)
        {
            if (!string.IsNullOrWhiteSpace(Preferences?.CustomServerAddress))
                return Preferences.CustomServerAddress.Trim();
            if (!string.IsNullOrWhiteSpace(profile?.Address))
                return profile.Address.Trim();
            return "world404.ru:25565";
        }

        public string GetAuthlibUrl(ServerProfile profile)
        {
            if (!string.IsNullOrWhiteSpace(profile?.AuthlibInjectorUrl))
                return profile.AuthlibInjectorUrl.Trim().TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(Bootstrap?.AuthlibInjectorUrl))
                return Bootstrap.AuthlibInjectorUrl.Trim().TrimEnd('/');
            return "https://world404.ru/api/authlib-injector";
        }

        public int GetRecommendedRamMb()
        {
            ulong totalMb = GetTotalPhysicalMemoryMb();
            if (totalMb >= 15000) return 4096;
            if (totalMb >= 7500) return 3072;
            return 2048;
        }

        public int GetEffectiveRamMb()
        {
            if (Preferences != null && Preferences.RamMb >= 1024)
                return Preferences.RamMb;
            return GetRecommendedRamMb();
        }

        public static string EvaluateRamZone(int ramMb, ulong totalSystemMb)
        {
            if (ramMb <= 0) return "optimal";
            double ratio = totalSystemMb > 0 ? (double)ramMb / totalSystemMb : 0.25;
            if (ramMb < 2048 || ratio > 0.72 || (totalSystemMb > 2048 && (long)totalSystemMb - ramMb < 2048))
                return "danger";
            if (ramMb < 2560 || ratio > 0.56)
                return "warn";
            return "optimal";
        }

        public static ulong GetTotalPhysicalMemoryMb()
        {
            try
            {
                var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                if (GlobalMemoryStatusEx(ref status))
                    return status.ullTotalPhys / (1024UL * 1024UL);
            }
            catch { }
            return 8192;
        }

        public long CalculateDirectorySizeBytes(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return 0;
            long total = 0;
            try
            {
                foreach (string f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
            return total;
        }

        public long ClearTemporaryCaches()
        {
            long freed = 0;
            string updatesDir = Path.Combine(DataDir, "updates");
            foreach (string dir in new[] { PacksCacheDir, updatesDir })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (string f in Directory.GetFiles(dir))
                {
                    try
                    {
                        long len = new FileInfo(f).Length;
                        File.Delete(f);
                        freed += len;
                    }
                    catch { }
                }
            }
            return freed;
        }

        /// <summary>
        /// Canonical Zip-Slip / path-traversal guard: guarantees combined path stays strictly inside rootDir.
        /// </summary>
        public static string SafeCombineUnderRoot(string rootDir, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(rootDir))
                throw new ArgumentException("Root directory is empty.", nameof(rootDir));
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new InvalidDataException("Empty archive entry path.");

            string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalized))
                throw new InvalidDataException("Absolute path rejected: " + relativePath);

            string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullTarget = Path.GetFullPath(Path.Combine(fullRoot, normalized));
            string rootPrefix = fullRoot + Path.DirectorySeparatorChar;
            if (!fullTarget.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Path traversal blocked (Zip Slip): " + relativePath);

            return fullTarget;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        public static bool IsTrustedOriginUrl(string url, bool allowGitHub = false)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
            string host = (uri.Host ?? "").ToLowerInvariant();
            if (host == "world404.ru" || host.EndsWith(".world404.ru", StringComparison.Ordinal))
                return true;
            if (allowGitHub && (host == "github.com"
                || host == "objects.githubusercontent.com"
                || host == "release-assets.githubusercontent.com"
                || host == "github-releases.githubusercontent.com"))
                return true;
            return false;
        }

        internal static bool IsTrustedBootstrapDir(string dir, string dataDir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return false;
            try
            {
                string fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.IsNullOrWhiteSpace(dataDir))
                {
                    string fullData = Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(fullDir, fullData, StringComparison.OrdinalIgnoreCase)
                        || fullDir.StartsWith(fullData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? "";
                string[] untrusted = new[]
                {
                    Path.Combine(userProfile, "Downloads"),
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                    Path.GetTempPath()
                };
                foreach (string bad in untrusted)
                {
                    if (string.IsNullOrWhiteSpace(bad)) continue;
                    string fullBad = Path.GetFullPath(bad).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(fullDir, fullBad, StringComparison.OrdinalIgnoreCase)
                        || fullDir.StartsWith(fullBad + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string SanitizeTrustedUrl(string candidate, string fallback, bool allowGitHub = false)
        {
            if (IsTrustedOriginUrl(candidate, allowGitHub))
                return candidate.Trim();
            return fallback;
        }

        private LauncherBootstrapConfig LoadBootstrap()
        {
            var candidates = new List<string> { Path.Combine(DataDir, "launcher.json") };
            if (IsTrustedBootstrapDir(AppBaseDir, DataDir))
                candidates.Add(Path.Combine(AppBaseDir, "launcher.json"));

            foreach (string local in candidates)
            {
                if (!File.Exists(local)) continue;
                try
                {
                    var cfg = ReadJson<LauncherBootstrapConfig>(local);
                    if (cfg != null)
                    {
                        if (string.IsNullOrWhiteSpace(cfg.Name)) cfg.Name = "МайорКрафт";
                        cfg.SiteUrl = SanitizeTrustedUrl(cfg.SiteUrl, "https://world404.ru");
                        cfg.CatalogUrl = SanitizeTrustedUrl(cfg.CatalogUrl, "https://world404.ru/catalog.json");
                        cfg.ManifestUrl = SanitizeTrustedUrl(cfg.ManifestUrl, "https://world404.ru/api/launcher/windows-manifest.json");
                        cfg.AuthlibInjectorUrl = SanitizeTrustedUrl(cfg.AuthlibInjectorUrl, "https://world404.ru/api/authlib-injector");
                        cfg.AccountUrl = SanitizeTrustedUrl(cfg.AccountUrl, "https://world404.ru/cabinet");
                        cfg.RegisterUrl = SanitizeTrustedUrl(cfg.RegisterUrl, "https://world404.ru/register");
                        cfg.NewsUrl = SanitizeTrustedUrl(cfg.NewsUrl, cfg.SiteUrl.TrimEnd('/') + "/api/news");
                        return cfg;
                    }
                }
                catch { }
            }
            return new LauncherBootstrapConfig();
        }

        private ServerCatalog LoadInitialCatalog()
        {
            var paths = new List<string> { CachedCatalogPath };
            if (IsTrustedBootstrapDir(AppBaseDir, DataDir))
                paths.Add(Path.Combine(AppBaseDir, "catalog.json"));

            foreach (string path in paths)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var cat = ReadJson<ServerCatalog>(path);
                    if (cat?.Profiles != null && cat.Profiles.Length > 0)
                        return cat;
                }
                catch { }
            }
            return CreateFallbackCatalog();
        }

        public void UpdateCatalog(ServerCatalog catalog, byte[] rawBytes)
        {
            if (catalog?.Profiles == null || catalog.Profiles.Length == 0) return;
            Catalog = catalog;
            if (rawBytes != null && rawBytes.Length > 0)
            {
                try { AtomicWriteBytes(CachedCatalogPath, rawBytes); } catch { }
            }
        }

        private static ServerCatalog CreateFallbackCatalog()
        {
            return new ServerCatalog
            {
                SchemaVersion = 1,
                Profiles = new[]
                {
                    new ServerProfile
                    {
                        Id = "hitech",
                        Name = "Лёгкий HiTech",
                        Minecraft = "1.21.1",
                        Loader = "Fabric 0.20.1",
                        Address = "world404.ru:25565",
                        AccountMode = "local",
                        AuthMode = "authlib-injector",
                        AuthlibInjectorUrl = "https://world404.ru/api/authlib-injector",
                        AccountUrl = "https://world404.ru/cabinet",
                        GuestAccess = false,
                        PackVersion = "0.5.20",
                        PackUrl = "/downloads/Hitech-0.5.20.mrpack",
                        PackSha256 = "1cce4adfc54661198eedd4395549f06c6c33e581e41f135f223949eea4975b1f",
                        InstanceId = "VoxelGate · Лёгкий HiTech",
                        Description = "TechnoMagic + Космос, Данжи & RPG (0.5.20 на Fabric 1.21.1): Tech Reborn, RS2, Ad Astra, Immersive Aircraft, полный RPG Series, Академия Штаба (J), 100% Dark Glass 3.0 UI и шейдеры Iris.",
                        Mods = new[]
                        {
                            new ModInfo { Name = "Tech Reborn", Version = "5.11.19", Category = "Контент", Summary = "Индустриальные механизмы, энергия и реакторы", Url = "https://modrinth.com/mod/techreborn/version/CNwZZ4FD" },
                            new ModInfo { Name = "Sodium", Version = "0.6.13+mc1.21.1", Category = "FPS и графика", Summary = "Современный движок рендеринга OpenGL (+300% FPS)", Url = "https://modrinth.com/mod/sodium/version/u1OEbNKx" },
                            new ModInfo { Name = "Iris Shaders", Version = "1.8.8+mc1.21.1", Category = "Шейдеры", Summary = "Плавные шейдеры поверх Sodium (клавиша K)", Url = "https://modrinth.com/mod/iris/version/zsoi0dso" },
                            new ModInfo { Name = "Simple Voice Chat", Version = "2.6.22", Category = "Карта и чат", Summary = "Ближний 3D голосовой чат (Caps Lock / V)", Url = "https://modrinth.com/mod/simple-voice-chat/version/VS5X7jZd" },
                            new ModInfo { Name = "ModernFix", Version = "5.25.1+mc1.21.1", Category = "FPS и графика", Summary = "Ускорение запуска игры и снижение пика ОЗУ", Url = "https://modrinth.com/mod/modernfix/version/NnNX8LBn" },
                            new ModInfo { Name = "Complementary Reimagined", Version = "r5.10.1", Category = "Шейдеры", Summary = "Кинематографичные шейдеры", Url = "https://modrinth.com/shader/complementary-reimagined/version/fokAwHpM" }
                        }
                    }
                }
            };
        }

        private UserPreferences LoadPreferences()
        {
            if (File.Exists(PreferencesPath))
            {
                try
                {
                    var prefs = ReadJson<UserPreferences>(PreferencesPath);
                    if (prefs != null) return prefs;
                }
                catch { }
            }
            return new UserPreferences();
        }

        public void SavePreferences()
        {
            WriteJson(PreferencesPath, Preferences);
        }

        // ==================== MULTI-ACCOUNT DPAPI STORAGE ====================

        public List<ActiveAccount> LoadAllAccounts(out string activeUuid)
        {
            lock (accountsLock)
            {
                activeUuid = null;
                var result = new List<ActiveAccount>();

                if (File.Exists(AccountsPath))
                {
                    try
                    {
                        var book = ReadJson<StoredAccountsBook>(AccountsPath);
                        if (book != null)
                        {
                            activeUuid = book.ActiveUuid;
                            if (book.Accounts != null)
                            {
                                foreach (var s in book.Accounts)
                                {
                                    var acc = UnprotectStored(s);
                                    if (acc != null) result.Add(acc);
                                }
                            }
                            return result;
                        }
                    }
                    catch { }
                }

                // Seamless migration from legacy v2.1.0 single session.json
                if (File.Exists(LegacySessionPath))
                {
                    try
                    {
                        var stored = ReadJson<StoredSession>(LegacySessionPath);
                        var acc = UnprotectStored(stored);
                        if (acc != null)
                        {
                            result.Add(acc);
                            activeUuid = acc.Uuid;
                            SaveAllAccounts(result, activeUuid);
                        }
                    }
                    catch { }
                }
                return result;
            }
        }

        public void SaveAllAccounts(List<ActiveAccount> accounts, string activeUuid)
        {
            lock (accountsLock)
            {
                var list = (accounts ?? new List<ActiveAccount>())
                    .Where(a => a != null && !string.IsNullOrWhiteSpace(a.Username) && !string.IsNullOrWhiteSpace(a.AccessToken))
                    .Select(ProtectAccount)
                    .ToArray();

                var book = new StoredAccountsBook
                {
                    SchemaVersion = 1,
                    ActiveUuid = activeUuid,
                    Accounts = list
                };
                WriteJson(AccountsPath, book);

                // Also keep legacy session.json cleaned up when empty
                if (list.Length == 0)
                {
                    try { if (File.Exists(LegacySessionPath)) File.Delete(LegacySessionPath); } catch { }
                }
            }
        }

        public ActiveAccount LoadSession()
        {
            lock (accountsLock)
            {
                var all = LoadAllAccounts(out string activeUuid);
                if (all.Count == 0) return null;
                if (!string.IsNullOrWhiteSpace(activeUuid))
                {
                    var found = all.FirstOrDefault(a => string.Equals(a.Uuid, activeUuid, StringComparison.OrdinalIgnoreCase));
                    if (found != null) return found;
                }
                return all[0];
            }
        }

        public void SaveSession(ActiveAccount account)
        {
            lock (accountsLock)
            {
                var all = LoadAllAccounts(out _);
                if (account == null)
                {
                    SaveAllAccounts(all, null);
                    return;
                }
                all.RemoveAll(a => string.Equals(a.Uuid, account.Uuid, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(a.Username, account.Username, StringComparison.OrdinalIgnoreCase));
                all.Insert(0, account);
                SaveAllAccounts(all, account.Uuid);
            }
        }

        public void RemoveAccount(string uuid)
        {
            lock (accountsLock)
            {
                var all = LoadAllAccounts(out string activeUuid);
                all.RemoveAll(a => string.Equals(a.Uuid, uuid, StringComparison.OrdinalIgnoreCase));
                string nextActive = string.Equals(activeUuid, uuid, StringComparison.OrdinalIgnoreCase)
                    ? all.FirstOrDefault()?.Uuid
                    : activeUuid;
                SaveAllAccounts(all, nextActive);
            }
        }

        public void ClearSession()
        {
            lock (accountsLock)
            {
                SaveAllAccounts(new List<ActiveAccount>(), null);
            }
        }

        private static ActiveAccount UnprotectStored(StoredSession stored)
        {
            if (stored == null || string.IsNullOrWhiteSpace(stored.ProtectedAccessToken) || string.IsNullOrWhiteSpace(stored.Username))
                return null;
            try
            {
                byte[] encrypted = Convert.FromBase64String(stored.ProtectedAccessToken);
                byte[] decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                string token = Utf8NoBom.GetString(decrypted);
                return new ActiveAccount
                {
                    Username = stored.Username,
                    LoginInput = stored.LoginInput,
                    Uuid = stored.Uuid,
                    AccessToken = token,
                    ClientToken = stored.ClientToken,
                    AuthServerUrl = stored.AuthServerUrl,
                    SkinUrl = stored.SkinUrl,
                    SkinModel = stored.SkinModel,
                    CapeUrl = stored.CapeUrl
                };
            }
            catch
            {
                return null;
            }
        }

        private static StoredSession ProtectAccount(ActiveAccount account)
        {
            byte[] raw = Utf8NoBom.GetBytes(account.AccessToken ?? "");
            byte[] protectedBytes = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
            return new StoredSession
            {
                Username = account.Username,
                LoginInput = account.LoginInput,
                Uuid = account.Uuid,
                ClientToken = account.ClientToken,
                ProtectedAccessToken = Convert.ToBase64String(protectedBytes),
                AuthServerUrl = account.AuthServerUrl,
                SkinUrl = account.SkinUrl,
                SkinModel = account.SkinModel,
                CapeUrl = account.CapeUrl
            };
        }

        // ==================== JSON & ATOMIC FILE HELPERS (DEFENDER-SAFE) ====================

        public static T ReadJson<T>(string path)
        {
            using (var fs = File.OpenRead(path))
            {
                var ser = new DataContractJsonSerializer(typeof(T));
                return (T)ser.ReadObject(fs);
            }
        }

        public static T ReadJsonBytes<T>(byte[] bytes)
        {
            using (var ms = new MemoryStream(bytes))
            {
                var ser = new DataContractJsonSerializer(typeof(T));
                return (T)ser.ReadObject(ms);
            }
        }

        public static void WriteJson<T>(string path, T value)
        {
            using (var ms = new MemoryStream())
            {
                var ser = new DataContractJsonSerializer(typeof(T));
                ser.WriteObject(ms, value);
                AtomicWriteBytes(path, ms.ToArray());
            }
        }

        public static void AtomicWriteBytes(string path, byte[] bytes)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                AtomicMoveFile(tmp, path);
            }
            finally
            {
                if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            }
        }

        /// <summary>
        /// Resilient atomic replace/move with retry backoff against transient Windows Defender real-time scan locks.
        /// </summary>
        public static void AtomicMoveFile(string sourcePath, string destinationPath)
        {
            string dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            Exception lastErr = null;
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    if (File.Exists(destinationPath))
                        File.Replace(sourcePath, destinationPath, null, true);
                    else
                        File.Move(sourcePath, destinationPath);
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    lastErr = ex;
                    if (attempt < 5) Thread.Sleep(120 * attempt);
                }
            }
            throw lastErr ?? new IOException("Не удалось атомарно сохранить файл: " + destinationPath);
        }
    }
}
