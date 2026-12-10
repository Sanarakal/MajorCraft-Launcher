using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace MajorCraftLauncher.Core
{
    [DataContract]
    public sealed class LauncherBootstrapConfig
    {
        [DataMember(Name = "name")] public string Name { get; set; } = "МайорКрафт";
        [DataMember(Name = "accent")] public string Accent { get; set; } = "#FF6B2B";
        [DataMember(Name = "catalogUrl")] public string CatalogUrl { get; set; } = "https://world404.ru/catalog.json";
        [DataMember(Name = "manifestUrl")] public string ManifestUrl { get; set; } = "https://world404.ru/api/launcher/windows-manifest.json";
        [DataMember(Name = "authlibInjectorUrl")] public string AuthlibInjectorUrl { get; set; } = "https://world404.ru/api/authlib-injector";
        [DataMember(Name = "accountUrl")] public string AccountUrl { get; set; } = "https://world404.ru/cabinet";
        [DataMember(Name = "registerUrl")] public string RegisterUrl { get; set; } = "https://world404.ru/register";
        [DataMember(Name = "siteUrl")] public string SiteUrl { get; set; } = "https://world404.ru";
        [DataMember(Name = "newsUrl")] public string NewsUrl { get; set; } = "https://world404.ru/api/news";

        [OnDeserializing]
        private void InitDefaults(StreamingContext ctx)
        {
            Name = "МайорКрафт";
            Accent = "#FF6B2B";
            CatalogUrl = "https://world404.ru/catalog.json";
            ManifestUrl = "https://world404.ru/api/launcher/windows-manifest.json";
            AuthlibInjectorUrl = "https://world404.ru/api/authlib-injector";
            AccountUrl = "https://world404.ru/cabinet";
            RegisterUrl = "https://world404.ru/register";
            SiteUrl = "https://world404.ru";
            NewsUrl = "https://world404.ru/api/news";
        }
    }

    [DataContract]
    public sealed class ServerCatalog
    {
        [DataMember(Name = "schemaVersion")] public int SchemaVersion { get; set; }
        [DataMember(Name = "profiles")] public ServerProfile[] Profiles { get; set; }
    }

    [DataContract]
    public sealed class ModInfo
    {
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "version")] public string Version { get; set; }
        [DataMember(Name = "category")] public string Category { get; set; }
        [DataMember(Name = "summary")] public string Summary { get; set; }
        [DataMember(Name = "url")] public string Url { get; set; }
    }

    [DataContract]
    public sealed class ServerProfile
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "minecraft")] public string Minecraft { get; set; }
        [DataMember(Name = "address")] public string Address { get; set; }
        [DataMember(Name = "loader")] public string Loader { get; set; }
        [DataMember(Name = "accountMode")] public string AccountMode { get; set; }
        [DataMember(Name = "authMode")] public string AuthMode { get; set; }
        [DataMember(Name = "authlibInjectorUrl")] public string AuthlibInjectorUrl { get; set; }
        [DataMember(Name = "accountUrl")] public string AccountUrl { get; set; }
        [DataMember(Name = "guestAccess")] public bool GuestAccess { get; set; }
        [DataMember(Name = "packVersion")] public string PackVersion { get; set; }
        [DataMember(Name = "packUrl")] public string PackUrl { get; set; }
        [DataMember(Name = "packSha256")] public string PackSha256 { get; set; }
        [DataMember(Name = "instanceId")] public string InstanceId { get; set; }
        [DataMember(Name = "description")] public string Description { get; set; }
        [DataMember(Name = "mods")] public ModInfo[] Mods { get; set; }

        public string FabricLoaderVersion
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Loader)) return "0.20.1";
                var parts = Loader.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                return parts.Length >= 2 ? parts[parts.Length - 1] : "0.20.1";
            }
        }
    }

    [DataContract]
    public sealed class NewsFeed
    {
        [DataMember(Name = "schemaVersion")] public int SchemaVersion { get; set; }
        [DataMember(Name = "items")] public NewsItem[] Items { get; set; }
    }

    [DataContract]
    public sealed class NewsItem
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "tag")] public string Tag { get; set; }
        [DataMember(Name = "accent")] public string Accent { get; set; }
        [DataMember(Name = "date")] public string Date { get; set; }
        [DataMember(Name = "title")] public string Title { get; set; }
        [DataMember(Name = "summary")] public string Summary { get; set; }
        [DataMember(Name = "url")] public string Url { get; set; }
    }

    [DataContract]
    public sealed class SeasonStateInfo
    {
        [DataMember(Name = "active")] public bool Active { get; set; }
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "theme")] public string Theme { get; set; }
        [DataMember(Name = "title")] public string Title { get; set; }
        [DataMember(Name = "subtitle")] public string Subtitle { get; set; }
        [DataMember(Name = "isNewYearReached")] public bool IsNewYearReached { get; set; }
    }

    [DataContract]
    public sealed class UserPreferences
    {
        [DataMember(Name = "ramMb")] public int RamMb { get; set; } = 0; // 0 = Auto
        [DataMember(Name = "autoConnect")] public bool AutoConnect { get; set; } = true;
        [DataMember(Name = "fullscreen")] public bool Fullscreen { get; set; } = false;
        [DataMember(Name = "hideOnLaunch")] public bool HideOnLaunch { get; set; } = true;
        [DataMember(Name = "minimizeToTray")] public bool MinimizeToTray { get; set; } = true;
        [DataMember(Name = "useZgc")] public bool UseZgc { get; set; } = true;
        [DataMember(Name = "highPerfGpu")] public bool HighPerfGpu { get; set; } = true;
        [DataMember(Name = "discordRpc")] public bool DiscordRpc { get; set; } = true;
        [DataMember(Name = "winterTheme")] public bool WinterTheme { get; set; } = true;
        [DataMember(Name = "graphicsPreset")] public string GraphicsPreset { get; set; } = "auto"; // auto | ultra | fast | off
        [DataMember(Name = "selectedProfileId")] public string SelectedProfileId { get; set; } = "hitech";
        [DataMember(Name = "windowWidth")] public int WindowWidth { get; set; } = 1280;
        [DataMember(Name = "windowHeight")] public int WindowHeight { get; set; } = 720;
        [DataMember(Name = "customServerAddress")] public string CustomServerAddress { get; set; } = "";
        [DataMember(Name = "customJavaPath")] public string CustomJavaPath { get; set; } = "";
        [DataMember(Name = "customJvmArgs")] public string CustomJvmArgs { get; set; } = "";
        [DataMember(Name = "language")] public string Language { get; set; } = "ru"; // ru | en
        [DataMember(Name = "dismissInstallPrompt")] public bool DismissInstallPrompt { get; set; } = false;

        [OnDeserializing]
        private void InitDefaults(StreamingContext ctx)
        {
            RamMb = 0;
            AutoConnect = true;
            Fullscreen = false;
            HideOnLaunch = true;
            MinimizeToTray = true;
            UseZgc = true;
            HighPerfGpu = true;
            DiscordRpc = true;
            WinterTheme = true;
            GraphicsPreset = "auto";
            SelectedProfileId = "hitech";
            WindowWidth = 1280;
            WindowHeight = 720;
            CustomServerAddress = "";
            CustomJavaPath = "";
            CustomJvmArgs = "";
            Language = "ru";
            DismissInstallPrompt = false;
        }

        [OnDeserialized]
        private void EnsureDefaults(StreamingContext ctx)
        {
            if (string.IsNullOrWhiteSpace(GraphicsPreset)) GraphicsPreset = "auto";
            if (string.IsNullOrWhiteSpace(SelectedProfileId)) SelectedProfileId = "hitech";
            if (string.IsNullOrWhiteSpace(Language)) Language = "ru";
            if (WindowWidth < 854) WindowWidth = 1280;
            if (WindowHeight < 480) WindowHeight = 720;
        }
    }

    [DataContract]
    public sealed class RuntimeMirrorInfo
    {
        [DataMember(Name = "javaVersion")] public string JavaVersion { get; set; }
        [DataMember(Name = "url")] public string Url { get; set; }
        [DataMember(Name = "sha256")] public string Sha256 { get; set; }
        [DataMember(Name = "size")] public long? Size { get; set; }
    }

    [DataContract]
    public sealed class WindowsLauncherManifest
    {
        [DataMember(Name = "schemaVersion")] public int SchemaVersion { get; set; }
        [DataMember(Name = "version")] public string Version { get; set; }
        [DataMember(Name = "minVersion")] public string MinVersion { get; set; }
        [DataMember(Name = "channel")] public string Channel { get; set; }
        [DataMember(Name = "exeUrl")] public string ExeUrl { get; set; }
        [DataMember(Name = "exeSha256")] public string ExeSha256 { get; set; }
        [DataMember(Name = "exeSize")] public long? ExeSize { get; set; }
        [DataMember(Name = "installerUrl")] public string InstallerUrl { get; set; }
        [DataMember(Name = "installerSha256")] public string InstallerSha256 { get; set; }
        [DataMember(Name = "installerSize")] public long? InstallerSize { get; set; }
        [DataMember(Name = "zipUrl")] public string ZipUrl { get; set; }
        [DataMember(Name = "zipSha256")] public string ZipSha256 { get; set; }
        [DataMember(Name = "zipSize")] public long? ZipSize { get; set; }
        [DataMember(Name = "runtime")] public RuntimeMirrorInfo Runtime { get; set; }
        [DataMember(Name = "signedBy")] public string SignedBy { get; set; }
        [DataMember(Name = "releasePageUrl")] public string ReleasePageUrl { get; set; }
        [DataMember(Name = "sourceUrl")] public string SourceUrl { get; set; }
        [DataMember(Name = "signingPolicyUrl")] public string SigningPolicyUrl { get; set; }
        [DataMember(Name = "notes")] public string Notes { get; set; }
    }

    [DataContract]
    public sealed class StoredSession
    {
        [DataMember(Name = "username")] public string Username { get; set; }
        [DataMember(Name = "loginInput")] public string LoginInput { get; set; }
        [DataMember(Name = "uuid")] public string Uuid { get; set; }
        [DataMember(Name = "clientToken")] public string ClientToken { get; set; }
        [DataMember(Name = "protectedAccessToken")] public string ProtectedAccessToken { get; set; }
        [DataMember(Name = "authServerUrl")] public string AuthServerUrl { get; set; }
        [DataMember(Name = "skinUrl")] public string SkinUrl { get; set; }
        [DataMember(Name = "skinModel")] public string SkinModel { get; set; }
        [DataMember(Name = "capeUrl")] public string CapeUrl { get; set; }
    }

    [DataContract]
    public sealed class StoredAccountsBook
    {
        [DataMember(Name = "schemaVersion")] public int SchemaVersion { get; set; } = 1;
        [DataMember(Name = "activeUuid")] public string ActiveUuid { get; set; }
        [DataMember(Name = "accounts")] public StoredSession[] Accounts { get; set; }
    }

    public sealed class ActiveAccount
    {
        public string Username { get; set; }
        public string LoginInput { get; set; }
        public string Uuid { get; set; }
        public string AccessToken { get; set; }
        public string ClientToken { get; set; }
        public string AuthServerUrl { get; set; }
        public string SkinUrl { get; set; }
        public string SkinModel { get; set; }
        public string CapeUrl { get; set; }
    }

    [DataContract]
    public sealed class PackInstanceState
    {
        [DataMember(Name = "packVersion")] public string PackVersion { get; set; }
        [DataMember(Name = "packSha256")] public string PackSha256 { get; set; }
        [DataMember(Name = "configRev")] public int ConfigRev { get; set; }
        [DataMember(Name = "managedMods")] public string[] ManagedMods { get; set; }
        [DataMember(Name = "initialGraphicsApplied")] public bool InitialGraphicsApplied { get; set; }
    }

    public sealed class ServerStatusInfo
    {
        public bool Online { get; set; }
        public int Players { get; set; }
        public int MaxPlayers { get; set; } = 24;
        public int LatencyMs { get; set; }
        public string VersionName { get; set; }
        public string Motd { get; set; }
        public List<string> PlayerNames { get; set; } = new List<string>();
    }

    public sealed class CapeChoiceInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string RuleText { get; set; }
        public bool Unlocked { get; set; }
        public bool Equipped { get; set; }
    }

    public sealed class ProgressUpdate
    {
        public string StageTitle { get; set; }
        public string Detail { get; set; }
        public double Percent { get; set; } // 0..100, or <0 for indeterminate
        public double SpeedBytesPerSec { get; set; }
        public double EtaSeconds { get; set; } = -1;
    }
}
