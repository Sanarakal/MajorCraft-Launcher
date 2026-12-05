using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace MajorCraftLauncher.Core
{
    public sealed class ServerPingService
    {
        private static readonly HttpClient Http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MajorCraftLauncher/" + UpdaterService.GetCurrentVersionString());
            return client;
        }

        public async Task<Tuple<ServerCatalog, byte[]>> FetchCatalogAsync(string catalogUrl, CancellationToken ct = default)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, catalogUrl))
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    var catalog = LauncherConfig.ReadJsonBytes<ServerCatalog>(bytes);
                    if (catalog?.Profiles != null && catalog.Profiles.Length > 0)
                        return Tuple.Create(catalog, bytes);
                }
            }
            catch { }
            return null;
        }

        public async Task<NewsFeed> FetchNewsAsync(string newsUrl, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(newsUrl)) return null;
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, newsUrl))
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    return LauncherConfig.ReadJsonBytes<NewsFeed>(bytes);
                }
            }
            catch { }
            return null;
        }

        public async Task<ServerStatusInfo> FetchStatusAsync(string siteOrigin, string serverAddress, CancellationToken ct = default)
        {
            var direct = await PingMinecraftTcpAsync(serverAddress, ct).ConfigureAwait(false);
            if (direct != null && direct.Online)
                return direct;

            if (!string.IsNullOrWhiteSpace(siteOrigin))
            {
                try
                {
                    string url = siteOrigin.TrimEnd('/') + "/api/status";
                    using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                    using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                    {
                        if (resp.IsSuccessStatusCode)
                        {
                            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            var json = new JavaScriptSerializer();
                            var dict = json.DeserializeObject(text) as Dictionary<string, object>;
                            if (dict != null)
                            {
                                bool online = dict.ContainsKey("online") && Convert.ToBoolean(dict["online"]);
                                var info = new ServerStatusInfo
                                {
                                    Online = online,
                                    Players = dict.ContainsKey("players") && dict["players"] != null ? Convert.ToInt32(dict["players"]) : 0,
                                    MaxPlayers = dict.ContainsKey("maxPlayers") && dict["maxPlayers"] != null ? Convert.ToInt32(dict["maxPlayers"]) : 24,
                                    LatencyMs = dict.ContainsKey("latencyMs") && dict["latencyMs"] != null ? Convert.ToInt32(dict["latencyMs"]) : 0,
                                    Motd = dict.ContainsKey("motd") && dict["motd"] != null ? dict["motd"].ToString() : ""
                                };
                                if (dict.ContainsKey("sample") && dict["sample"] is object[] sample)
                                {
                                    foreach (var p in sample)
                                    {
                                        if (p != null && !string.IsNullOrWhiteSpace(p.ToString()))
                                            info.PlayerNames.Add(p.ToString());
                                    }
                                }
                                return info;
                            }
                        }
                    }
                }
                catch { }
            }

            return new ServerStatusInfo { Online = false, Players = 0, MaxPlayers = 24 };
        }

        public static async Task<ServerStatusInfo> PingMinecraftTcpAsync(string address, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(address)) return null;
            string host = address.Trim();
            int port = 25565;
            int idx = host.LastIndexOf(':');
            if (idx > 0 && int.TryParse(host.Substring(idx + 1), out int parsedPort) && parsedPort > 0 && parsedPort <= 65535)
            {
                port = parsedPort;
                host = host.Substring(0, idx);
            }

            try
            {
                var sw = Stopwatch.StartNew();
                using (var client = new TcpClient())
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(3500);
                    using (cts.Token.Register(() => { try { client.Close(); } catch { } }))
                    {
                        await client.ConnectAsync(host, port).ConfigureAwait(false);
                        sw.Stop();
                        int latency = (int)Math.Max(1, sw.ElapsedMilliseconds);

                        var stream = client.GetStream();
                        stream.ReadTimeout = 3000;
                        stream.WriteTimeout = 3000;

                        return await Task.Run(() =>
                        {
                            using (var handshake = new MemoryStream())
                            {
                                handshake.WriteByte(0x00);
                                WriteVarInt(handshake, 767);
                                byte[] hostBytes = Encoding.UTF8.GetBytes(host);
                                WriteVarInt(handshake, hostBytes.Length);
                                handshake.Write(hostBytes, 0, hostBytes.Length);
                                handshake.WriteByte((byte)(port >> 8));
                                handshake.WriteByte((byte)(port & 0xFF));
                                handshake.WriteByte(0x01);

                                using (var req = new MemoryStream())
                                {
                                    WriteVarInt(req, (int)handshake.Length);
                                    handshake.WriteTo(req);
                                    req.WriteByte(0x01);
                                    req.WriteByte(0x00);
                                    req.WriteTo(stream);
                                }
                            }

                            int packetLen = ReadVarInt(stream);
                            if (packetLen < 3 || packetLen > 512 * 1024) return null;
                            byte[] packetBuf = ReadExact(stream, packetLen);
                            using (var pms = new MemoryStream(packetBuf))
                            {
                                int packetId = ReadVarInt(pms);
                                if (packetId != 0x00) return null;
                                int strLen = ReadVarInt(pms);
                                byte[] jsonBytes = ReadExact(pms, strLen);
                                string jsonStr = Encoding.UTF8.GetString(jsonBytes);
                                var json = new JavaScriptSerializer();
                                var root = json.DeserializeObject(jsonStr) as Dictionary<string, object>;
                                if (root == null) return null;

                                var status = new ServerStatusInfo { Online = true, LatencyMs = latency };
                                if (root.ContainsKey("players") && root["players"] is Dictionary<string, object> players)
                                {
                                    if (players.ContainsKey("online")) status.Players = Convert.ToInt32(players["online"]);
                                    if (players.ContainsKey("max")) status.MaxPlayers = Convert.ToInt32(players["max"]);
                                    if (players.ContainsKey("sample") && players["sample"] is object[] sample)
                                    {
                                        foreach (var item in sample)
                                        {
                                            if (item is Dictionary<string, object> p && p.ContainsKey("name") && p["name"] != null)
                                                status.PlayerNames.Add(p["name"].ToString());
                                        }
                                    }
                                }
                                if (root.ContainsKey("version") && root["version"] is Dictionary<string, object> ver && ver.ContainsKey("name"))
                                    status.VersionName = ver["name"]?.ToString();
                                return status;
                            }
                        }, cts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static void WriteVarInt(Stream s, int value)
        {
            uint v = unchecked((uint)value);
            while (v >= 0x80)
            {
                s.WriteByte((byte)((v & 0x7F) | 0x80));
                v >>= 7;
            }
            s.WriteByte((byte)v);
        }

        private static int ReadVarInt(Stream s)
        {
            int numRead = 0, result = 0;
            byte read;
            do
            {
                int b = s.ReadByte();
                if (b < 0) throw new EndOfStreamException();
                read = (byte)b;
                int value = read & 0x7F;
                result |= value << (7 * numRead);
                numRead++;
                if (numRead > 5) throw new InvalidDataException("VarInt too big");
            } while ((read & 0x80) != 0);
            return result;
        }

        private static byte[] ReadExact(Stream s, int count)
        {
            var buf = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = s.Read(buf, offset, count - offset);
                if (read <= 0) throw new EndOfStreamException();
                offset += read;
            }
            return buf;
        }
    }
}
