using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace LivingEcosystem.Core.Diagnostics;

[Flags]
public enum LogSegment : uint
{
    None = 0,
    Core = 1 << 0,
    Economy = 1 << 1,
    War = 1 << 2,
    StrategicAi = 1 << 3,
    Diplomacy = 1 << 4,
    SaveLoad = 1 << 5,
    Bridge = 1 << 6,
    Commands = 1 << 7,
    Dialogue = 1 << 8,
    Ui = 1 << 9,
    All = Core | Economy | War | StrategicAi | Diplomacy | SaveLoad | Bridge | Commands | Dialogue | Ui
}

public enum LogLevel : byte
{
    Debug = 0,
    Info = 1,
    Warning = 2,
    Error = 3
}

public enum LogExportFormat : byte
{
    Txt = 0,
    Json = 1,
    Csv = 2
}

public sealed record LogEntry(
    long Sequence,
    ulong StrategicTick,
    LogSegment Segment,
    LogLevel Level,
    string Operation,
    string Message,
    string? ReturnValue = null,
    string? ErrorDetail = null);

/// <summary>
/// Zero-allocation interpolated string handler for EcosystemLogger (fixes FPS-3).
/// When logging (or the target segment/level) is disabled, C# skips all string formatting and allocates 0 bytes.
/// </summary>
[InterpolatedStringHandler]
public ref struct EcosystemLogStringHandler
{
    private DefaultInterpolatedStringHandler _inner;
    private readonly bool _enabled;

    public bool IsEnabled => _enabled;

    public EcosystemLogStringHandler(
        int literalLength,
        int formattedCount,
        EcosystemLogger logger,
        LogSegment segment,
        out bool shouldAppend)
    {
        _enabled = logger.IsEnabled(segment, LogLevel.Debug);
        shouldAppend = _enabled;
        _inner = _enabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value)
    {
        if (_enabled) _inner.AppendLiteral(value);
    }

    public void AppendFormatted<T>(T value)
    {
        if (_enabled) _inner.AppendFormatted(value);
    }

    public void AppendFormatted<T>(T value, string? format)
    {
        if (_enabled) _inner.AppendFormatted(value, format);
    }

    public string ToStringAndClear() => _enabled ? _inner.ToStringAndClear() : string.Empty;
}

/// <summary>
/// Thread-safe, deterministic-safe structured logger with per-segment toggles,
/// level filtering, O(1) ring queue, zero-alloc disabled path (FPS-3),
/// non-blocking deferred host-sink draining (FPS-4), and TXT/JSON/CSV export.
/// Never enters StateHasher so toggling logging never breaks MeitouClient determinism.
/// </summary>
public sealed class EcosystemLogger
{
    private const int MaxDeferredHostLines = 512;

    private readonly object _gate = new();
    private readonly Queue<LogEntry> _entries = new();
    private readonly ConcurrentQueue<string> _deferredHostLines = new();
    private int _deferredHostCount;
    private long _sequence;

    private volatile bool _enabled = true;
    private volatile int _minimumLevel = (int)LogLevel.Info;
    private volatile uint _enabledSegments = (uint)LogSegment.All;
    private volatile bool _mirrorToHostLog = true;
    private volatile bool _deferHostSinkToFrame;
    private volatile int _maxEntries = 5000;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public LogLevel MinimumLevel
    {
        get => (LogLevel)_minimumLevel;
        set => _minimumLevel = (int)value;
    }

    public LogSegment EnabledSegments
    {
        get => (LogSegment)_enabledSegments;
        set
        {
            lock (_gate)
            {
                _enabledSegments = (uint)(value & LogSegment.All);
            }
        }
    }

    public int MaxEntries
    {
        get => _maxEntries;
        set
        {
            int clamped = Math.Max(16, value);
            lock (_gate)
            {
                _maxEntries = clamped;
                while (_entries.Count > clamped)
                {
                    _entries.Dequeue();
                }
            }
        }
    }

    public bool MirrorToHostLog
    {
        get => _mirrorToHostLog;
        set => _mirrorToHostLog = value;
    }

    /// <summary>
    /// When true (default in MeitouClient), HostSink lines for non-Error entries are queued lock-free
    /// and drained in batches on the host thread via DrainHostSink() to avoid synchronous disk I/O
    /// on the simulation tick thread (fixes FPS-4).
    /// </summary>
    public bool DeferHostSinkToFrame
    {
        get => _deferHostSinkToFrame;
        set => _deferHostSinkToFrame = value;
    }

