using System;
using System.IO;
using System.Linq;
using System.Text;

namespace MajorCraftLauncher.Core
{
    /// <summary>
    /// Thread-safe rotating file logger storing daily launcher diagnostics in %LOCALAPPDATA%\MajorCraft\logs.
    /// Automatically sanitizes secrets and keeps the most recent 7 log files.
    /// </summary>
    public sealed class FileLogger : IDisposable
    {
        private readonly string logsDir;
        private readonly object writeLock = new object();
        private string currentLogPath;
        private StreamWriter writer;
        private bool disposed;

        public FileLogger(string logsDir)
        {
            this.logsDir = logsDir;
            try
            {
                Directory.CreateDirectory(logsDir);
                currentLogPath = Path.Combine(logsDir, "launcher-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");
                PruneOldLogs();
            }
            catch { }
        }

        public string CurrentLogPath => currentLogPath;

        public void WriteLine(string message)
        {
            if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(logsDir) || disposed) return;
            try
            {
                string todayPath = Path.Combine(logsDir, "launcher-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");
                string safe = CrashAnalyzer.SanitizeText(message);
                string line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + safe;
                lock (writeLock)
                {
                    if (disposed) return;
                    if (writer == null || !string.Equals(currentLogPath, todayPath, StringComparison.OrdinalIgnoreCase))
                    {
                        try { writer?.Dispose(); } catch { }
                        writer = null;
                        currentLogPath = todayPath;
                        var fs = new FileStream(todayPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        writer = new StreamWriter(fs, LauncherConfig.Utf8NoBom) { AutoFlush = true };
                    }
                    writer.WriteLine(line);
                }
            }
            catch
            {
                lock (writeLock)
                {
                    try { writer?.Dispose(); } catch { }
                    writer = null;
                }
            }
        }

        public void WriteException(string context, Exception ex)
        {
            if (ex == null) return;
            WriteLine("[FATAL] " + context + ": " + ex);
        }

        public void Dispose()
        {
            lock (writeLock)
            {
                if (disposed) return;
                disposed = true;
                try { writer?.Dispose(); } catch { }
                writer = null;
            }
        }

        private void PruneOldLogs()
        {
            try
            {
                var files = Directory.GetFiles(logsDir, "launcher-*.log")
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(7)
                    .ToList();
                foreach (var old in files)
                {
                    try { old.Delete(); } catch { }
                }
            }
            catch { }
        }
    }
}
