using System.Text.Json;

namespace UsageMeter.Core.Providers;

/// <param name="Fresh">Input, cache writes and output.</param>
/// <param name="Cached">Input read back from the prompt cache, which costs far less.</param>
public readonly record struct TokenCount(long Fresh, long Cached)
{
    public long Total => Fresh + Cached;
    public static TokenCount operator +(TokenCount a, TokenCount b) => new(a.Fresh + b.Fresh, a.Cached + b.Cached);
}

/// <summary>Adds up tokens from Claude Code's transcripts, reading only what was appended since last time.</summary>
public sealed class TranscriptTokens
{
    private sealed class FileState
    {
        public long Offset;
        public readonly Dictionary<string, (DateTimeOffset At, TokenCount Count)> Messages = [];
    }

    private readonly Dictionary<string, FileState> _files = new(StringComparer.OrdinalIgnoreCase);

    public (TokenCount FiveHours, TokenCount Week) Read(string folder, DateTimeOffset now, CancellationToken ct)
    {
        if (!Directory.Exists(folder)) return default;
        var weekAgo = now.AddDays(-7);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.jsonl", options))
        {
            if (file.LastWriteTimeUtc < weekAgo) continue;
            seen.Add(file.FullName);
            if (!_files.TryGetValue(file.FullName, out var state)) _files[file.FullName] = state = new();
            try { ReadNew(file.FullName, state, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        foreach (var gone in _files.Keys.Where(k => !seen.Contains(k)).ToList()) _files.Remove(gone);

        // A resumed or forked session copies earlier messages, so count each id once across files.
        var all = new Dictionary<string, (DateTimeOffset At, TokenCount Count)>();
        foreach (var (id, m) in _files.Values.SelectMany(s => s.Messages))
            if (!all.TryGetValue(id, out var old) || m.Count.Total > old.Count.Total) all[id] = m;

        TokenCount five = default, week = default;
        foreach (var (at, count) in all.Values)
        {
            if (at < weekAgo) continue;
            week += count;
            if (at >= now.AddHours(-5)) five += count;
        }
        return (five, week);
    }

    private static void ReadNew(string path, FileState state, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < state.Offset)
        {
            state.Offset = 0;
            state.Messages.Clear();
        }
        stream.Position = state.Offset;

        // Transcripts can be large, so read in chunks. Only whole lines are consumed; a partly written one waits.
        var buffer = new byte[1 << 20];
        var held = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (held == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
            var read = stream.Read(buffer, held, buffer.Length - held);
            if (read == 0) return;
            held += read;

            var start = 0;
            int length;
            while ((length = buffer.AsSpan(start, held - start).IndexOf((byte)'\n')) >= 0)
            {
                var line = buffer.AsMemory(start, length);
                if (line.Span.IndexOf("\"usage\""u8) >= 0) ReadLine(line, state);
                start += length + 1;
            }
            state.Offset += start;
            held -= start;
            Buffer.BlockCopy(buffer, start, buffer, 0, held);
        }
    }

    private static void ReadLine(ReadOnlyMemory<byte> line, FileState state)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (JsonPath.Text(root, "type") != "assistant" || JsonPath.Text(root, "message.id") is not { } id
                || JsonPath.Time(root, "timestamp") is not { } at) return;
            var count = new TokenCount(N("input_tokens") + N("cache_creation_input_tokens") + N("output_tokens"), N("cache_read_input_tokens"));
            // One reply spans several lines that repeat its usage; keep the largest.
            if (!state.Messages.TryGetValue(id, out var old) || count.Total > old.Count.Total) state.Messages[id] = (at, count);

            long N(string key) => (long)(JsonPath.Number(root, "message.usage." + key) ?? 0);
        }
        catch (JsonException) { }
    }
}
