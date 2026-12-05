using System;
using System.Collections.Generic;

namespace MajorCraftLauncher.Core
{
    /// <summary>
    /// Zero-dependency RU / EN localization dictionary for MajorCraft Windows Launcher.
    /// Keeps UI bilingual for SignPath Foundation and open-source contributors.
    /// </summary>
    public static class LocalizationService
    {
        private static readonly Dictionary<string, string> Ru = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["WindowTitle"] = "МайорКрафт — Лаунчер",
            ["NavHome"] = "Главная",
            ["NavMods"] = "Моды",
            ["NavMedia"] = "Медиа",
            ["NavSettings"] = "Опции",
            ["NavConsole"] = "Консоль",
            ["Play"] = "ИГРАТЬ",
            ["Preparing"] = "ПОДГОТОВКА…",
            ["Cancel"] = "Отмена",
            ["AuthTitle"] = "АВТОРИЗАЦИЯ",
            ["AddAccountTitle"] = "ДОБАВИТЬ АККАУНТ",
            ["ProfileTitle"] = "ПРОФИЛЬ ИГРОКА",
            ["CabinetBtn"] = "Кабинет",
            ["LogoutBtn"] = "Выйти",
            ["SkinUploadBtn"] = "Скин PNG",
            ["CapeBtn"] = "Плащ",
            ["PoseWalk"] = "Ходьба",
            ["PoseIdle"] = "Стойка",
            ["PoseBack"] = "Спина",
            ["MonitorTitle"] = "МОНИТОРИНГ",
            ["SettingsPerfHeader"] = "ПРОИЗВОДИТЕЛЬНОСТЬ, ГРАФИКА И ЗАПУСК",
            ["SettingsStorageHeader"] = "ХРАНИЛИЩЕ И ДИАГНОСТИКА",
            ["SettingsLangLabel"] = "Язык интерфейса (RU / EN)",
            ["SettingsJvmLabel"] = "Дополнительные аргументы JVM (например -XX:+AlwaysPreTouch)",
            ["SettingsApplyBtn"] = "Применить параметры",
            ["ReportBugBtn"] = "Сообщить о баге (GitHub)",
            ["MediaHeader"] = "МЕДИА, СКРИНШОТЫ И МИРЫ",
            ["MediaSub"] = "Скриншоты, шейдеры, ресурспаки и резервные копии миров текущего профиля",
            ["MediaRefreshBtn"] = "Обновить",
            ["MediaOpenScreensBtn"] = "Папка screenshots",
            ["MediaBackupWorldsBtn"] = "Бэкап миров (ZIP)",
            ["MediaEmptyScreens"] = "Скриншотов пока нет — нажми F2 в Minecraft, и они появятся здесь.",
        };

        private static readonly Dictionary<string, string> En = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["WindowTitle"] = "MajorCraft Launcher",
            ["NavHome"] = "Home",
            ["NavMods"] = "Mods",
            ["NavMedia"] = "Media",
            ["NavSettings"] = "Settings",
            ["NavConsole"] = "Console",
            ["Play"] = "PLAY",
            ["Preparing"] = "PREPARING…",
            ["Cancel"] = "Cancel",
            ["AuthTitle"] = "SIGN IN",
            ["AddAccountTitle"] = "ADD ACCOUNT",
            ["ProfileTitle"] = "PLAYER PROFILE",
            ["CabinetBtn"] = "Cabinet",
            ["LogoutBtn"] = "Sign Out",
            ["SkinUploadBtn"] = "Skin PNG",
            ["CapeBtn"] = "Cape",
            ["PoseWalk"] = "Walk",
            ["PoseIdle"] = "Idle",
            ["PoseBack"] = "Back",
            ["MonitorTitle"] = "SERVER MONITOR",
            ["SettingsPerfHeader"] = "PERFORMANCE, GRAPHICS & LAUNCH",
            ["SettingsStorageHeader"] = "STORAGE & DIAGNOSTICS",
            ["SettingsLangLabel"] = "Interface Language (RU / EN)",
            ["SettingsJvmLabel"] = "Custom JVM arguments (e.g. -XX:+AlwaysPreTouch)",
            ["SettingsApplyBtn"] = "Save Parameters",
            ["ReportBugBtn"] = "Report a Bug (GitHub)",
            ["MediaHeader"] = "MEDIA, SCREENSHOTS & WORLDS",
            ["MediaSub"] = "Screenshots, shaderpacks, resourcepacks, and singleplayer world backups",
            ["MediaRefreshBtn"] = "Refresh",
            ["MediaOpenScreensBtn"] = "Open screenshots",
            ["MediaBackupWorldsBtn"] = "Backup Worlds (ZIP)",
            ["MediaEmptyScreens"] = "No screenshots yet — press F2 in Minecraft and they will appear here.",
        };

        public static string NormalizeLang(string lang)
        {
            return string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ru";
        }

        public static string T(string lang, string key)
        {
            var dict = NormalizeLang(lang) == "en" ? En : Ru;
            if (dict.TryGetValue(key, out string val)) return val;
            if (Ru.TryGetValue(key, out string fallback)) return fallback;
            return key;
        }
    }
}
