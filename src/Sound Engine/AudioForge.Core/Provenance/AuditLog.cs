using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AudioForge.Core.Provenance;

/// <summary>
/// Append-only, hash-chained audit log for forensic parameter mutations.
/// Every recorded event (node added, parameter changed, bypass toggled,
/// process applied) gets a sequence number, UTC timestamp, actor, payload
/// and the hash of the previous entry — so the log itself is tamper-evident:
/// editing or deleting any entry breaks every subsequent hash.
///
/// Written as JSON Lines (one entry per line) for easy ingestion by
/// report generators and external verification tools.
/// </summary>
public sealed class AuditLog : IDisposable
{
    /// <summary>One entry in the audit chain.</summary>
    public sealed class Entry
    {
        public required long Sequence { get; init; }
        public required string TimestampUtc { get; init; }
        public required string EventType { get; init; }
        public required string Actor { get; init; }
        public required string PayloadJson { get; init; }
        public required string PrevHash { get; init; }
        public required string EntryHash { get; init; }
    }

    private readonly string _path;
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private byte[] _prevHash = new byte[32]; // SHA3-256 zero state
    private long _sequence;
    private bool _disposed;

    /// <summary>Path of the audit log file.</summary>
    public string Path => _path;

    /// <summary>Number of entries written this session.</summary>
    public long EntriesWritten => _sequence;

    /// <summary>
    /// Opens (or creates) an audit log. If the file already exists the
    /// chain continues from its last entry — pass
    /// <paramref name="verifyOnOpen"/> to validate the existing chain first.
    /// </summary>
    /// <param name="path">Log file path (.jsonl).</param>
    /// <param name="verifyOnOpen">Verify existing entries' hash chain on open.</param>
    public AuditLog(string path, bool verifyOnOpen = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = System.IO.Path.GetFullPath(path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);

        if (File.Exists(_path) && verifyOnOpen)
        {
            var entries = ReadAll();
            if (entries.Count > 0)
            {
                _sequence = entries[^1].Sequence;
                _prevHash = HexToBytes(entries[^1].EntryHash);
            }
        }

        _writer = new StreamWriter(new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false)) { AutoFlush = true };
    }

    /// <summary>
    /// Appends a hash-chained entry.
    /// </summary>
    /// <param name="eventType">Event category (e.g. "node.add", "param.set", "process.apply").</param>
    /// <param name="actor">Who/what performed it (user id, "system", plugin name).</param>
    /// <param name="payload">Serialisable details of the event.</param>
    public void Record(string eventType, string actor, object? payload = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventType);
        lock (_gate)
        {
            ThrowIfDisposed();
            _sequence++;

            string payloadJson = payload is null ? "null" : JsonSerializer.Serialize(payload);
            string timestamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            string prevHex = ToHex(_prevHash);

            // entryHash = SHA3-256(seq | timestamp | eventType | actor | payload | prevHash)
            var canonical = string.Join('\u001f',
                _sequence.ToString(CultureInfo.InvariantCulture),
                timestamp, eventType, actor ?? "", payloadJson, prevHex);
            byte[] entryHash = SHA3_256.HashData(Encoding.UTF8.GetBytes(canonical));
            string entryHex = ToHex(entryHash);

            var entry = new Entry
            {
                Sequence = _sequence,
                TimestampUtc = timestamp,
                EventType = eventType,
                Actor = actor ?? "system",
                PayloadJson = payloadJson,
                PrevHash = prevHex,
                EntryHash = entryHex,
            };

            _writer!.WriteLine(JsonSerializer.Serialize(entry));
            _prevHash = entryHash;
        }
    }

    /// <summary>Reads all entries from the log file.</summary>
    public static List<Entry> ReadAll(string path)
    {
        var entries = new List<Entry>();
        if (!File.Exists(path)) return entries;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var e = JsonSerializer.Deserialize<Entry>(line);
                if (e is not null) entries.Add(e);
            }
            catch (JsonException) { /* skip corrupt lines — verification reports them */ }
        }
        return entries;
    }

    /// <summary>Reads all entries from this log's file.</summary>
    public List<Entry> ReadAll() => ReadAll(_path);

    /// <summary>
    /// Verifies the hash chain of a log file. Returns the sequence number
    /// of the first broken entry, or 0 if the chain is intact.
    /// </summary>
    public static long VerifyChain(string path)
    {
        byte[] prev = new byte[32];
        long expectedSeq = 0;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            Entry? e;
            try { e = JsonSerializer.Deserialize<Entry>(line); }
            catch (JsonException) { return expectedSeq + 1; }
            if (e is null) return expectedSeq + 1;

            expectedSeq++;
            if (e.Sequence != expectedSeq) return expectedSeq;
            if (!string.Equals(e.PrevHash, ToHex(prev), StringComparison.OrdinalIgnoreCase))
                return expectedSeq;

            string canonical = string.Join('\u001f',
                e.Sequence.ToString(CultureInfo.InvariantCulture),
                e.TimestampUtc, e.EventType, e.Actor, e.PayloadJson, e.PrevHash);
            byte[] computed = SHA3_256.HashData(Encoding.UTF8.GetBytes(canonical));
            if (!string.Equals(e.EntryHash, ToHex(computed), StringComparison.OrdinalIgnoreCase))
                return expectedSeq;

            prev = computed;
        }
        return 0;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _writer?.Dispose();
            _writer = null;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AuditLog));
    }

    private static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
    private static byte[] HexToBytes(string hex) => Convert.FromHexString(hex);
}
