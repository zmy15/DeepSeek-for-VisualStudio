using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;

namespace BenchmarkRunner
{
    /// <summary>
    /// Captures compression-related production log lines into an isolated,
    /// per-scenario buffer for archive and sidecar output.
    /// </summary>
    internal sealed class CompressionLogRecorder : IDisposable
    {
        private readonly object _lock = new();
        private readonly List<string> _lines = new();
        private bool _disposed;

        public CompressionLogRecorder()
        {
            Logger.LogWritten += OnLogWritten;
        }

        public IReadOnlyList<string> Snapshot()
        {
            lock (_lock)
            {
                return _lines.ToArray();
            }
        }

        private void OnLogWritten(string line)
        {
            if (string.IsNullOrWhiteSpace(line)
                || (!line.Contains(
                        "[ContextCompression]",
                        StringComparison.Ordinal)
                    && !line.Contains(
                        "[ToolLoopCompression]",
                        StringComparison.Ordinal)
                    && !line.Contains(
                        "[ContextCompressor]",
                        StringComparison.Ordinal)))
            {
                return;
            }

            lock (_lock)
            {
                if (!_disposed)
                    _lines.Add(line);
            }
        }

        public void Dispose()
        {
            Logger.LogWritten -= OnLogWritten;
            lock (_lock)
            {
                _disposed = true;
            }
        }
    }
}
