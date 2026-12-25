using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.IO;
using System.Text;

namespace BenchmarkRunner
{
    /// <summary>
    /// Captures the complete headless scenario output: runner console events and
    /// production Logger lines emitted by Agents and tool execution.
    /// </summary>
    internal sealed class ScenarioLogRecorder : IDisposable
    {
        private readonly object _gate = new();
        private readonly TextWriter _originalOut;
        private readonly TextWriter _originalError;
        private readonly StreamWriter _writer;
        private readonly StringBuilder _snapshot = new();
        private readonly LogLevel _previousLevel;
        private bool _disposed;

        public ScenarioLogRecorder(string path)
        {
            string fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            _originalOut = Console.Out;
            _originalError = Console.Error;
            _writer = new StreamWriter(
                new FileStream(
                    fullPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.Read),
                new UTF8Encoding(false))
            {
                AutoFlush = true,
            };

            _previousLevel = Logger.Level;
            Logger.Level = LogLevel.Debug;
            Logger.LogWritten += OnLogWritten;
            Console.SetOut(new TeeTextWriter(_originalOut, WriteOutput));
            Console.SetError(new TeeTextWriter(_originalError, WriteOutput));
        }

        public string Snapshot()
        {
            lock (_gate)
            {
                _writer.Flush();
                return _snapshot.ToString();
            }
        }

        private void OnLogWritten(string line)
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _writer.WriteLine(line);
                _snapshot.AppendLine(line);
            }
        }

        private void WriteOutput(string text)
        {
            if (text.Length == 0)
                return;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _writer.Write(text);
                _snapshot.Append(text);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
            }

            Logger.LogWritten -= OnLogWritten;
            Logger.Level = _previousLevel;
            Console.SetOut(_originalOut);
            Console.SetError(_originalError);

            lock (_gate)
            {
                _writer.Flush();
                _writer.Dispose();
            }
        }

        private sealed class TeeTextWriter : TextWriter
        {
            private readonly TextWriter _primary;
            private readonly Action<string> _secondary;

            public TeeTextWriter(
                TextWriter primary,
                Action<string> secondary)
            {
                _primary = primary;
                _secondary = secondary;
            }

            public override Encoding Encoding => _primary.Encoding;

            public override void Write(char value)
            {
                _primary.Write(value);
                _secondary(value.ToString());
            }

            public override void Write(string? value)
            {
                if (value == null)
                    return;
                _primary.Write(value);
                _secondary(value);
            }

            public override void WriteLine()
            {
                _primary.WriteLine();
                _secondary(Environment.NewLine);
            }

            public override void WriteLine(string? value)
            {
                _primary.WriteLine(value);
                _secondary((value ?? string.Empty) + Environment.NewLine);
            }

            public override void Flush()
            {
                _primary.Flush();
            }
        }
    }
}
