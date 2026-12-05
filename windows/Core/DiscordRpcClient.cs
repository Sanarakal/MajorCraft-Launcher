using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace MajorCraftLauncher.Core
{
    /// <summary>
    /// Zero-dependency Discord Rich Presence IPC client over Windows named pipe (discord-ipc-0..9).
    /// Silently no-ops when Discord desktop client is not running.
    /// </summary>
    public sealed class DiscordRpcClient : IDisposable
    {
        // Standard Minecraft Java Edition Discord Application ID (fallback public app ID for rich presence display)
        private const string DefaultClientId = "1314268432975429642";

        private readonly object sync = new object();
        private NamedPipeClientStream pipe;
        private bool connected;
        private bool disposed;

        public bool Enabled { get; set; } = true;

        public void UpdatePresenceAsync(string details, string state, long? startTimestampUnix = null)
        {
            if (!Enabled || disposed) return;
            Task.Run(() =>
            {
                lock (sync)
                {
                    if (disposed || !Enabled) return;
                    try
                    {
                        if (!EnsureConnected()) return;
                        var activity = new Dictionary<string, object>
                        {
                            ["details"] = details ?? "МайорКрафт · world404.ru",
                            ["state"] = state ?? "Minecraft 1.21.1 Fabric",
                            ["buttons"] = new object[]
                            {
                                new Dictionary<string, object>
                                {
                                    ["label"] = "Портал world404.ru",
                                    ["url"] = "https://world404.ru"
                                }
                            }
                        };
                        if (startTimestampUnix.HasValue)
                        {
                            activity["timestamps"] = new Dictionary<string, object>
                            {
                                ["start"] = startTimestampUnix.Value
                            };
                        }

                        var payload = new Dictionary<string, object>
                        {
                            ["cmd"] = "SET_ACTIVITY",
                            ["args"] = new Dictionary<string, object>
                            {
                                ["pid"] = Process.GetCurrentProcess().Id,
                                ["activity"] = activity
                            },
                            ["nonce"] = Guid.NewGuid().ToString("N")
                        };
                        WriteFrame(1, new JavaScriptSerializer().Serialize(payload));
                    }
                    catch
                    {
                        DisconnectInternal();
                    }
                }
            });
        }

        public void ClearPresenceAsync()
        {
            if (disposed) return;
            Task.Run(() =>
            {
                lock (sync)
                {
                    if (!connected || pipe == null) return;
                    try
                    {
                        var payload = new Dictionary<string, object>
                        {
                            ["cmd"] = "SET_ACTIVITY",
                            ["args"] = new Dictionary<string, object>
                            {
                                ["pid"] = Process.GetCurrentProcess().Id
                            },
                            ["nonce"] = Guid.NewGuid().ToString("N")
                        };
                        WriteFrame(1, new JavaScriptSerializer().Serialize(payload));
                    }
                    catch
                    {
                        DisconnectInternal();
                    }
                }
            });
        }

        private bool EnsureConnected()
        {
            if (connected && pipe != null && pipe.IsConnected) return true;
            DisconnectInternal();

            for (int i = 0; i <= 9; i++)
            {
                NamedPipeClientStream candidate = null;
                try
                {
                    candidate = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut, PipeOptions.None);
                    candidate.Connect(120);
                    pipe = candidate;
                    var hs = new Dictionary<string, object>
                    {
                        ["v"] = 1,
                        ["client_id"] = DefaultClientId
                    };
                    WriteFrame(0, new JavaScriptSerializer().Serialize(hs));
                    // Consume handshake reply frame (best-effort with bounded timeout)
                    ReadFrameBestEffort(450);
                    connected = true;
                    return true;
                }
                catch
                {
                    try { candidate?.Dispose(); } catch { }
                    pipe = null;
                }
            }
            return false;
        }

        private void ReadFrameBestEffort(int timeoutMs)
        {
            if (pipe == null || !pipe.IsConnected) return;
            try
            {
                var readTask = Task.Run(() =>
                {
                    byte[] header = new byte[8];
                    int read = 0;
                    while (read < 8)
                    {
                        int n = pipe.Read(header, read, 8 - read);
                        if (n <= 0) return;
                        read += n;
                    }
                    int len = BitConverter.ToInt32(header, 4);
                    if (len > 0 && len <= 65536)
                    {
                        byte[] payload = new byte[len];
                        int pr = 0;
                        while (pr < len)
                        {
                            int n = pipe.Read(payload, pr, len - pr);
                            if (n <= 0) break;
                            pr += n;
                        }
                    }
                });
                readTask.Wait(timeoutMs);
            }
            catch { }
        }

        private void WriteFrame(int opcode, string jsonText)
        {
            if (pipe == null || !pipe.IsConnected) throw new IOException("Discord pipe closed");
            byte[] data = Encoding.UTF8.GetBytes(jsonText);
            byte[] packet = new byte[8 + data.Length];
            BitConverter.GetBytes(opcode).CopyTo(packet, 0);
            BitConverter.GetBytes(data.Length).CopyTo(packet, 4);
            Buffer.BlockCopy(data, 0, packet, 8, data.Length);
            pipe.Write(packet, 0, packet.Length);
            pipe.Flush();
        }

        private void DisconnectInternal()
        {
            connected = false;
            try { pipe?.Dispose(); } catch { }
            pipe = null;
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                DisconnectInternal();
            }
        }
    }
}
