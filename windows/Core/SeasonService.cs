using System;

namespace MajorCraftLauncher.Core
{
    /// <summary>
    /// Zero-dependency seasonal controller for MajorCraft Windows Launcher ("Operation Frost-404 · Winter 2027").
    /// Uses Moscow time (UTC+3) auto window (Dec 9, 2026 - Jan 18, 2027) and accepts live server override from /api/season.
    /// </summary>
    public static class SeasonService
    {
        private static readonly TimeSpan MskOffset = TimeSpan.FromHours(3);
        private static readonly DateTime AutoStartMsk = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Unspecified);
        private static readonly DateTime AutoEndMsk = new DateTime(2027, 1, 18, 23, 59, 59, DateTimeKind.Unspecified);
        private static readonly DateTime NewYear2027Msk = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

        public static bool IsWinterSeasonActive(DateTime utcNow, bool? serverOverride = null)
        {
            if (serverOverride.HasValue) return serverOverride.Value;
            DateTime mskNow = utcNow.ToUniversalTime() + MskOffset;
            return mskNow >= AutoStartMsk && mskNow <= AutoEndMsk;
        }

        public static int GetDaysUntilNewYear(DateTime utcNow)
        {
            DateTime mskNow = utcNow.ToUniversalTime() + MskOffset;
            if (mskNow >= NewYear2027Msk) return 0;
            return Math.Max(0, (int)Math.Ceiling((NewYear2027Msk - mskNow).TotalDays));
        }

        public static bool IsNewYearReached(DateTime utcNow)
        {
            DateTime mskNow = utcNow.ToUniversalTime() + MskOffset;
            return mskNow >= NewYear2027Msk;
        }

        public static string FormatBannerSubtitle(string lang, DateTime utcNow)
        {
            if (IsNewYearReached(utcNow))
                return LocalizationService.T(lang, "WinterBannerReached");
            int days = GetDaysUntilNewYear(utcNow);
            return LocalizationService.F(lang, "WinterBannerSubFmt", days);
        }
    }
}
