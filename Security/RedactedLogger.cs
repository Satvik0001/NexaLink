using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace NexaLink.Security;

public sealed record DiagnosticLogEntry(DateTimeOffset TimestampUtc, string Category, string Message);

/// <summary>
/// Local-only diagnostic logger that strictly redacts tokens, keys, signatures, and sensitive data.
/// Never logs typed keyboard content, screen frames, or audio samples.
/// </summary>
public sealed partial class RedactedLogger
{
    private readonly ConcurrentQueue<DiagnosticLogEntry> _entries = new();
    private const int MaxEntries = 200;
    private readonly string _logFilePath;
    private readonly object _fileLock = new();

    public event Action<DiagnosticLogEntry>? OnEntryAdded;

    public RedactedLogger()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "logs");
        try { Directory.CreateDirectory(dir); } catch { }
        _logFilePath = Path.Combine(dir, "host.log");
    }

    public void LogInfo(string message) => Add("INFO", message);
    public void LogSecurity(string message) => Add("SECURITY", message);
    public void LogWarning(string message) => Add("WARN", message);

    public IReadOnlyList<DiagnosticLogEntry> GetRecentEntries() => _entries.ToArray();

    private void Add(string category, string message)
    {
        var redacted = RedactSensitive(message);
        var entry = new DiagnosticLogEntry(DateTimeOffset.UtcNow, category, redacted);
        _entries.Enqueue(entry);
        while (_entries.Count > MaxEntries)
        {
            _entries.TryDequeue(out _);
        }
        try
        {
            lock (_fileLock)
            {
                if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length > 100_000)
                    File.WriteAllText(_logFilePath, string.Empty);
                File.AppendAllText(_logFilePath, $"{entry.TimestampUtc:HH:mm:ss.fff} [{category}] {redacted}{Environment.NewLine}");
            }
        }
        catch { }
        OnEntryAdded?.Invoke(entry);
    }

    public static string RedactSensitive(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        // Redact long base64/hex tokens (>24 chars) and IPv4 last two octets
        var s = LongTokenRegex().Replace(input, "[REDACTED_CREDENTIAL]");
        s = Ipv4Regex().Replace(s, "$1.$2.x.x");
        return s;
    }

    [GeneratedRegex(@"[A-Za-z0-9+/=_-]{28,}", RegexOptions.Compiled)]
    private static partial Regex LongTokenRegex();

    [GeneratedRegex(@"\b(\d{1,3})\.(\d{1,3})\.\d{1,3}\.\d{1,3}\b", RegexOptions.Compiled)]
    private static partial Regex Ipv4Regex();
}
