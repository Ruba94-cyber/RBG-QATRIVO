using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Lightweight append-only (logical) record of distinct TICKET states observed by TestLoom.
/// It never claims the observation timestamp is the actual Ticketing transition timestamp.
/// Files are per device, so different PCs never overwrite one another's history. A device keeps at most
/// <see cref="ShardCount"/> files per project: few enough to spare OneDrive thousands of tiny files, small
/// enough (tens of KB) that a status change does not re-upload the whole history. The per-ticket files
/// written by previous versions are still read, and moved away by <see cref="CompactLegacyFiles"/>.
/// The first observation is a baseline, NOT a reconstructed historic workflow.
/// </summary>
public sealed class PolarionStatusHistoryService(DataPaths paths, string? deviceId = null)
{
    private static readonly Regex KeyPattern = new("^[A-Za-z][A-Za-z0-9_]*-[0-9]+$", RegexOptions.CultureInvariant);
    private static readonly Regex ProjectPattern = new("^[A-Za-z][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _device = ValidateDevice(deviceId ?? DeviceIdentityService.GetOrCreate());
    private const int ShardCount = 16;
    // Parsed shards reused within one report batch; revalidated against the file on every access.
    private readonly ConcurrentDictionary<string, (DateTime Written, long Length, Shard Content)> _read =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed class Shard
    {
        public string ProjectId { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public Dictionary<string, History> Tickets { get; set; } = new();
    }

    /// <summary>Per-ticket files folded into the compact ones, and files left in place for manual review.</summary>
    public sealed record Compaction(int Compacted, int Skipped);

    public sealed class Observation
    {
        public string Status { get; set; } = "";
        public string Resolution { get; set; } = "";
        /// <summary>Time TestLoom first saw this state, not when Ticketing entered it.</summary>
        public DateTimeOffset FirstSeenUtc { get; set; }
        /// <summary>Ticketing work-item "updated"; this may refer to OTHER fields, not status.</summary>
        public DateTimeOffset? PolarionUpdatedUtc { get; set; }
    }

    public sealed class History
    {
        public string ProjectId { get; set; } = "";
        public string TicketId { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public DateTimeOffset? PolarionCreatedUtc { get; set; }
        /// <summary>Real Ticketing resolution time (resolvedOn) from the most recent observation; cleared on reopen.</summary>
        public DateTimeOffset? PolarionResolvedUtc { get; set; }
        public DateTimeOffset LastObservedUtc { get; set; }
        /// <summary>Most recent Ticketing update, even for edits unrelated to status.</summary>
        public DateTimeOffset? LastPolarionUpdatedUtc { get; set; }
        public List<Observation> Observations { get; set; } = new();
    }

    public void Observe(PolarionTicketSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.RetrievedAtUtc == default || snapshot.RetrievedAtUtc > DateTimeOffset.UtcNow.AddMinutes(2))
            throw new InvalidDataException("TICKET observation has no trustworthy retrieval time.");
        var legacyFile = DeviceFile(snapshot.ProjectId, snapshot.Id, _device);
        var file = ShardFile(Path.GetDirectoryName(legacyFile)!, snapshot.Id);
        var key = snapshot.Id.ToUpperInvariant();
        WithShardLock(file, () =>
        {
            var shard = LoadShard(file) ?? new Shard { ProjectId = snapshot.ProjectId, DeviceId = _device };
            var stored = shard.Tickets.GetValueOrDefault(key);
            var legacy = LoadFile(legacyFile);
            foreach (var existing in new[] { stored, legacy })
                if (existing is not null && !Belongs(existing, snapshot.ProjectId, snapshot.Id, _device))
                    throw new InvalidDataException("TICKET status history identity mismatch.");
            var history = Combine(stored, legacy) ?? new History
            {
                ProjectId = snapshot.ProjectId, TicketId = snapshot.Id, DeviceId = _device
            };
            if (snapshot.RetrievedAtUtc <= history.LastObservedUtc) return;

            var last = history.Observations.LastOrDefault();
            // A title/comment update can advance Ticketing's revision without a status change.
            // Reject a later response from a lagging replica even in that situation.
            var latestRevision = history.LastPolarionUpdatedUtc ??
                history.Observations.Select(o => o.PolarionUpdatedUtc).Max();
            if (latestRevision is not null &&
                (snapshot.Updated is null || snapshot.Updated < latestRevision))
                return;
            // Same repository update timestamp with contradictory states is ambiguous.
            // It must not be counted as an actual Testing/Closed transition.
            if (last is not null && snapshot.Updated is not null &&
                latestRevision == snapshot.Updated &&
                (!string.Equals(last.Status, snapshot.Status ?? "", StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(last.Resolution, snapshot.Resolution ?? "", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Contradictory TICKET state at the same Ticketing revision.");
            var revisionAdvanced = snapshot.Updated is not null &&
                (latestRevision is null || snapshot.Updated > latestRevision);
            if (revisionAdvanced) history.LastPolarionUpdatedUtc = snapshot.Updated;
            if (last is null || !string.Equals(last.Status, snapshot.Status ?? "", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(last.Resolution, snapshot.Resolution ?? "", StringComparison.OrdinalIgnoreCase))
                history.Observations.Add(new Observation
                {
                    Status = snapshot.Status ?? "",
                    Resolution = snapshot.Resolution ?? "",
                    FirstSeenUtc = snapshot.RetrievedAtUtc,
                    PolarionUpdatedUtc = snapshot.Updated
                });

            // Avoid a OneDrive write on every 15-minute poll unless something observable changed.
            var createdChanged = history.PolarionCreatedUtc is null && snapshot.Created is not null;
            if (createdChanged) history.PolarionCreatedUtc = snapshot.Created;
            // resolvedOn is a real Ticketing timestamp (unlike FirstSeenUtc); it follows the latest accepted
            // observation, so a reopened ticket (resolvedOn cleared) does not keep a stale closure date.
            var resolvedChanged = history.PolarionResolvedUtc != snapshot.ResolvedOn;
            if (resolvedChanged) history.PolarionResolvedUtc = snapshot.ResolvedOn;
            history.LastObservedUtc = snapshot.RetrievedAtUtc;
            if (last is null || !string.Equals(last.Status, snapshot.Status ?? "", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(last.Resolution, snapshot.Resolution ?? "", StringComparison.OrdinalIgnoreCase) ||
                createdChanged || resolvedChanged || revisionAdvanced)
            {
                shard.Tickets[key] = history;
                Save(file, shard);
            }
        });
    }

    /// <summary>
    /// Moves this device's per-ticket files into the compact ones. Safe to repeat: an entry is written and
    /// re-read before its old file is moved to <paramref name="backupDirectory"/> (outside the shared folder).
    /// Only the own folder is touched, so PCs cannot create conflicting writes.
    /// </summary>
    public Compaction CompactLegacyFiles(string backupDirectory, CancellationToken cancellationToken = default)
    {
        PolarionLocalArchive.EnsureOutside(paths.Root, backupDirectory);
        if (!Directory.Exists(paths.PolarionHistoryDir)) return new(0, 0);
        WorkspaceWritePolicy.EnsureCanWrite(paths, "Ticketing status history compaction");
        var compacted = 0;
        var skipped = 0;
        foreach (var projectDir in Directory.GetDirectories(paths.PolarionHistoryDir))
        {
            var project = Path.GetFileName(projectDir);
            var deviceDir = Path.Combine(projectDir, _device);
            if (!ProjectPattern.IsMatch(project) || !Directory.Exists(deviceDir)) continue;
            var groups = Directory.GetFiles(deviceDir, "*.json")
                .Where(f => KeyPattern.IsMatch(Path.GetFileNameWithoutExtension(f)))
                .GroupBy(f => ShardFile(deviceDir, Path.GetFileNameWithoutExtension(f)), StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var files = group.ToList();
                try
                {
                    WithShardLock(group.Key, () =>
                    {
                        var shard = LoadShard(group.Key) ?? new Shard { ProjectId = project, DeviceId = _device };
                        var added = new List<(string File, History Legacy)>();
                        foreach (var file in files)
                        {
                            var ticket = Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
                            try
                            {
                                var legacy = LoadFile(file);
                                if (legacy is null) continue;
                                if (!Belongs(legacy, project, ticket, _device))
                                    throw new InvalidDataException("TICKET status history identity mismatch.");
                                shard.Tickets[ticket] = Combine(shard.Tickets.GetValueOrDefault(ticket), legacy)!;
                                added.Add((file, legacy));
                            }
                            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                            {
                                skipped++;
                            }
                        }
                        if (added.Count == 0) return;
                        Save(group.Key, shard);
                        var written = LoadShard(group.Key)!;
                        foreach (var (file, legacy) in added)
                        {
                            var ticket = Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
                            try
                            {
                                var kept = written.Tickets.GetValueOrDefault(ticket)?.Observations.Select(Identity).ToHashSet();
                                if (kept is null || !legacy.Observations.All(o => kept.Contains(Identity(o))))
                                    throw new InvalidDataException("TICKET compacted history is incomplete.");
                                PolarionLocalArchive.Move(paths.Root, file, backupDirectory);
                                compacted++;
                            }
                            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                            {
                                skipped++;
                            }
                        }
                    });
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    skipped += files.Count; // unreadable compact file: leave everything as it is
                }
            }
        }
        return new(compacted, skipped);
    }

    private static string ShardFile(string deviceDir, string ticketId)
    {
        // 10000 is a multiple of ShardCount: the last four digits are enough and cannot overflow.
        var digits = ticketId[(ticketId.LastIndexOf('-') + 1)..];
        var number = int.Parse(digits.Length > 4 ? digits[^4..] : digits, System.Globalization.CultureInfo.InvariantCulture);
        // '_' keeps these names distinct from the per-ticket files (<PROJECT>-<number>.json).
        return Path.Combine(deviceDir, $"shard_{number % ShardCount:00}.json");
    }

    private static bool Belongs(History history, string project, string ticket, string device) =>
        string.Equals(history.TicketId, ticket, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(history.ProjectId, project, StringComparison.OrdinalIgnoreCase) &&
        history.DeviceId == device;

    private static (string, string, DateTimeOffset?, DateTimeOffset) Identity(Observation o) =>
        (o.Status, o.Resolution, o.PolarionUpdatedUtc, o.FirstSeenUtc);

    /// <summary>Union of two records of the same ticket and device; combining twice changes nothing.</summary>
    private static History? Combine(History? first, History? second)
    {
        if (first is null || second is null) return first ?? second;
        return new History
        {
            ProjectId = first.ProjectId, TicketId = first.TicketId, DeviceId = first.DeviceId,
            PolarionCreatedUtc = first.PolarionCreatedUtc ?? second.PolarionCreatedUtc,
            PolarionResolvedUtc = (second.LastObservedUtc > first.LastObservedUtc ? second : first).PolarionResolvedUtc,
            LastObservedUtc = first.LastObservedUtc > second.LastObservedUtc ? first.LastObservedUtc : second.LastObservedUtc,
            LastPolarionUpdatedUtc = new[] { first.LastPolarionUpdatedUtc, second.LastPolarionUpdatedUtc }.Max(),
            Observations = first.Observations.Concat(second.Observations)
                .DistinctBy(Identity).OrderBy(o => o.FirstSeenUtc).ToList()
        };
    }

    private static void Save(string path, Shard shard)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonIo.WriteBytesAtomic(path, JsonSerializer.SerializeToUtf8Bytes(shard, JsonIo.CompactOptions));
    }

    private static Shard? LoadShard(string path)
    {
        if (!File.Exists(path)) return null;
        var shard = JsonIo.TryRead<Shard>(path, out var error) ??
            throw new InvalidDataException("TICKET history is corrupt; refusing to discard it.",
                error is null ? null : new InvalidDataException(error));
        if (string.IsNullOrWhiteSpace(shard.ProjectId) || string.IsNullOrWhiteSpace(shard.DeviceId) ||
            shard.Tickets is null || shard.Tickets.Any(t => !IsComplete(t.Value) ||
                !string.Equals(t.Key, t.Value.TicketId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("TICKET history structure is incomplete; manual review required.");
        return shard;
    }

    private Shard? ReadShard(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        if (_read.TryGetValue(path, out var cached) &&
            cached.Written == info.LastWriteTimeUtc && cached.Length == info.Length)
            return cached.Content;
        var shard = LoadShard(path);
        if (shard is not null) _read[path] = (info.LastWriteTimeUtc, info.Length, shard);
        return shard;
    }

    // Read-modify-write of a shared-by-many-tickets file: serialize threads and TestLoom instances of this PC.
    private static void WithShardLock(string path, Action action)
    {
        lock (Gates.GetOrAdd(path, _ => new object()))
        {
            using var mutex = new Mutex(false, "TestLoom-ticket-history-" + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..32]);
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(30)))
                    throw new IOException("TICKET history is busy in another TestLoom instance.");
            }
            catch (AbandonedMutexException) { }
            try { action(); }
            finally { mutex.ReleaseMutex(); }
        }
    }

    /// <summary>Fotografia delle cartelle dispositivo di un progetto: una sola
    /// enumerazione directory per un report contenente molti TICKET, anziche' una
    /// scansione di OneDrive per ogni ticket. Numero massimo conservativo: 256.</summary>
    internal IReadOnlyList<string> SnapshotDeviceDirectories(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || !ProjectPattern.IsMatch(projectId))
            throw new ArgumentException("Invalid TICKET project ID.");
        var baseDir = Path.Combine(paths.PolarionHistoryDir, projectId);
        if (!Directory.Exists(baseDir)) return Array.Empty<string>();
        var dirs = Directory.EnumerateDirectories(baseDir).Take(257).ToArray();
        if (dirs.Length > 256)
            throw new InvalidDataException("Too many TICKET device timelines to merge safely.");
        return dirs;
    }

    /// <summary>Merge same-work-item observations from all devices for read-only reporting.</summary>
    public History? ReadMerged(string projectId, string ticketId) =>
        ReadMerged(projectId, ticketId, SnapshotDeviceDirectories(projectId));

    /// <summary>Variante batch: usa una fotografia validata dei device acquisita
    /// una sola volta dal report. Non memorizza cache tra ricaricamenti.</summary>
    internal History? ReadMerged(string projectId, string ticketId, IReadOnlyList<string> deviceDirs)
    {
        _ = DeviceFile(projectId, ticketId, _device); // Validate ticket and project IDs.
        ArgumentNullException.ThrowIfNull(deviceDirs);
        if (deviceDirs.Count > 256)
            throw new InvalidDataException("Too many TICKET device timelines to merge safely.");
        var key = ticketId.ToUpperInvariant();
        var histories = new List<History>();
        foreach (var dir in deviceDirs)
        {
            if (ReadShard(ShardFile(dir, key))?.Tickets.GetValueOrDefault(key) is { } compacted)
                histories.Add(compacted);
            if (LoadFile(Path.Combine(dir, key + ".json")) is { } legacy) // not compacted yet
                histories.Add(legacy);
        }
        if (histories.Any(h =>
                !string.Equals(h.TicketId, ticketId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(h.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("TICKET history file has a mismatched ticket/project identity.");
        if (histories.Count == 0) return null;
        // If two devices report different states at the same repository revision, don't
        // silently choose one or fabricate a lifecycle event. Keep the raw files for review.
        var allObservations = histories.SelectMany(h => h.Observations).ToList();
        var contradictoryRevision = allObservations.Where(o => o.PolarionUpdatedUtc.HasValue)
            .GroupBy(o => o.PolarionUpdatedUtc)
            .Any(group => group.Select(o =>
                    (o.Status ?? "").Trim().ToLowerInvariant() + "|" +
                    (o.Resolution ?? "").Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal).Skip(1).Any());
        if (contradictoryRevision)
            throw new InvalidDataException("Conflicting TICKET states for the same Ticketing revision. Review required.");
        // Dedupe identical state observations from different PCs using Ticketing updated
        // revision as corroboration. A missing revision is not proof of equality.
        var observations = allObservations
            .Where(o => o.FirstSeenUtc != default)
            .GroupBy(o => new { o.Status, o.Resolution, o.PolarionUpdatedUtc,
                // When Ticketing omits its updated field, separate events cannot be proven
                // identical merely because their state labels happen to match.
                UnknownRevisionEvent = o.PolarionUpdatedUtc is null ? o.FirstSeenUtc : DateTimeOffset.MinValue })
            .Select(g => g.OrderBy(o => o.FirstSeenUtc).First())
            .OrderBy(o => o.FirstSeenUtc)
            .ToList();
        // A second device may observe an older Ticketing revision later than another
        // device observed a newer one. Such a stale sample is not a real reopening.
        DateTimeOffset? newestRevision = null;
        observations = observations.Where(observation =>
        {
            if (newestRevision.HasValue && (!observation.PolarionUpdatedUtc.HasValue ||
                observation.PolarionUpdatedUtc.Value < newestRevision.Value))
                return false;
            if (observation.PolarionUpdatedUtc.HasValue)
                newestRevision = observation.PolarionUpdatedUtc;
            return true;
        }).ToList();
        return new History
        {
            ProjectId = projectId, TicketId = ticketId, DeviceId = "merged",
            PolarionCreatedUtc = histories.Select(h => h.PolarionCreatedUtc).Where(x => x.HasValue)
                .OrderBy(x => x).FirstOrDefault(),
            // The device that observed Ticketing last knows whether the ticket is currently resolved.
            PolarionResolvedUtc = histories.OrderByDescending(h => h.LastObservedUtc)
                .Select(h => h.PolarionResolvedUtc).FirstOrDefault(),
            LastObservedUtc = histories.Max(h => h.LastObservedUtc),
            LastPolarionUpdatedUtc = histories.Select(h => h.LastPolarionUpdatedUtc)
                .Concat(observations.Select(o => o.PolarionUpdatedUtc)).Max(),
            Observations = observations
        };
    }

    private static History? LoadFile(string path)
    {
        if (!File.Exists(path)) return null;
        var history = JsonIo.TryRead<History>(path, out var error) ??
            throw new InvalidDataException("TICKET history is corrupt; refusing to discard it.",
                error is null ? null : new InvalidDataException(error));
        // Il JSON puo' essere sintatticamente valido ma avere una lista null:
        // prima causava NullReferenceException nel merge, facendo fallire l'intero
        // report invece di segnalare il SOLO storico del ticket come illeggibile.
        if (!IsComplete(history))
            throw new InvalidDataException("TICKET history structure is incomplete; manual review required.");
        return history;
    }

    private static bool IsComplete(History? history) =>
        history is not null && !string.IsNullOrWhiteSpace(history.ProjectId) &&
        !string.IsNullOrWhiteSpace(history.TicketId) && !string.IsNullOrWhiteSpace(history.DeviceId) &&
        history.Observations is not null && history.Observations.All(o => o is not null);

    private string DeviceFile(string project, string ticket, string device)
    {
        if (string.IsNullOrWhiteSpace(project) || !ProjectPattern.IsMatch(project) ||
            string.IsNullOrWhiteSpace(ticket) || !KeyPattern.IsMatch(ticket))
            throw new ArgumentException("Invalid TICKET project or ticket ID.");
        return Path.Combine(paths.PolarionHistoryDir, project,
            device, ticket.ToUpperInvariant() + ".json");
    }

    private static string ValidateDevice(string device)
    {
        if (string.IsNullOrWhiteSpace(device) || device.Length > 100 ||
            device.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Invalid TestLoom device identity.");
        return device;
    }
}
