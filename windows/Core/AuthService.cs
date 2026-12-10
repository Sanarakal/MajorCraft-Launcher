using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Media.Imaging;

namespace MajorCraftLauncher.Core
{
    public sealed class AuthService
    {
        private static readonly HttpClient Http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MajorCraftLauncher/" + UpdaterService.GetCurrentVersionString());
            return client;
        }

        private const int MaxAuthJsonBytes = 1024 * 1024;
        private const int MaxTextureBytes = 4 * 1024 * 1024;

        private static async Task<byte[]> ReadResponseBytesCappedAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
        {
            if (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value > maxBytes)
                throw new InvalidDataException("Размер ответа сервера превышает безопасный лимит.");
            using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var ms = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                        throw new InvalidDataException("Размер тела ответа превышает безопасный лимит.");
                    ms.Write(buffer, 0, read);
                }
                return ms.ToArray();
            }
        }

        private static async Task<string> ReadResponseStringCappedAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
        {
            byte[] bytes = await ReadResponseBytesCappedAsync(resp, maxBytes, ct).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes);
        }

        private static JavaScriptSerializer CreateJson() =>
            new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };

        private static Dictionary<string, object> TryParseJsonDict(JavaScriptSerializer json, HttpResponseMessage resp, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string mediaType = resp?.Content?.Headers?.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType)
                && mediaType.IndexOf("json", StringComparison.OrdinalIgnoreCase) < 0
                && !text.TrimStart().StartsWith("{", StringComparison.Ordinal))
                return null;
            try { return json.DeserializeObject(text) as Dictionary<string, object>; }
            catch { return null; }
        }

        public async Task<ActiveAccount> AuthenticateAsync(string authServerUrl, string loginInput, string password, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(loginInput) || string.IsNullOrWhiteSpace(password))
                throw new InvalidOperationException("Введи никнейм (или e-mail) и пароль.");

            var json = CreateJson();
            string baseUrl = (authServerUrl ?? "").Trim().TrimEnd('/');
            if (!LauncherConfig.IsTrustedOriginUrl(baseUrl, allowGitHub: false))
                throw new InvalidOperationException("Недоверенный адрес сервера авторизации (требуется HTTPS world404.ru).");
            string clientToken = Guid.NewGuid().ToString("N");
            var payload = new Dictionary<string, object>
            {
                ["agent"] = new Dictionary<string, object> { ["name"] = "Minecraft", ["version"] = 1 },
                ["username"] = loginInput.Trim(),
                ["password"] = password,
                ["clientToken"] = clientToken,
                ["requestUser"] = true
            };

            string body = json.Serialize(payload);
            using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/authserver/authenticate"))
            {
                req.Content = new StringContent(body, LauncherConfig.Utf8NoBom, "application/json");
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    string text = await ReadResponseStringCappedAsync(resp, MaxAuthJsonBytes, ct).ConfigureAwait(false);
                    var dict = TryParseJsonDict(json, resp, text);
                    if (!resp.IsSuccessStatusCode)
                    {
                        string msg = ExtractError(dict, (int)resp.StatusCode);
                        throw new InvalidOperationException(msg);
                    }

                    string accessToken = GetStr(dict, "accessToken");
                    string respClientToken = GetStr(dict, "clientToken") ?? clientToken;
                    var profile = dict != null && dict.ContainsKey("selectedProfile")
                        ? dict["selectedProfile"] as Dictionary<string, object>
                        : null;
                    string uuid = GetStr(profile, "id");
                    string name = GetStr(profile, "name");

                    if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(name))
                        throw new InvalidOperationException("Сервер авторизации вернул неполный профиль.");

                    var account = new ActiveAccount
                    {
                        Username = name,
                        LoginInput = loginInput.Trim(),
                        Uuid = uuid,
                        AccessToken = accessToken,
                        ClientToken = respClientToken,
                        AuthServerUrl = baseUrl
                    };

                    await PopulateSkinMetadataAsync(account, ct).ConfigureAwait(false);
                    return account;
                }
            }
        }

        public async Task<bool> ValidateOrRefreshAsync(ActiveAccount account, CancellationToken ct = default)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.AccessToken) || string.IsNullOrWhiteSpace(account.AuthServerUrl))
                return false;

            var json = CreateJson();
            string baseUrl = account.AuthServerUrl.TrimEnd('/');
            var payload = new Dictionary<string, object>
            {
                ["accessToken"] = account.AccessToken,
                ["clientToken"] = account.ClientToken ?? ""
            };
            string body = json.Serialize(payload);

            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/authserver/validate"))
                {
                    req.Content = new StringContent(body, LauncherConfig.Utf8NoBom, "application/json");
                    using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                    {
                        if (resp.IsSuccessStatusCode)
                        {
                            await PopulateSkinMetadataAsync(account, ct).ConfigureAwait(false);
                            return true;
                        }
                    }
                }

                // Try refresh
                using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/authserver/refresh"))
                {
                    req.Content = new StringContent(body, LauncherConfig.Utf8NoBom, "application/json");
                    using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return false;
                        string text = await ReadResponseStringCappedAsync(resp, MaxAuthJsonBytes, ct).ConfigureAwait(false);
                        var dict = TryParseJsonDict(json, resp, text);
                        string newToken = GetStr(dict, "accessToken");
                        if (string.IsNullOrWhiteSpace(newToken)) return false;
                        account.AccessToken = newToken;
                        var profile = dict != null && dict.ContainsKey("selectedProfile")
                            ? dict["selectedProfile"] as Dictionary<string, object>
                            : null;
                        string name = GetStr(profile, "name");
                        if (!string.IsNullOrWhiteSpace(name)) account.Username = name;
                        await PopulateSkinMetadataAsync(account, ct).ConfigureAwait(false);
                        return true;
                    }
                }
            }
            catch (HttpRequestException)
            {
                return true;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return true;
            }
        }

        public async Task InvalidateAsync(ActiveAccount account)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.AccessToken) || string.IsNullOrWhiteSpace(account.AuthServerUrl))
                return;
            try
            {
                var json = CreateJson();
                string baseUrl = account.AuthServerUrl.TrimEnd('/');
                var payload = new Dictionary<string, object>
                {
                    ["accessToken"] = account.AccessToken,
                    ["clientToken"] = account.ClientToken ?? ""
                };
                using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/authserver/invalidate"))
                {
                    req.Content = new StringContent(json.Serialize(payload), LauncherConfig.Utf8NoBom, "application/json");
                    using (await Http.SendAsync(req).ConfigureAwait(false)) { }
                }
            }
            catch { }
        }

        public async Task PopulateSkinMetadataAsync(ActiveAccount account, CancellationToken ct = default)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.Uuid) || string.IsNullOrWhiteSpace(account.AuthServerUrl))
                return;
            try
            {
                var json = CreateJson();
                string cleanUuid = account.Uuid.Replace("-", "");
                string url = account.AuthServerUrl.TrimEnd('/') + "/sessionserver/session/minecraft/profile/" + cleanUuid + "?t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return;
                    string text = await ReadResponseStringCappedAsync(resp, MaxAuthJsonBytes, ct).ConfigureAwait(false);
                    var dict = TryParseJsonDict(json, resp, text);
                    if (dict == null || !dict.ContainsKey("properties")) return;
                    var props = dict["properties"] as object[];
                    if (props == null) return;
                    foreach (object item in props)
                    {
                        var prop = item as Dictionary<string, object>;
                        if (GetStr(prop, "name") != "textures") continue;
                        string b64 = GetStr(prop, "value");
                        if (string.IsNullOrWhiteSpace(b64)) continue;
                        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                        var texRoot = json.DeserializeObject(decoded) as Dictionary<string, object>;
                        var textures = texRoot != null && texRoot.ContainsKey("textures") ? texRoot["textures"] as Dictionary<string, object> : null;
                        var skin = textures != null && textures.ContainsKey("SKIN") ? textures["SKIN"] as Dictionary<string, object> : null;
                        if (skin != null)
                        {
                            account.SkinUrl = GetStr(skin, "url");
                            var meta = skin.ContainsKey("metadata") ? skin["metadata"] as Dictionary<string, object> : null;
                            account.SkinModel = GetStr(meta, "model") ?? "classic";
                        }
                        else
                        {
                            account.SkinUrl = null;
                            account.SkinModel = "classic";
                        }
                        var cape = textures != null && textures.ContainsKey("CAPE") ? textures["CAPE"] as Dictionary<string, object> : null;
                        account.CapeUrl = cape != null ? GetStr(cape, "url") : null;
                        break;
                    }
                }
            }
            catch { }
        }

        public async Task<byte[]> DownloadSkinBytesAsync(ActiveAccount account, bool forceRefresh = false, CancellationToken ct = default)
        {
            if (account == null) return null;
            if (forceRefresh)
                await PopulateSkinMetadataAsync(account, ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(account.SkinUrl))
                return null;

            try
            {
                string url = account.SkinUrl;
                if (!MinecraftInstaller.IsAllowedDownloadUrl(url))
                    return null;
                if (forceRefresh)
                    url += (url.Contains("?") ? "&" : "?") + "t=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    return await ReadResponseBytesCappedAsync(resp, MaxTextureBytes, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                return null;
            }
        }

        public async Task<byte[]> DownloadCapeBytesAsync(ActiveAccount account, bool forceRefresh = false, CancellationToken ct = default)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.CapeUrl))
                return null;

            try
            {
                string url = account.CapeUrl;
                if (!MinecraftInstaller.IsAllowedDownloadUrl(url))
                    return null;
                if (forceRefresh)
                    url += (url.Contains("?") ? "&" : "?") + "t=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    return await ReadResponseBytesCappedAsync(resp, MaxTextureBytes, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                return null;
            }
        }

        public async Task<BitmapSource> LoadAvatarHeadAsync(ActiveAccount account, byte[] preloadedSkinBytes = null, CancellationToken ct = default)
        {
            byte[] png = preloadedSkinBytes ?? await DownloadSkinBytesAsync(account, false, ct).ConfigureAwait(false);
            if (png != null && png.Length > 32)
            {
                try { return RenderHeadFromSkinPng(png); }
                catch { }
            }
            return RenderDefaultSteveHead();
        }

        private static string ResolveSiteOrigin(ActiveAccount account, string fallbackSiteUrl)
        {
            if (LauncherConfig.IsTrustedOriginUrl(fallbackSiteUrl, allowGitHub: false))
                return fallbackSiteUrl.Trim().TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(account?.AuthServerUrl))
            {
                try
                {
                    var uri = new Uri(account.AuthServerUrl);
                    string candidate = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
                    if (LauncherConfig.IsTrustedOriginUrl(candidate, allowGitHub: false))
                        return candidate;
                }
                catch { }
            }
            return "https://world404.ru";
        }

        public async Task UploadSkinAsync(ActiveAccount account, string siteUrl, byte[] pngBytes, bool isSlim, CancellationToken ct = default)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.AccessToken))
                throw new InvalidOperationException("Сначала войди в аккаунт.");
            if (pngBytes == null || pngBytes.Length < 33 || pngBytes.Length > 1024 * 1024)
                throw new InvalidOperationException("PNG-файл скина должен быть не больше 1 МБ.");

            var json = CreateJson();
            string origin = ResolveSiteOrigin(account, siteUrl);
            var payload = new Dictionary<string, object>
            {
                ["dataBase64"] = Convert.ToBase64String(pngBytes),
                ["model"] = isSlim ? "slim" : "classic"
            };
            using (var req = new HttpRequestMessage(HttpMethod.Post, origin + "/api/account/skin"))
            {
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + account.AccessToken);
                req.Content = new StringContent(json.Serialize(payload), LauncherConfig.Utf8NoBom, "application/json");
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    string text = await ReadResponseStringCappedAsync(resp, MaxAuthJsonBytes, ct).ConfigureAwait(false);
                    var dict = TryParseJsonDict(json, resp, text);
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException(ExtractError(dict, (int)resp.StatusCode));
                    account.SkinUrl = GetStr(dict, "skinUrl") ?? account.SkinUrl;
                    account.SkinModel = GetStr(dict, "skinModel") ?? (isSlim ? "slim" : "classic");
                }
            }
        }

        public async Task UpdateSkinModelAsync(ActiveAccount account, string siteUrl, bool isSlim, CancellationToken ct = default)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.AccessToken))
                throw new InvalidOperationException("Сначала войди в аккаунт.");

            var json = CreateJson();
            string origin = ResolveSiteOrigin(account, siteUrl);
            var payload = new Dictionary<string, object> { ["model"] = isSlim ? "slim" : "classic" };
            using (var req = new HttpRequestMessage(HttpMethod.Post, origin + "/api/account/skin-model"))
            {
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + account.AccessToken);
                req.Content = new StringContent(json.Serialize(payload), LauncherConfig.Utf8NoBom, "application/json");
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    string text = await ReadResponseStringCappedAsync(resp, MaxAuthJsonBytes, ct).ConfigureAwait(false);
                    var dict = TryParseJsonDict(json, resp, text);
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException(ExtractError(dict, (int)resp.StatusCode));
                    account.SkinModel = GetStr(dict, "skinModel") ?? (isSlim ? "slim" : "classic");
                }
            }
        }

        public async Task<List<CapeChoiceInfo>> FetchCabinetCapesAsync(ActiveAccount account, string siteUrl, CancellationToken ct = default)
        {
            var result = new List<CapeChoiceInfo>();
            if (account == null || string.IsNullOrWhiteSpace(account.AccessToken))
                return result;

            var json = CreateJson();
            string origin = ResolveSiteOrigin(account, siteUrl);
            using (var req = new HttpRequestMessage(HttpMethod.Get, origin + "/api/account/me"))
            {
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + account.AccessToken);
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return result;
                    string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var dict = TryParseJsonDict(json, resp, text);
                    if (dict == null || !dict.ContainsKey("capes")) return result;
                    var arr = dict["capes"] as object[];
                    if (arr == null) return result;
                    foreach (object item in arr)
                    {
                        var c = item as Dictionary<string, object>;
                        if (c == null) continue;
                        result.Add(new CapeChoiceInfo
                        {
                            Id = GetStr(c, "id"),
                            Name = GetStr(c, "name"),
                            RuleText = GetStr(c, "ruleText"),
                            Unlocked = c.ContainsKey("unlocked") && c["unlocked"] is bool u && u,
                            Equipped = c.ContainsKey("equipped") && c["equipped"] is bool eq && eq
                        });
                    }
                }
            }
            return result;
        }

        public async Task EquipCapeAsync(ActiveAccount account, string siteUrl, string capeId, CancellationToken ct = default)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.AccessToken))
                throw new InvalidOperationException("Сначала войди в аккаунт.");

            var json = CreateJson();
            string origin = ResolveSiteOrigin(account, siteUrl);
            var payload = string.IsNullOrWhiteSpace(capeId)
                ? new Dictionary<string, object> { ["remove"] = true }
                : new Dictionary<string, object> { ["capeId"] = capeId };

            using (var req = new HttpRequestMessage(HttpMethod.Post, origin + "/api/account/cape"))
            {
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + account.AccessToken);
                req.Content = new StringContent(json.Serialize(payload), LauncherConfig.Utf8NoBom, "application/json");
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    string text = await ReadResponseStringCappedAsync(resp, MaxAuthJsonBytes, ct).ConfigureAwait(false);
                    var dict = TryParseJsonDict(json, resp, text);
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException(ExtractError(dict, (int)resp.StatusCode));
                    account.CapeUrl = GetStr(dict, "capeUrl");
                }
            }
        }

        public async Task UploadCustomCapeAsync(ActiveAccount account, string siteUrl, byte[] imageBytes, CancellationToken ct = default)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.AccessToken))
                throw new InvalidOperationException("Сначала войди в аккаунт.");
            if (imageBytes == null || imageBytes.Length < 33 || imageBytes.Length > 8 * 1024 * 1024)
                throw new InvalidOperationException("Изображение плаща должно быть не больше 8 МБ.");

            byte[] pngToSend = await Task.Run(() => PrepareHdCapePng(imageBytes), ct).ConfigureAwait(false);
            var json = CreateJson();
            string origin = ResolveSiteOrigin(account, siteUrl);
            var payload = new Dictionary<string, object>
            {
                ["dataBase64"] = Convert.ToBase64String(pngToSend)
            };
            using (var req = new HttpRequestMessage(HttpMethod.Post, origin + "/api/account/cape/upload"))
            {
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + account.AccessToken);
                req.Content = new StringContent(json.Serialize(payload), LauncherConfig.Utf8NoBom, "application/json");
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    string text = await ReadResponseStringCappedAsync(resp, MaxAuthJsonBytes, ct).ConfigureAwait(false);
                    var dict = TryParseJsonDict(json, resp, text);
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException(ExtractError(dict, (int)resp.StatusCode));
                    account.CapeUrl = GetStr(dict, "capeUrl") ?? account.CapeUrl;
                }
            }
        }

        private static byte[] PrepareHdCapePng(byte[] rawBytes)
        {
            bool isPng = rawBytes.Length >= 24 &&
                         rawBytes[0] == 0x89 && rawBytes[1] == 0x50 && rawBytes[2] == 0x4E && rawBytes[3] == 0x47;
            if (isPng && rawBytes.Length <= 1024 * 1024)
            {
                int w = (rawBytes[16] << 24) | (rawBytes[17] << 16) | (rawBytes[18] << 8) | rawBytes[19];
                int h = (rawBytes[20] << 24) | (rawBytes[21] << 16) | (rawBytes[22] << 8) | rawBytes[23];
                if (w >= 64 && w <= 1024 && (w % 64) == 0 && h == w / 2)
                    return rawBytes;
            }

            using (var inMs = new MemoryStream(rawBytes))
            using (var src = new Bitmap(inMs))
            {
                byte[] png512 = RenderArtworkCapeSheet(src, 512);
                if (png512.Length <= 1024 * 1024) return png512;
                return RenderArtworkCapeSheet(src, 256);
            }
        }

        private static byte[] RenderArtworkCapeSheet(Bitmap src, int targetWidth)
        {
            int targetHeight = targetWidth / 2;
            int s = targetWidth / 64;
            using (var dst = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(dst))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;

                using (var backing = new SolidBrush(Color.FromArgb(255, 14, 21, 38)))
                {
                    g.FillRectangle(backing, 0, 0, 22 * s, 17 * s);
                    g.FillRectangle(backing, 22 * s, 0, 24 * s, 22 * s);
                }

                DrawCoverCrop(g, src, new Rectangle(1 * s, 1 * s, 10 * s, 16 * s));
                DrawCoverCrop(g, src, new Rectangle(12 * s, 1 * s, 10 * s, 16 * s));
                using (var shade = new SolidBrush(Color.FromArgb(115, 8, 12, 24)))
                    g.FillRectangle(shade, 12 * s, 1 * s, 10 * s, 16 * s);

                DrawCoverCrop(g, src, new Rectangle(24 * s, 2 * s, 10 * s, 20 * s));
                DrawCoverCrop(g, src, new Rectangle(36 * s, 2 * s, 10 * s, 20 * s));
                using (var shadeWing = new SolidBrush(Color.FromArgb(90, 8, 12, 24)))
                    g.FillRectangle(shadeWing, 36 * s, 2 * s, 10 * s, 20 * s);

                using (var outMs = new MemoryStream())
                {
                    dst.Save(outMs, ImageFormat.Png);
                    return outMs.ToArray();
                }
            }
        }

        private static void DrawCoverCrop(Graphics g, Bitmap src, Rectangle dest)
        {
            float srcAspect = (float)src.Width / Math.Max(1, src.Height);
            float dstAspect = (float)dest.Width / Math.Max(1, dest.Height);
            float sx = 0, sy = 0, sw = src.Width, sh = src.Height;
            if (srcAspect > dstAspect)
            {
                sw = src.Height * dstAspect;
                sx = (src.Width - sw) / 2f;
            }
            else
            {
                sh = src.Width / dstAspect;
                sy = (src.Height - sh) / 2f;
            }
            g.DrawImage(src, new RectangleF(dest.X, dest.Y, dest.Width, dest.Height), new RectangleF(sx, sy, sw, sh), GraphicsUnit.Pixel);
        }

        public static BitmapSource RenderHeadFromSkinPng(byte[] skinBytes)
        {
            using (var ms = new MemoryStream(skinBytes))
            using (var src = new Bitmap(ms))
            using (var head = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
            {
                int scale = Math.Max(1, src.Width / 64);
                using (var g = Graphics.FromImage(head))
                {
                    g.InterpolationMode = scale >= 4 ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.Clear(Color.FromArgb(255, 11, 17, 30));

                    g.DrawImage(src, new Rectangle(4, 4, 56, 56), new Rectangle(8 * scale, 8 * scale, 8 * scale, 8 * scale), GraphicsUnit.Pixel);
                    if (src.Width >= 48 * scale && src.Height >= 16 * scale)
                    {
                        g.DrawImage(src, new Rectangle(0, 0, 64, 64), new Rectangle(40 * scale, 8 * scale, 8 * scale, 8 * scale), GraphicsUnit.Pixel);
                    }
                }
                return ConvertBitmapToFrozenSource(head);
            }
        }

        public static BitmapSource RenderDefaultSteveHead()
        {
            using (var head = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(head))
            {
                g.Clear(Color.FromArgb(255, 226, 178, 139));
                using (var navy = new SolidBrush(Color.FromArgb(255, 26, 39, 68)))
                using (var crimson = new SolidBrush(Color.FromArgb(255, 200, 30, 43)))
                using (var gold = new SolidBrush(Color.FromArgb(255, 250, 204, 21)))
                using (var visor = new SolidBrush(Color.FromArgb(255, 9, 13, 22)))
                using (var eyeWhite = new SolidBrush(Color.White))
                using (var iris = new SolidBrush(Color.FromArgb(255, 74, 43, 24)))
                using (var mouth = new SolidBrush(Color.FromArgb(255, 156, 90, 68)))
                {
                    g.FillRectangle(navy, 0, 0, 64, 10);
                    g.FillRectangle(crimson, 0, 10, 64, 6);
                    g.FillRectangle(gold, 24, 2, 16, 12);
                    g.FillRectangle(gold, 0, 16, 64, 4);
                    g.FillRectangle(visor, 0, 20, 64, 4);
                    g.FillRectangle(eyeWhite, 8, 32, 8, 8);
                    g.FillRectangle(iris, 16, 32, 8, 8);
                    g.FillRectangle(iris, 40, 32, 8, 8);
                    g.FillRectangle(eyeWhite, 48, 32, 8, 8);
                    g.FillRectangle(mouth, 20, 48, 24, 6);
                }
                return ConvertBitmapToFrozenSource(head);
            }
        }

        private static BitmapSource ConvertBitmapToFrozenSource(Bitmap bmp)
        {
            using (var outMs = new MemoryStream())
            {
                bmp.Save(outMs, ImageFormat.Png);
                outMs.Position = 0;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = outMs;
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
        }

        private static string ExtractError(Dictionary<string, object> dict, int statusCode)
        {
            string raw = GetStr(dict, "errorMessage") ?? GetStr(dict, "error");
            if (string.IsNullOrWhiteSpace(raw))
                return "Ошибка авторизации (HTTP " + statusCode + ").";
            if (raw.IndexOf("Invalid credentials", StringComparison.OrdinalIgnoreCase) >= 0 ||
                raw.IndexOf("Invalid username or password", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Неверный никнейм, e-mail или пароль.";
            return raw;
        }

        private static string GetStr(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return null;
            return dict[key].ToString();
        }
    }
}
