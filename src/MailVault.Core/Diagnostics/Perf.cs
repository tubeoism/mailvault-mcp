using System.Diagnostics;
using System.Globalization;

namespace MailVault.Core.Diagnostics;

/// <summary>
/// Lightweight timing of slow operations. <c>using var _ = Perf.Measure("Repository.GetStats");</c> writes one line to
/// <c>&lt;workspace&gt;\logs\perf_yyyyMMdd.log</c> when the scope takes longer than <see cref="SlowMs"/> (default 200 ms,
/// env <c>MAILVAULT_PERF_SLOW_MS</c>). Each line names the process, whether it ran on the UI thread, and the enclosing scope,
/// so a freeze of the desktop window can be traced back to the call that caused it. Never throws.
/// </summary>
public static class Perf
{
    public const string Category = "perf";
    private static readonly object Gate = new();
    private static readonly AsyncLocal<PerfScope?> Current = new();
    private static string? _logsRoot;
    private static string _process = "app";
    private static volatile PerfScope? _uiScope;

    public static int SlowMs { get; set; } = ReadSlowMs();

    /// <summary>Managed id of the UI (Dispatcher) thread, set by the desktop app; null in the CLI/MCP server.</summary>
    public static int? UiThreadId { get; set; }

    /// <summary>Innermost scope running on the UI thread right now (read by the UI responsiveness monitor).</summary>
    public static string? CurrentUiScope => _uiScope?.Path;

    /// <summary>Raised for every line written (tests, and the CLI <c>perf</c> command).</summary>
    public static event Action<string>? Logged;

    public static bool OnUiThread => UiThreadId is { } id && Environment.CurrentManagedThreadId == id;

    /// <summary>Where to log (<c>null</c> = nowhere) and the process label written on each line.</summary>
    public static void Configure(string? logsRoot, string process)
    {
        _logsRoot = logsRoot;
        _process = process;
    }

    public static PerfScope Measure(string name) => new(name);

    /// <summary>The innermost scope of the current flow, if any.</summary>
    public static PerfScope? Active => Current.Value;

    /// <summary>Writes a line regardless of the threshold (e.g. a UI stall measured by the monitor).</summary>
    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {_process} {message}";
        Logged?.Invoke(line);
        var root = _logsRoot;
        if (root is null) return;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(root);
                File.AppendAllText(Path.Combine(root, $"{Category}_{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static int ReadSlowMs() =>
        int.TryParse(Environment.GetEnvironmentVariable("MAILVAULT_PERF_SLOW_MS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) && ms >= 0
            ? ms : 200;

    /// <summary>One timed operation; nested scopes record their parent so the log shows the call path.</summary>
    public sealed class PerfScope : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly PerfScope? _parent;
        private readonly PerfScope? _uiParent;
        private readonly bool _ui;
        private string? _note;
        private TimeSpan _waited;
        private bool _disposed;

        internal PerfScope(string name)
        {
            Name = name;
            _parent = Current.Value;
            Current.Value = this;
            _ui = OnUiThread;
            if (_ui)
            {
                _uiParent = _uiScope;
                _uiScope = this;
            }
        }

        public string Name { get; }
        public string Path => _parent is null ? Name : _parent.Path + " > " + Name;
        public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_start) - _waited;

        /// <summary>Leaves out time spent waiting on purpose (get_job waitSeconds): it is not slowness.</summary>
        public void Exclude(TimeSpan waited) => _waited += waited;

        /// <summary>Extra detail written with the line when the scope turns out slow (e.g. retry count).</summary>
        public void Note(string note) => _note = _note is null ? note : _note + "; " + note;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (Current.Value == this) Current.Value = _parent;
            if (_ui && _uiScope == this) _uiScope = _uiParent;
            var ms = (long)Elapsed.TotalMilliseconds;
            if (ms < SlowMs) return;
            Write(string.Create(CultureInfo.InvariantCulture,
                $"{(_ui ? "ui" : "bg")} {ms}ms {Path}{(_note is null ? "" : " [" + _note + "]")}"));
        }
    }
}
