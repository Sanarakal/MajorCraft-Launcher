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

        private LauncherBootstrapConfig LoadBootstrap()
        {
            string local = Path.Combine(AppBaseDir, "launcher.json");
            if (File.Exists(local))
            {
                try
                {
                    var cfg = ReadJson<LauncherBootstrapConfig>(local);
                    if (cfg != null)
                    {
                        if (string.IsNullOrWhiteSpace(cfg.Name)) cfg.Name = "МайорКрафт";
                        if (string.IsNullOrWhiteSpace(cfg.CatalogUrl)) cfg.CatalogUrl = "https://world404.ru/catalog.json";
                        if (string.IsNullOrWhiteSpace(cfg.ManifestUrl)) cfg.ManifestUrl = "https://world404.ru/api/launcher/windows-manifest.json";
                        if (string.IsNullOrWhiteSpace(cfg.AuthlibInjectorUrl)) cfg.AuthlibInjectorUrl = "https://world404.ru/api/authlib-injector";
                        if (string.IsNullOrWhiteSpace(cfg.AccountUrl)) cfg.AccountUrl = "https://world404.ru/cabinet";
                        if (string.IsNullOrWhiteSpace(cfg.RegisterUrl)) cfg.RegisterUrl = "https://world404.ru/register";
                        if (string.IsNullOrWhiteSpace(cfg.SiteUrl)) cfg.SiteUrl = "https://world404.ru";
                        if (string.IsNullOrWhiteSpace(cfg.NewsUrl)) cfg.NewsUrl = cfg.SiteUrl.TrimEnd('/') + "/api/news";
                        return cfg;
                    }
                }
                catch { }
            }
            return new LauncherBootstrapConfig();
        }

        private ServerCatalog LoadInitialCatalog()
        {
            foreach (string path in new[] { CachedCatalogPath, Path.Combine(AppBaseDir, "catalog.json") })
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
                        PackVersion = "0.3.2",
                        PackUrl = "/downloads/Hitech-0.3.2.mrpack",
                        PackSha256 = "f452da0bdadb7e2de224cadb33c6a50956dd313cd4fc3fb67f2cb5ae7c1527ed",
                        InstanceId = "VoxelGate · Лёгкий HiTech",
                        Description = "HiTech 0.3.2 на Fabric 1.21.1: Штаб Отряда на клавишу J, 100% Dark Glass 3.0 UI, Tech Reborn, Refined Storage 2, ящики, рюкзаки, Waystones, BadOptimizations, MoreCulling и шейдеры Iris.",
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

        public void SaveAllAccounts(List<ActiveAccount> accounts, string activeUuid)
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

        public ActiveAccount LoadSession()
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

        public void SaveSession(ActiveAccount account)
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

        public void RemoveAccount(string uuid)
        {
            var all = LoadAllAccounts(out string activeUuid);
            all.RemoveAll(a => string.Equals(a.Uuid, uuid, StringComparison.OrdinalIgnoreCase));
            string nextActive = string.Equals(activeUuid, uuid, StringComparison.OrdinalIgnoreCase)
                ? all.FirstOrDefault()?.Uuid
                : activeUuid;
            SaveAllAccounts(all, nextActive);
        }

        public void ClearSession()
        {
            SaveAllAccounts(new List<ActiveAccount>(), null);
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
