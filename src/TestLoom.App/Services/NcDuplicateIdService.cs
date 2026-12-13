using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Two PCs offline can create different anomalies with the same Id; the one left in a non-canonical file
/// (nc_NC-0654-PCNAME.json) cannot be saved. This gives it the next free Id through the repository, leaves the
/// canonical one untouched and moves the old file to a local backup. Links by Uid are unaffected.
/// </summary>
public static class NcDuplicateIdService
{
    private const string IdField = "Id";

    /// <summary><paramref name="NewId"/>: already assigned by an interrupted run (only the old files are left).</summary>
    public sealed record Item(Guid Uid, string OldId, string? NewId, IReadOnlyList<string> Files);
    /// <summary><paramref name="Skipped"/>: files with a duplicate Id left for manual review.</summary>
    public sealed record Plan(IReadOnlyList<Item> Items, int Skipped);
    public sealed record Renumbered(string OldId, string NewId);
    public sealed record Result(IReadOnlyList<Renumbered> Renumbered, int Errors);

    public static Plan Analyze(DataPaths paths)
    {
        var canonicalById = new Dictionary<string, NonConformita>(StringComparer.OrdinalIgnoreCase);
        var canonicalByUid = new Dictionary<Guid, NonConformita>();
        var others = new List<(string Path, NonConformita Nc)>();
        if (!Directory.Exists(paths.NonConformitaDir)) return new(Array.Empty<Item>(), 0);
        foreach (var file in Directory.EnumerateFiles(paths.NonConformitaDir, "nc_*.json"))
        {
            var nc = Read(paths, file);
            if (nc is null) continue; // tombstone or unreadable
            if (Path.GetFileName(file).Equals($"nc_{nc.Id}.json", StringComparison.OrdinalIgnoreCase))
            {
                canonicalById[nc.Id] = nc;
                canonicalByUid[nc.Uid] = nc;
            }
            else others.Add((file, nc));
        }

        var items = new List<Item>();
        var skipped = 0;
        foreach (var group in others.GroupBy(o => (o.Nc.Uid, Id: o.Nc.Id.ToUpperInvariant())))
        {
            var (_, old) = group.First();
            if (!canonicalById.TryGetValue(old.Id, out var kept) || kept.Uid == old.Uid) continue; // not a duplicate Id
            string? newId = null;
            if (canonicalByUid.TryGetValue(old.Uid, out var renumbered))
            {
                if (group.Any(o => !SameRecord(o.Nc, renumbered))) { skipped += group.Count(); continue; }
                newId = renumbered.Id;
            }
            else if (group.Any(o => EntityStateFingerprint.Compute(o.Nc) != EntityStateFingerprint.Compute(old)))
            {
                skipped += group.Count(); // different versions of the same anomaly: resolve them by hand
                continue;
            }
            items.Add(new Item(old.Uid, old.Id, newId, group.Select(o => o.Path).Order().ToList()));
        }
        return new(items.OrderBy(i => i.OldId, StringComparer.OrdinalIgnoreCase).ToList(), skipped);
    }