    /// <summary>Optional host sink (e.g. MeitouClient's ModContext.Log).</summary>
    public Action<string>? HostSink { get; set; }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsEnabled(LogSegment segment, LogLevel level)
    {
        if (!_enabled) return false;
        if ((int)level < _minimumLevel) return false;
        return (_enabledSegments & (uint)segment) != 0;
    }

    public void SetSegmentEnabled(LogSegment segment, bool enabled)
    {
        lock (_gate)
        {
            if (enabled) _enabledSegments |= (uint)segment;
            else _enabledSegments &= ~(uint)segment;
        }
    }

    public void Log(
        ulong strategicTick,
        LogSegment segment,
        LogLevel level,
        string operation,
        string message,
        string? returnValue = null,
        string? errorDetail = null)
    {
        if (!IsEnabled(segment, level)) return;

        LogEntry entry;
        Action<string>? sink;
        bool mirror;
        lock (_gate)
        {
            if (!IsEnabled(segment, level)) return;

            entry = new LogEntry(
                ++_sequence,
                strategicTick,
                segment,
                level,
                operation,
                message,
                returnValue,
                errorDetail);

            _entries.Enqueue(entry);
            int limit = _maxEntries;
            while (_entries.Count > limit)
            {
                _entries.Dequeue();
            }

            sink = HostSink;
            mirror = _mirrorToHostLog;
        }

        if (mirror && sink is not null)
        {
            string formatted = FormatLine(entry);
            if (_deferHostSinkToFrame && level != LogLevel.Error)
            {
                if (Interlocked.Increment(ref _deferredHostCount) <= MaxDeferredHostLines)
                {
                    _deferredHostLines.Enqueue(formatted);
                }
                else
                {
                    Interlocked.Decrement(ref _deferredHostCount);
                }
            }
            else
            {
                try
                {
                    sink(formatted);
                }
                catch
                {
                    // Never let logging sink failures interrupt simulation
                }
            }
        }
    }

    /// <summary>
    /// Drains up to maxLines deferred log lines to HostSink on the host thread (fixes FPS-4).
    /// Zero allocations when empty.
    /// </summary>
    public int DrainHostSink(int maxLines = 16)
    {
        if (Volatile.Read(ref _deferredHostCount) <= 0) return 0;
        var sink = HostSink;
        if (sink is null)
        {
            while (_deferredHostLines.TryDequeue(out _))
            {
                Interlocked.Decrement(ref _deferredHostCount);
            }
            return 0;
        }

        int drained = 0;
        while (drained < maxLines && _deferredHostLines.TryDequeue(out var line))
        {
            Interlocked.Decrement(ref _deferredHostCount);
            drained++;
            try
            {
                sink(line);
            }
            catch
            {
                // Keep draining safely
            }
        }
        return drained;
    }

    public void Debug(ulong tick, LogSegment seg, string op, string msg, string? ret = null)
        => Log(tick, seg, LogLevel.Debug, op, msg, ret);

    public void Debug(
        ulong tick,
        LogSegment seg,
        string op,
        [InterpolatedStringHandlerArgument("", nameof(seg))] ref EcosystemLogStringHandler msg)
    {
        if (msg.IsEnabled)
        {
            Log(tick, seg, LogLevel.Debug, op, msg.ToStringAndClear());
        }
    }

    public void Info(ulong tick, LogSegment seg, string op, string msg, string? ret = null)
        => Log(tick, seg, LogLevel.Info, op, msg, ret);

    public void Warn(ulong tick, LogSegment seg, string op, string msg, string? ret = null)
        => Log(tick, seg, LogLevel.Warning, op, msg, ret);

    public void Error(ulong tick, LogSegment seg, string op, string msg, Exception? ex = null)
    {
        string? detail = ex is null
            ? null
            : ex.InnerException is null
                ? $"{ex.GetType().Name}: {ex.Message}"
                : $"{ex.GetType().Name}: {ex.Message} (Inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message})";
        Log(tick, seg, LogLevel.Error, op, msg, null, detail);
    }

