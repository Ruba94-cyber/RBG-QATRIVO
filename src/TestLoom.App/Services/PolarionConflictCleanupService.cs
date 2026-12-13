using System.Text.RegularExpressions;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Removes the OneDrive conflict copies of the Ticketing cache (rebuildable with a new sync). Touches only
/// ticketing-snapshots; a copy qualifies only if the original is readable and the copy has no later
/// "Updated". Copies are moved to a local backup, never deleted.
/// </summary>
public static class PolarionConflictCleanupService
{
    private static readonly Regex Original = new(@"^[A-Za-z]\w*-\d+$", RegexOptions.CultureInvariant);
    private static readonly Regex Copy = new(@"^([A-Za-z]\w*-\d+)-\D.*$", RegexOptions.CultureInvariant);
    private const string Schedule = "sync-schedule";

    /// <summary><paramref name="Files"/>: copies that can be moved. <paramref name="Skipped"/>: copies kept for review.</summary>
    public sealed record Plan(IReadOnlyList<string> Files, int Skipped);
    public sealed record Result(int Moved, int Errors);

    public static Plan Analyze(DataPaths paths, CancellationToken cancellationToken = default)
    {
        var files = new List<string>();
        var skipped = 0;
        if (!Directory.Exists(paths.PolarionSnapshotDir)) return new(files, 0);
        foreach (var project in Directory.EnumerateDirectories(paths.PolarionSnapshotDir))
        {
            var originals = new Dictionary<string, PolarionTicketSnapshot?>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(project, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = Copy.Match(Path.GetFileNameWithoutExtension(file));
                if (!match.Success) continue;
                var ticket = match.Groups[1].Value;
                if (!originals.TryGetValue(ticket, out var original))
                {
                    var path = Path.Combine(project, ticket + ".json");
                    originals[ticket] = original = Original.IsMatch(ticket) ? Read(path, ticket) : null;
                }
                var copy = original is null ? null : Read(file, ticket);
                if (copy is null || copy.Updated is not null &&
                    (original!.Updated is null || copy.Updated > original.Updated))
                    skipped++;
                else
                    files.Add(file);
            }
        }
        // Conflict copies of the sync schedule: the schedule itself is never touched.
        var schedules = Directory.GetFiles(paths.PolarionSnapshotDir, Schedule + "-*.json");
        if (File.Exists(Path.Combine(paths.PolarionSnapshotDir, Schedule + ".json"))) files.AddRange(schedules);
        else skipped += schedules.Length;
        return new(files, skipped);
    }

    /// <summary>Moves the previewed copies that still satisfy the rules; never more than what was confirmed.</summary>
    public static Result Apply(DataPaths paths, Plan previewed, string backupDirectory,
        CancellationToken cancellationToken = default)
    {
        PolarionLocalArchive.EnsureOutside(paths.Root, backupDirectory);
        WorkspaceWritePolicy.EnsureCanWrite(paths, "Ticketing conflict copy cleanup");
        var confirmed = previewed.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moved = 0;
        var errors = 0;
        foreach (var file in Analyze(paths, cancellationToken).Files.Where(confirmed.Contains))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                PolarionLocalArchive.Move(paths.Root, file, backupDirectory);
                moved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors++;
            }
        }
        return new(moved, errors);
    }

    private static PolarionTicketSnapshot? Read(string path, string ticket)
    {
        if (!File.Exists(path)) return null;
        var snapshot = JsonIo.TryRead<PolarionTicketSnapshot>(path, out _);
        return snapshot is not null && string.Equals(snapshot.Id, ticket, StringComparison.OrdinalIgnoreCase)
            ? snapshot : null;
    }
}