    /// <summary>Master only. Order per record: write new, verify, update Id references, move the old files.</summary>
    public static Result Apply(AppState state, Plan previewed, string backupDirectory)
    {
        if (!state.EMaster || !state.PuoScrivere)
            throw new InvalidOperationException("Only a Master with write access can renumber anomalies.");
        var paths = state.Paths;
        PolarionLocalArchive.EnsureOutside(paths.Root, backupDirectory);
        WorkspaceWritePolicy.EnsureCanWrite(paths, "Renumber duplicate anomaly Ids");
        var confirmed = previewed.Items.SelectMany(i => i.Files).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var done = new List<Renumbered>();
        var errors = 0;
        foreach (var item in Analyze(paths).Items.Where(i => i.Files.All(confirmed.Contains)))
        {
            try
            {
                var old = Read(paths, item.Files[0]) ?? throw new IOException("The anomaly changed in the meantime.");
                var newId = item.NewId;
                if (newId is null)
                {
                    var copy = EntityStateFingerprint.Clone(old);
                    copy.Id = newId = state.NonConformita.NextId();
                    copy.Changelog.Add(new ChangelogEntry
                    {
                        Data = DateTime.Now, Operatore = state.Config.OperatoreAttivo, Campo = IdField,
                        ValorePrecedente = item.OldId, ValoreNuovo = newId
                    });
                    state.NonConformita.Save(copy); // create only: never replaces an existing Id
                }
                var written = Read(paths, paths.NonConformitaFile(newId));
                if (written is null || written.Uid != item.Uid || !SameRecord(old, written))
                    throw new IOException($"The renumbered anomaly {newId} could not be verified.");
                UpdateTestReferences(state, written, item.OldId);
                foreach (var file in item.Files)
                {
                    if (Read(paths, file) is not { } current || !SameRecord(current, written))
                        throw new IOException("The anomaly changed in the meantime.");
                    PolarionLocalArchive.Move(paths.Root, file, backupDirectory);
                }
                state.NonConformita.RefreshPaths(item.Files.Append(paths.NonConformitaFile(newId)));
                done.Add(new Renumbered(item.OldId, newId));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {
                errors++;
                CrashLogService.Registra("Rinumerazione anomalia con ID duplicato: " + item.OldId, ex);
            }
        }
        return new(done, errors);
    }

    /// <summary>
    /// Test revisions point at an anomaly by Id string, which was ambiguous: only Tests linked (by Uid or code)
    /// to the renumbered anomaly, and not to the one that keeps the Id, are rewritten.
    /// </summary>
    private static void UpdateTestReferences(AppState state, NonConformita moved, string oldId)
    {
        var kept = Read(state.Paths, state.Paths.NonConformitaFile(oldId));
        var shared = kept is null ? new HashSet<Guid>() : LinkedTests(state, kept);
        foreach (var uid in LinkedTests(state, moved).Where(u => !shared.Contains(u)))
        {
            var test = state.TestCases.GetByUid(uid);
            if (test is null) continue;
            var changed = false;
            foreach (var revision in test.Esecuzioni)
            {
                if (string.Equals(revision.NonConformitaId, oldId, StringComparison.OrdinalIgnoreCase))
                { revision.NonConformitaId = moved.Id; changed = true; }
                if (string.Equals(revision.NonConformitaOrigineId, oldId, StringComparison.OrdinalIgnoreCase))
                { revision.NonConformitaOrigineId = moved.Id; changed = true; }
            }
            if (changed) MasterUnioneService.SalvaRiscritturaRiferimentiTest(state.TestCases, test, test.RevisioneDati);
        }
    }

    private static HashSet<Guid> LinkedTests(AppState state, NonConformita nc)
    {
        var links = nc.ProveCollegate.Select(p => (p.TestUid, Code: p.TestId)).Append((nc.TestUid, Code: nc.TestCaseId));
        var result = new HashSet<Guid>();
        foreach (var (uid, code) in links)
        {
            if (uid is { } known) result.Add(known);
            else if (!string.IsNullOrWhiteSpace(code) && state.TestCases.GetById(code) is { } test) result.Add(test.Uid);
        }
        return result;
    }

    /// <summary>Equal apart from what renumbering itself changes.</summary>
    private static bool SameRecord(NonConformita old, NonConformita renumbered)
    {
        var copy = EntityStateFingerprint.Clone(renumbered);
        var index = copy.Changelog.FindLastIndex(c => c.Campo == IdField &&
            string.Equals(c.ValorePrecedente, old.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.ValoreNuovo, renumbered.Id, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return false;
        copy.Changelog.RemoveAt(index);
        copy.Id = old.Id;
        copy.RevisioneDati = old.RevisioneDati;
        copy.SchemaVersion = old.SchemaVersion;
        return EntityStateFingerprint.Compute(copy) == EntityStateFingerprint.Compute(old);
    }

    private static NonConformita? Read(DataPaths paths, string file) =>
        !File.Exists(file) || WorkflowTransactionVisibilityService.IsCommittedTombstone(paths, file)
            ? null : JsonIo.TryRead<NonConformita>(file, out _);
}
