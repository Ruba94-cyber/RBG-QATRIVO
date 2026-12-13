using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

public sealed class NcDuplicateIdRenumberTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "TestLoom_NcDup_" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_base, "shared");
    private string Backup => Path.Combine(_base, "backup");
    private readonly AppState _state;

    public NcDuplicateIdRenumberTests()
    {
        Directory.CreateDirectory(Root);
        _state = TestStateFactory.Create();
        _state.InizializzaCartella(Root);
        var master = TestOperatori.Sigilla(new Operatore { Nome = "SyntheticMaster", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234") });
        _state.Master.Operatori.Save([master]);
        Assert.True(_state.ImpostaOperatore(master.Nome, "1234"));
    }

    private string Dir => _state.Paths.NonConformitaDir;
    private string Canonical => _state.Paths.NonConformitaFile("NC-0654");
    private string Duplicate => Path.Combine(Dir, "nc_NC-0654-PCDUE.json");

    private static NonConformita Nc(string description, Guid? uid = null) => new()
    {
        Id = "NC-0654", Uid = uid ?? Guid.NewGuid(), Descrizione = description, RevisioneDati = 1,
        DataApertura = new DateTime(2026, 11, 1)
    };

    private (NonConformita Kept, NonConformita Moved) Seed()
    {
        var kept = Nc("kept");
        var moved = Nc("moved");
        JsonIo.WriteAtomic(Canonical, kept);
        JsonIo.WriteAtomic(Duplicate, moved);
        _state.NonConformita.RefreshIndex();
        return (kept, moved);
    }

    private NcDuplicateIdService.Result Run() =>
        NcDuplicateIdService.Apply(_state, NcDuplicateIdService.Analyze(_state.Paths), Backup);

    [Fact]
    public void PreviewListsOnlyRealDuplicatesAndChangesNothing()
    {
        var (kept, _) = Seed();
        JsonIo.WriteAtomic(Path.Combine(Dir, "nc_NC-0654-PC.json"), kept);                 // same-Uid conflict copy
        File.WriteAllText(Path.Combine(Dir, "nc_NC-0654-BROKEN.json"), "{");
        File.WriteAllText(Path.Combine(Dir, "nc_NC-0654-DEL.json"), "{\"_ditmDeleted\":true,\"Id\":\"NC-0654\"}");
        var before = Directory.GetFiles(Dir).Order().ToArray();

        var plan = NcDuplicateIdService.Analyze(_state.Paths);

        var item = Assert.Single(plan.Items);
        Assert.Equal(("NC-0654", Duplicate), (item.OldId, Assert.Single(item.Files)));
        Assert.Equal(before, Directory.GetFiles(Dir).Order().ToArray());
    }

    [Fact]
    public void ApplyRenumbersTheDuplicateKeepsTheCanonicalAndArchivesTheOldFile()
    {
        var (_, moved) = Seed();
        var canonical = File.ReadAllBytes(Canonical);
        var old = File.ReadAllBytes(Duplicate);

        var result = Run();

        var renumbered = Assert.Single(result.Renumbered);
        Assert.Equal(("NC-0654", "NC-0655", 0), (renumbered.OldId, renumbered.NewId, result.Errors));
        Assert.Equal(canonical, File.ReadAllBytes(Canonical));
        Assert.False(File.Exists(Duplicate));
        Assert.Equal(old, File.ReadAllBytes(Path.Combine(Backup, "nonconformita", "nc_NC-0654-PCDUE.json")));
        var saved = _state.NonConformita.GetByUid(moved.Uid)!;
        Assert.Equal(("NC-0655", "moved"), (saved.Id, saved.Descrizione));
        var log = Assert.Single(saved.Changelog);
        Assert.Equal(("Id", "NC-0654", "NC-0655"), (log.Campo, log.ValorePrecedente, log.ValoreNuovo));
        saved.Descrizione = "editable again";
        _state.NonConformita.Save(saved, saved.RevisioneDati);
        Assert.Empty(Run().Renumbered);
    }

    [Fact]
    public void RerunAfterAnInterruptionDoesNotAssignASecondNumber()
    {
        var (_, moved) = Seed();
        var old = File.ReadAllBytes(Duplicate);
        Run();
        File.WriteAllBytes(Duplicate, old); // new record written, old one not moved yet
        _state.NonConformita.RefreshIndex();

        var result = Run();

        Assert.Equal("NC-0655", Assert.Single(result.Renumbered).NewId);
        Assert.False(File.Exists(Duplicate));
        Assert.False(File.Exists(_state.Paths.NonConformitaFile("NC-0656")));
        Assert.Equal("NC-0655", _state.NonConformita.GetByUid(moved.Uid)!.Id);
    }

    [Fact]
    public void TestRevisionsPointingAtTheMovedAnomalyFollowTheNewId()
    {
        var linked = Test("T-0001", "NC-0654");
        var unrelated = Test("T-0002", "NC-0654"); // belongs to the canonical anomaly
        var moved = Nc("moved");
        moved.TestUid = linked.Uid;
        moved.TestCaseId = linked.Id;
        var kept = Nc("kept");
        kept.TestUid = unrelated.Uid;
        kept.TestCaseId = unrelated.Id;
        JsonIo.WriteAtomic(Canonical, kept);
        JsonIo.WriteAtomic(Duplicate, moved);
        _state.NonConformita.RefreshIndex();

        Run();

        Assert.Equal("NC-0655", _state.TestCases.GetByUid(linked.Uid)!.Esecuzioni.Single().NonConformitaId);
        Assert.Equal("NC-0654", _state.TestCases.GetByUid(unrelated.Uid)!.Esecuzioni.Single().NonConformitaId);
    }

    private TestCase Test(string id, string ncId)
    {
        var test = new TestCase { Id = id, Esecuzioni = [new Esecuzione { Iterazione = 1, NonConformitaId = ncId }] };
        _state.TestCases.Save(test, isNew: true);
        return test;
    }

    public void Dispose()
    {
        _state.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_base, recursive: true); } catch { }
    }
}
