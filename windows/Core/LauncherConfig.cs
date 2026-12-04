using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;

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
        private string SessionPath => Path.Combine(DataDir, "session.json");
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

        public string GetInstanceDir(ServerProfile profile)
        {
            string id = string.IsNullOrWhiteSpace(profile?.Id) ? "hitech" : profile.Id.Trim();
            string dir = Path.Combine(InstancesDir, id);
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
                        PackVersion = "0.2.4",
                        PackUrl = "/downloads/Hitech-0.2.4.mrpack",
                        PackSha256 = "1077563b1bae7244661824e5b913ba0f87d24398aae6295f1483f44a7d5304a1",
                        InstanceId = "VoxelGate · Лёгкий HiTech",
                        Description = "Индустриальное выживание на Fabric 1.21.1 с Tech Reborn, мини-картой Xaero, 1-клик приватами (M), Sodium и плавными шейдерами Iris + Complementary Reimagined.",
                        Mods = new[]
                        {
                            new ModInfo { Name = "Tech Reborn", Version = "5.11.19", Url = "https://modrinth.com/mod/techreborn/version/CNwZZ4FD" },
                            new ModInfo { Name = "Reborn Core", Version = "5.11.19", Url = "https://modrinth.com/mod/reborncore/version/QtkC5plA" },
                            new ModInfo { Name = "Fabric API", Version = "0.116.18+1.21.1", Url = "https://modrinth.com/mod/fabric-api/version/5SwzqWUu" },
                            new ModInfo { Name = "Sodium", Version = "0.6.13+mc1.21.1", Url = "https://modrinth.com/mod/sodium/version/u1OEbNKx" },
                            new ModInfo { Name = "Iris Shaders", Version = "1.8.8+mc1.21.1", Url = "https://modrinth.com/mod/iris/version/zsoi0dso" },
                            new ModInfo { Name = "Complementary Reimagined", Version = "r5.10.1", Url = "https://modrinth.com/shader/complementary-reimagined/version/fokAwHpM" }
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

        public ActiveAccount LoadSession()
        {
            if (!File.Exists(SessionPath)) return null;
            try
            {
                var stored = ReadJson<StoredSession>(SessionPath);
                if (stored == null || string.IsNullOrWhiteSpace(stored.ProtectedAccessToken) || string.IsNullOrWhiteSpace(stored.Username))
                    return null;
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
                    SkinModel = stored.SkinModel
                };
            }
            catch
            {
                return null;
            }
        }

        public void SaveSession(ActiveAccount account)
        {
            if (account == null)
            {
                ClearSession();
                return;
            }
            byte[] raw = Utf8NoBom.GetBytes(account.AccessToken ?? "");
            byte[] protectedBytes = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
            var stored = new StoredSession
            {
                Username = account.Username,
                LoginInput = account.LoginInput,
                Uuid = account.Uuid,
                ClientToken = account.ClientToken,
                ProtectedAccessToken = Convert.ToBase64String(protectedBytes),
                AuthServerUrl = account.AuthServerUrl,
                SkinUrl = account.SkinUrl,
                SkinModel = account.SkinModel
            };
            WriteJson(SessionPath, stored);
        }

        public void ClearSession()
        {
            try
            {
                if (File.Exists(SessionPath)) File.Delete(SessionPath);
            }
            catch { }
        }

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
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }
    }
}