    public IReadOnlyList<LogEntry> Snapshot(LogSegment? segmentFilter = null, int? tailCount = null)
    {
        lock (_gate)
        {
            IEnumerable<LogEntry> query = _entries;
            if (segmentFilter is { } seg && seg != LogSegment.All)
            {
                query = query.Where(e => (e.Segment & seg) != 0);
            }

            var list = query.ToList();
            if (tailCount is { } n && n > 0 && list.Count > n)
            {
                return list.GetRange(list.Count - n, n);
            }
            return list;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public string FormatStatus()
    {
        lock (_gate)
        {
            return $"[LE-Log] Enabled={Enabled} | Level>={MinimumLevel} | MirrorHost={MirrorToHostLog} | Buffered={_entries.Count}/{MaxEntries} | Segments={EnabledSegments}";
        }
    }

    public string ExportToFile(string filePath, LogExportFormat format, LogSegment? segmentFilter = null)
    {
        return ExportSnapshotToFile(Snapshot(segmentFilter), filePath, format);
    }

    public static string ExportSnapshotToFile(IReadOnlyList<LogEntry> entries, string filePath, LogExportFormat format)
    {
        string fullPath = Path.GetFullPath(filePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string content = format switch
        {
            LogExportFormat.Json => ExportJson(entries),
            LogExportFormat.Csv => ExportCsv(entries),
            _ => ExportTxt(entries)
        };

        File.WriteAllText(fullPath, content, Encoding.UTF8);
        return fullPath;
    }

    public static string FormatLine(LogEntry e)
    {
        var sb = new StringBuilder();
        sb.Append($"[#{e.Sequence:D5}][T{e.StrategicTick}][{e.Segment}][{e.Level}] {e.Operation}: {e.Message}");
        if (!string.IsNullOrEmpty(e.ReturnValue))
        {
            sb.Append($" => {e.ReturnValue}");
        }
        if (!string.IsNullOrEmpty(e.ErrorDetail))
        {
            sb.Append($" | ERROR: {e.ErrorDetail}");
        }
        return sb.ToString();
    }

    private static string ExportTxt(IReadOnlyList<LogEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# LivingEcosystem Diagnostic Log Export (UTC {DateTimeOffset.UtcNow:O})");
        sb.AppendLine($"# Total entries: {entries.Count}");
        foreach (var e in entries)
        {
            sb.AppendLine(FormatLine(e));
        }
        return sb.ToString();
    }

    private static string ExportJson(IReadOnlyList<LogEntry> entries)
    {
        var payload = new
        {
            exportedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            totalEntries = entries.Count,
            entries
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ExportCsv(IReadOnlyList<LogEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Sequence,StrategicTick,Segment,Level,Operation,Message,ReturnValue,ErrorDetail");
        foreach (var e in entries)
        {
            sb.Append(e.Sequence).Append(',')
              .Append(e.StrategicTick).Append(',')
              .Append(e.Segment).Append(',')
              .Append(e.Level).Append(',')
              .Append(CsvEscape(e.Operation)).Append(',')
              .Append(CsvEscape(e.Message)).Append(',')
              .Append(CsvEscape(e.ReturnValue)).Append(',')
              .AppendLine(CsvEscape(e.ErrorDetail));
        }
        return sb.ToString();
    }

    private static string CsvEscape(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
        {
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
        return s;
    }

    private static bool IsPureNumeric(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return false;
        int start = (trimmed[0] == '+' || trimmed[0] == '-') ? 1 : 0;
        if (start == trimmed.Length) return false;
        for (int i = start; i < trimmed.Length; i++)
        {
            if (!char.IsDigit(trimmed[i])) return false;
        }
        return true;
    }

    public static bool TryParseSegment(string text, out LogSegment segment)
    {
        segment = LogSegment.None;
        if (string.IsNullOrWhiteSpace(text) || IsPureNumeric(text)) return false;
        if (!Enum.TryParse(text, ignoreCase: true, out segment)) return false;
        return segment != LogSegment.None && (segment & ~LogSegment.All) == 0;
    }

    public static bool TryParseLevel(string text, out LogLevel level)
    {
        level = default;
        if (string.IsNullOrWhiteSpace(text) || IsPureNumeric(text)) return false;
        return Enum.TryParse(text, ignoreCase: true, out level) && Enum.IsDefined(level);
    }

    public static bool TryParseExportFormat(string text, out LogExportFormat format)
    {
        format = default;
        if (string.IsNullOrWhiteSpace(text) || IsPureNumeric(text)) return false;
        return Enum.TryParse(text, ignoreCase: true, out format) && Enum.IsDefined(format);
    }

    public static bool TryParseStrictBool(string text, out bool value)
    {
        if (text.Equals("on", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            text == "1")
        {
            value = true;
            return true;
        }
        if (text.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            text == "0")
        {
            value = false;
            return true;
        }
        value = false;
        return false;
    }
}
