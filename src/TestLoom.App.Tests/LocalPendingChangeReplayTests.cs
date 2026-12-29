using System.Diagnostics;
using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Replay della coda locale su repository reali (due PC simulati con OneDriveFolderSyncSimulator).</summary>
[Collection("LocalPendingChange")]
public sealed class LocalPendingChangeReplayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TestLoom_PendingReplay_" + Guid.NewGuid().ToString("N"));
    private readonly string _a, _b;
    private readonly OneDriveFolderSyncSimulator _sim;
    private readonly TestCaseRepository _repoA, _repoB;
    private bool _writable = true;
    private readonly Dictionary<string, PendingAuthorization> _auth = new() { ["Anna"] = PendingAuthorization.Ok, ["Bruno"] = PendingAuthorization.Ok };

    public LocalPendingChangeReplayTests()
    {
        _a = Path.Combine(_root, "A"); _b = Path.Combine(_root, "B");
        Directory.CreateDirectory(_a); Directory.CreateDirectory(_b);
        _sim = new OneDriveFolderSyncSimulator(_a, _b, seed: 5);
        _repoA = Repo(_a, "local-a", "pc-a");
        _repoB = Repo(_b, "local-b", "pc-b");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private TestCaseRepository Repo(string shared, string local, string device)
    {
        var paths = new DataPaths(shared);
        paths.EnsureStructure();
        return new TestCaseRepository(paths, new LocalTestIndexStore(paths.Root, Path.Combine(_root, local)), deviceIdOverride: device);
    }

    private static TestCase NewTest(string id = "T-BD-0001", Guid? uid = null)
    {
        var tc = new TestCase { Id = id, Uid = uid ?? Guid.NewGuid(), Componente = new EcuSelection(new[] { "BCM" }), CreatoDa = "x", ModificatoDa = "x", DescrizioneBreve = "base", Descrizione = "base" };
        tc.Esecuzioni.Add(new Esecuzione { Data = new DateTime(2026, 12, 1), Operatore = "Zeno", Matricola = "Matricola", Iterazione = 1 });
        return tc;
    }

    private TestCase Seed(TestCase tc)
    {
        _repoA.Save(tc, isNew: true);
        _sim.PropagaFinoAConvergenza();
        _repoB.RefreshIndex();
        return _repoA.LoadCurrent(tc)!;
    }

    private static TestCase Copy(TestCase t) => JsonSerializer.Deserialize<TestCase>(JsonSerializer.Serialize(t, JsonIo.Options), JsonIo.Options)!;

    private LocalPendingChangeQueue Queue(string name = "q") => new(Path.Combine(_root, name));

    private PendingChangeReplayService Service(LocalPendingChangeQueue q, TestCaseRepository repo, PendingReplayOptions? o = null) =>
        new(q, new IPendingChangeApplier[] { new TestPendingChangeApplier(repo) },
            n => _auth.TryGetValue(n, out var a) ? a : new PendingAuthorization(false, "operatore inesistente"), () => _writable, o);

    private static PendingChangeRequest Edit(TestCase baseTc, Action<TestCase> mutate, string op = "Anna", Guid? parent = null)
    {
        var cand = Copy(baseTc);
        mutate(cand);
        cand.ModificatoDa = op;
        return PendingChangeRequest.ForTest(cand, baseTc, op, "pc-a", parent);
    }

    [Fact]
    public void Replay_BaseUnchanged_AppliesThroughNormalSave_AndSecondReplayDoesNotDuplicate()
    {
        var baseTc = Seed(NewTest());
        var q = Queue();
        var id = q.Enqueue(Edit(baseTc, t => t.Descrizione = "locale")).ChangeId;
        var svc = Service(q, _repoA);

        var r1 = svc.ReplayOnce();
        var rev = _repoA.LoadCurrent(baseTc)!.RevisioneDati;
        var r2 = svc.ReplayOnce();
        // anche forzando un secondo Pending con lo stesso id (non possibile: Applied e' terminale) la revisione non si muove
        var after = _repoA.LoadCurrent(baseTc)!;

        Assert.Equal(1, r1.Applied);
        Assert.Equal(0, r2.Applied);
        Assert.Equal("locale", after.Descrizione);
        Assert.Equal(rev, after.RevisioneDati);
        Assert.True(rev > baseTc.RevisioneDati);
        Assert.Equal(PendingChangeState.Applied, q.Get(id)!.State);
        Assert.Equal(0, q.PendingCount);
    }

    [Fact]
    public void Replay_InterruptedAfterSave_RecognisesAlreadyAppliedContent_NoSecondWrite()
    {
        var baseTc = Seed(NewTest());
        var q = Queue();
        var req = Edit(baseTc, t => t.Descrizione = "locale");
        var id = q.Enqueue(req).ChangeId;
        // Save riuscito ma il processo muore prima di registrare Applied: lo stato resta Replaying -> Pending alla riapertura
        var cand = JsonSerializer.Deserialize<TestCase>(req.CandidateJson, JsonIo.Options)!;
        _repoA.Save(cand, isNew: false, revisioneAttesa: baseTc.RevisioneDati);
        q.Transition(id, PendingChangeState.Replaying, "", countAttempt: true);
        var revDopoSave = _repoA.LoadCurrent(baseTc)!.RevisioneDati;

        var reopened = new LocalPendingChangeQueue(q.Directory);
        var report = Service(reopened, _repoA).ReplayOnce();

        Assert.Equal(1, report.Applied);
        Assert.Equal(PendingChangeState.Applied, reopened.Get(id)!.State);
        Assert.Contains("gia'", reopened.Get(id)!.Reason);
        Assert.Equal(revDopoSave, _repoA.LoadCurrent(baseTc)!.RevisioneDati);
    }

    [Fact]
    public void Replay_OtherPcChangedSameField_IsConflict_NothingOverwritten_NotificationRaised()
    {
        var baseTc = Seed(NewTest());
        var q = Queue();
        q.Enqueue(Edit(baseTc, t => t.Descrizione = "versione di Anna"));
        // PC B salva lo stesso campo diversamente e la condivisione propaga
        var b = Copy(_repoB.LoadCurrent(baseTc)!); b.Descrizione = "versione di Bruno"; b.ModificatoDa = "Bruno";
        _repoB.Save(b, isNew: false, revisioneAttesa: baseTc.RevisioneDati);
        _sim.PropagaFinoAConvergenza();
        var svc = Service(q, _repoA);
        PendingChangeEntry? segnalato = null;
        svc.ConflictDetected += (e, _) => segnalato = e;

        var report = svc.ReplayOnce();

        Assert.Equal(1, report.Conflicts);
        var entry = Assert.Single(q.GetByState(PendingChangeState.Conflict));
        Assert.Same(entry, segnalato);
        Assert.Contains("Descrizione", entry.Reason);
        Assert.Equal("versione di Bruno", _repoA.LoadCurrent(baseTc)!.Descrizione);   // nessun last-writer-wins
        Assert.Equal(1, q.AttentionCount);
        // e il conflitto non si risolve da solo ai replay successivi
        Assert.Equal(0, svc.ReplayOnce().Applied);
        Assert.Equal(PendingChangeState.Conflict, entry.State);
    }

    [Fact]
    public void Replay_OtherPcChangedDifferentField_AutoMergesBoth()
    {
        var baseTc = Seed(NewTest());
        var q = Queue();
        q.Enqueue(Edit(baseTc, t => t.Descrizione = "dettaglio di Anna"));
        var b = Copy(_repoB.LoadCurrent(baseTc)!); b.DescrizioneBreve = "titolo di Bruno"; b.ModificatoDa = "Bruno";
        _repoB.Save(b, isNew: false, revisioneAttesa: baseTc.RevisioneDati);
        _sim.PropagaFinoAConvergenza();

        var report = Service(q, _repoA).ReplayOnce();

        Assert.Equal(1, report.Applied);
        var finale = _repoA.LoadCurrent(baseTc)!;
        Assert.Equal("dettaglio di Anna", finale.Descrizione);
        Assert.Equal("titolo di Bruno", finale.DescrizioneBreve);
        Assert.Contains("automaticamente", Assert.Single(q.Snapshot()).Reason);
    }

    [Fact]
    public void Replay_DeactivatedOperator_IsRejected_NothingApplied_KeptForMaster()
    {
        var baseTc = Seed(NewTest());
        var q = Queue();
        var id = q.Enqueue(Edit(baseTc, t => t.Descrizione = "non deve passare")).ChangeId;
        _auth["Anna"] = new PendingAuthorization(false, "operatore disattivato");
        PendingChangeEntry? rifiutata = null;
        var svc = Service(q, _repoA);
        svc.Rejected += (e, _) => rifiutata = e;

        var report = svc.ReplayOnce();

        Assert.Equal(1, report.Rejected);
        Assert.Equal(PendingChangeState.Rejected, q.Get(id)!.State);
        Assert.Contains("disattivato", q.Get(id)!.Reason);
        Assert.Contains("Anna", q.Get(id)!.Reason);
        Assert.NotNull(rifiutata);
        Assert.Equal("base", _repoA.LoadCurrent(baseTc)!.Descrizione);
        Assert.Equal(baseTc.RevisioneDati, _repoA.LoadCurrent(baseTc)!.RevisioneDati);
        Assert.NotEmpty(Directory.GetFiles(q.Directory, "*.change.json"));   // conservata per il Master
    }

    [Fact]
    public void Replay_PermissionRecheckedAtReplay_NotCachedFromEnqueue()
    {
        var baseTc = Seed(NewTest());
        var q = Queue();
        q.Enqueue(Edit(baseTc, t => t.Descrizione = "uno"));
        var svc = Service(q, _repoA);
        int chiamate = 0;
        var svc2 = new PendingChangeReplayService(q, new IPendingChangeApplier[] { new TestPendingChangeApplier(_repoA) },
            n => { chiamate++; return new PendingAuthorization(false, "ruolo Viewer: sola lettura"); }, () => true);

        svc2.ReplayOnce();

        Assert.Equal(1, chiamate);
        Assert.Equal(PendingChangeState.Rejected, Assert.Single(q.Snapshot()).State);
        Assert.Equal("base", _repoA.LoadCurrent(baseTc)!.Descrizione);
        _ = svc;
    }

    [Fact]
    public void Replay_WorkspaceNotWritable_KeepsPending_ThenAppliesWhenWritable()
    {
        var baseTc = Seed(NewTest());
        var q = Queue();
        q.Enqueue(Edit(baseTc, t => t.Descrizione = "dopo"));
        var svc = Service(q, _repoA);

        _writable = false;
        var r1 = svc.ReplayOnce();
        Assert.True(r1.WorkspaceNotWritable);
        Assert.Equal(1, q.PendingCount);
        Assert.Equal("base", _repoA.LoadCurrent(baseTc)!.Descrizione);

        _writable = true;
        Assert.Equal(1, svc.ReplayOnce().Applied);
        Assert.Equal("dopo", _repoA.LoadCurrent(baseTc)!.Descrizione);
    }

    [Fact]
    public void Replay_PreservesOrderPerEntity_ConflictBlocksLaterChangesOfSameEntity_OthersProceed()
    {
        var t1 = Seed(NewTest("T-BD-0001"));
        var t2 = Seed(NewTest("T-BD-0002"));
        var q = Queue();
        var c1 = q.Enqueue(Edit(t1, t => t.Descrizione = "Anna su T1", "Anna")).ChangeId;
        var c2 = q.Enqueue(Edit(t1, t => t.DescrizioneBreve = "Bruno su T1", "Bruno")).ChangeId;
        var c3 = q.Enqueue(Edit(t2, t => t.Descrizione = "Anna su T2", "Anna")).ChangeId;
        // T1 viene cambiato altrove nello stesso campo di c1 -> c1 in conflitto, c2 (stessa entita', successiva) NON deve passare
        var b = Copy(_repoB.LoadCurrent(t1)!); b.Descrizione = "altrove"; b.ModificatoDa = "Bruno";
        _repoB.Save(b, isNew: false, revisioneAttesa: t1.RevisioneDati);
        _sim.PropagaFinoAConvergenza();

        Service(q, _repoA).ReplayOnce();

        Assert.Equal(PendingChangeState.Conflict, q.Get(c1)!.State);
        Assert.Equal(PendingChangeState.Pending, q.Get(c2)!.State);
        Assert.Equal(PendingChangeState.Applied, q.Get(c3)!.State);
        Assert.Equal("base", _repoA.LoadCurrent(t1)!.DescrizioneBreve);
        Assert.Equal("Anna su T2", _repoA.LoadCurrent(t2)!.Descrizione);
    }

    [Fact]
    public void Replay_SequentialChangesOfSameEntity_AreAppliedInArrivalOrder()
    {
        var t1 = Seed(NewTest());
        var q = Queue();
        q.Enqueue(Edit(t1, t => t.Descrizione = "prima", "Anna"));
        q.Enqueue(Edit(t1, t => t.DescrizioneBreve = "seconda", "Bruno"));

        var report = Service(q, _repoA).ReplayOnce();

        Assert.Equal(2, report.Applied);
        var finale = _repoA.LoadCurrent(t1)!;
        Assert.Equal("prima", finale.Descrizione);
        Assert.Equal("seconda", finale.DescrizioneBreve);
    }

    [Fact]
    public void Replay_RepeatedSavesFromSameBase_OnlyLatestIsApplied_EarlierSuperseded()
    {
        var t1 = Seed(NewTest());
        var q = Queue();
        var first = q.Enqueue(Edit(t1, t => t.Descrizione = "bozza 1")).ChangeId;
        // Contratto aggiornato (punto 16): "sostituita" solo se la successiva DERIVA dalla precedente (catena ParentChangeId, stessa
        // sessione di editing). Prima bastava la stessa base, e una modifica indipendente veniva scartata in silenzio.
        var second = q.Enqueue(Edit(t1, t => t.Descrizione = "bozza 2", parent: first)).ChangeId;

        var report = Service(q, _repoA).ReplayOnce();

        Assert.Equal(1, report.Superseded);
        Assert.Contains("Sostituita", q.Get(first)!.Reason);
        Assert.Equal(PendingChangeState.Applied, q.Get(second)!.State);
        Assert.Equal("bozza 2", _repoA.LoadCurrent(t1)!.Descrizione);
    }

    // ------------------------------------------------------------------ revisione avversariale: punti 7, 8, 16

    /// <summary>Applier finto che esegue un'azione arbitraria: serve a simulare errori del condiviso o del disco durante Apply.</summary>
    [Fact]
    public void Replay_ErroriRipetuti_SegnalaSoloOltreSoglia_EConservaLaModifica()
    {
        var baseTc = Seed(NewTest());
        var q = Queue();
        var id = q.Enqueue(Edit(baseTc, t => t.Descrizione = "locale")).ChangeId;
        var svc = FakeService(q, new FakeApplier(_ => throw new InvalidDataException("ledger illeggibile")));
        var segnalati = new List<Guid>();
        svc.AttentionNeeded += (e, _) => segnalati.Add(e.ChangeId);

        for (var i = 1; i < LocalPendingChangeQueue.RetryAttentionThreshold; i++) svc.ReplayOnce();
        Assert.Empty(segnalati);
        svc.ReplayOnce();

        Assert.Equal(id, Assert.Single(segnalati));
        Assert.Equal(PendingChangeState.Pending, q.Get(id)!.State);
    }

    private sealed class FakeApplier(Func<PendingChangeEntry, PendingApplyResult> apply, Func<PendingChangeEntry, string?>? validate = null) : IPendingChangeApplier
    {
        public PendingChangeEntityType EntityType => PendingChangeEntityType.Test;
        public PendingApplyResult Apply(PendingChangeEntry entry) => apply(entry);
        public string? ValidatePayload(PendingChangeEntry entry) => validate?.Invoke(entry);
    }

    private PendingChangeReplayService FakeService(LocalPendingChangeQueue q, FakeApplier applier) =>
        new(q, new IPendingChangeApplier[] { applier }, _ => PendingAuthorization.Ok, () => true);

    [Theory]
    [InlineData(typeof(InvalidDataException))]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(System.Text.Json.JsonException))]
    public void Punto7_LedgerIlleggibileDuranteApply_ENonTerminale_RestaInCodaPending(Type tipo)
    {
        var q = Queue();
        var id = q.Enqueue(LocalPendingChangeQueueTests.Req()).ChangeId;
        var svc = FakeService(q, new FakeApplier(_ => throw (Exception)Activator.CreateInstance(tipo, "ledger illeggibile")!));

        var report = svc.ReplayOnce();

        // Prima del fix queste eccezioni (che arrivano anche da RecoverPending/Publish con ledger transitoriamente illeggibile)
        // chiudevano la modifica come Rejected, definitivamente.
        Assert.Equal(0, report.Rejected);
        Assert.True(report.TransientFailure);
        Assert.Equal(PendingChangeState.Pending, q.Get(id)!.State);
        Assert.Empty(q.GetByState(PendingChangeState.Rejected));
    }

    [Fact]
    public void Punto7_SoloUnPayloadNonDeserializzabile_ERejected()
    {
        var baseTc = Seed(NewTest());
        var q = Queue();
        var id = q.Enqueue(LocalPendingChangeQueueTests.Req(uid: baseTc.Uid, payload: "{non e' json")).ChangeId;

        var report = Service(q, _repoA).ReplayOnce();

        Assert.Equal(1, report.Rejected);
        Assert.Equal(PendingChangeState.Rejected, q.Get(id)!.State);
        Assert.Contains("non valido", q.Get(id)!.Reason);
    }

    [Fact]
    public void Punto8_ScritturaDelloStatoFallita_NonLasciaLaModificaReplaying_ERitenta()
    {
        var q = Queue();
        var id = q.Enqueue(LocalPendingChangeQueueTests.Req()).ChangeId;
        var applicate = 0;
        var svc = FakeService(q, new FakeApplier(e =>
        {
            applicate++;
            // Un antivirus/disco blocca la scrittura del file di stato: una directory occupa il nome del file di transizione.
            var ostacolo = Path.Combine(q.Directory, e.BaseName + ".state-001.json");
            if (applicate == 1) Directory.CreateDirectory(ostacolo);
            return applicate == 1 ? new(PendingApplyOutcome.Applied, "ok") : new(PendingApplyOutcome.AlreadyApplied, "gia'");
        }));

        var r1 = svc.ReplayOnce();   // prima del fix: l'eccezione usciva dal passaggio e la modifica restava Replaying per sempre

        Assert.True(r1.TransientFailure);
        Assert.Equal(PendingChangeState.Pending, q.Get(id)!.State);
        Directory.Delete(Path.Combine(q.Directory, q.Get(id)!.BaseName + ".state-001.json"));
        var r2 = svc.ReplayOnce();
        Assert.Equal(1, r2.Applied);
        Assert.Equal(PendingChangeState.Applied, q.Get(id)!.State);
        Assert.Equal(2, applicate);
    }

    [Fact]
    public void Punto8_ElementoReplayingOrfano_ViaRiprovatoAlPassaggioSuccessivo()
    {
        var q = Queue();
        var id = q.Enqueue(LocalPendingChangeQueueTests.Req()).ChangeId;
        q.Transition(id, PendingChangeState.Replaying, "", countAttempt: true);   // passaggio precedente morto a meta'
        var svc = FakeService(q, new FakeApplier(_ => new(PendingApplyOutcome.Applied, "ok")));

        var report = svc.ReplayOnce();

        Assert.Equal(1, report.Applied);
        Assert.Equal(PendingChangeState.Applied, q.Get(id)!.State);
    }

    [Fact]
    public void Punto16_ModificheSuMedesimaBaseSenzaCatena_RestanoEntrambe_MergeATreVie()
    {
        var t1 = Seed(NewTest());
        var q = Queue();
        // L'utente salva A, chiude, riapre il Test dalla base (non vede A) e fa un'altra modifica su un altro campo.
        var a = q.Enqueue(Edit(t1, t => t.Descrizione = "modifica A")).ChangeId;
        var b = q.Enqueue(Edit(t1, t => t.DescrizioneBreve = "modifica B")).ChangeId;

        var report = Service(q, _repoA).ReplayOnce();

        Assert.Equal(0, report.Superseded);          // prima del fix: A scartata in silenzio ("Sostituita ... stessa base")
        Assert.Equal(2, report.Applied);
        Assert.Equal(PendingChangeState.Applied, q.Get(a)!.State);
        Assert.DoesNotContain("Sostituita", q.Get(a)!.Reason);
        var finale = _repoA.LoadCurrent(t1)!;
        Assert.Equal("modifica A", finale.Descrizione);
        Assert.Equal("modifica B", finale.DescrizioneBreve);
    }

    [Fact]
    public void Punto16_StessoCampoSenzaCatena_ConflittoEsplicito_LaPrimaEApplicata()
    {
        var t1 = Seed(NewTest());
        var q = Queue();
        var a = q.Enqueue(Edit(t1, t => t.Descrizione = "versione A")).ChangeId;
        var b = q.Enqueue(Edit(t1, t => t.Descrizione = "versione B")).ChangeId;

        var report = Service(q, _repoA).ReplayOnce();

        Assert.Equal(0, report.Superseded);
        Assert.Equal(PendingChangeState.Applied, q.Get(a)!.State);
        Assert.Equal(PendingChangeState.Conflict, q.Get(b)!.State);
        Assert.Equal("versione A", _repoA.LoadCurrent(t1)!.Descrizione);
    }

    [Fact]
    public void Punto16_CatenaDiTreModifiche_SoloLUltimaApplicata()
    {
        var t1 = Seed(NewTest());
        var q = Queue();
        var a = q.Enqueue(Edit(t1, t => t.Descrizione = "v1")).ChangeId;
        var b = q.Enqueue(Edit(t1, t => t.Descrizione = "v2", parent: a)).ChangeId;
        var c = q.Enqueue(Edit(t1, t => t.Descrizione = "v3", parent: b)).ChangeId;

        var report = Service(q, _repoA).ReplayOnce();

        Assert.Equal(2, report.Superseded);
        Assert.Equal(1, report.Applied);
        Assert.Equal("v3", _repoA.LoadCurrent(t1)!.Descrizione);
        Assert.Contains("Sostituita", q.Get(a)!.Reason);
        Assert.Contains("Sostituita", q.Get(b)!.Reason);
    }

    [Fact]
    public void Replay_DeletedSharedTest_IsConflict_NotResurrected()
    {
        var t1 = Seed(NewTest());
        var q = Queue();
        q.Enqueue(Edit(t1, t => t.Descrizione = "x"));
        File.Delete(_repoA.FilePathOf(t1));

        var report = Service(q, _repoA).ReplayOnce();

        Assert.Equal(1, report.Conflicts);
        Assert.False(File.Exists(_repoA.FilePathOf(t1)));
    }

    [Fact]
    public void QueueNotLostOnRestart_NewServiceInstanceReplaysIt()
    {
        var t1 = Seed(NewTest());
        var q = Queue();
        q.Enqueue(Edit(t1, t => t.Descrizione = "sopravvissuta"));
        q = null;   // l'app si chiude con la modifica ancora in coda

        var reopened = Queue();
        Assert.Equal(1, reopened.PendingCount);
        Service(reopened, _repoA).ReplayOnce();

        Assert.Equal("sopravvissuta", _repoA.LoadCurrent(t1)!.Descrizione);
    }

    [Fact]
    public async Task BackgroundLoop_AppliesWhenWorkspaceBecomesWritable_OnPoke_WithoutBlockingCaller()
    {
        var t1 = Seed(NewTest());
        var q = Queue();
        _writable = false;
        using var svc = Service(q, _repoA, new PendingReplayOptions { InitialBackoff = TimeSpan.FromMilliseconds(50), MaxBackoff = TimeSpan.FromMilliseconds(400) });
        var sw = Stopwatch.StartNew();
        svc.Start();
        q.Enqueue(Edit(t1, t => t.Descrizione = "in background"));
        Assert.True(sw.ElapsedMilliseconds < 1000, "Start/Enqueue non devono bloccare il chiamante.");
        await Task.Delay(300);
        Assert.Equal(1, q.PendingCount);

        _writable = true;
        svc.Poke();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (q.PendingCount > 0 && DateTime.UtcNow < deadline) await Task.Delay(50);

        Assert.Equal(0, q.PendingCount);
        Assert.Equal("in background", _repoA.LoadCurrent(t1)!.Descrizione);
    }

    [Fact]
    public void Backoff_DoublesFrom5sUpTo5min()
    {
        var o = new PendingReplayOptions();
        var d = TimeSpan.Zero;
        var seq = new List<double>();
        for (var i = 0; i < 9; i++) { d = PendingChangeReplayService.NextBackoff(d, o); seq.Add(d.TotalSeconds); }
        Assert.Equal(new double[] { 5, 10, 20, 40, 80, 160, 300, 300, 300 }, seq);
    }

    [Fact]
    public void Replay_ThousandQueuedChanges_CompleteWithin30Seconds()
    {
        const int n = 1000;
        var tests = new List<TestCase>();
        for (var i = 0; i < n; i++)
        {
            var tc = NewTest($"T-BD-{i + 1:D4}");
            _repoA.Save(tc, isNew: true);
            tests.Add(_repoA.LoadCurrent(tc)!);
        }
        var q = Queue("big");
        foreach (var t in tests) q.Enqueue(Edit(t, x => x.Descrizione = "modifica " + x.Id));
        Assert.Equal(n, q.PendingCount);

        var sw = Stopwatch.StartNew();
        var report = Service(q, _repoA).ReplayOnce();
        sw.Stop();

        Assert.Equal(n, report.Applied);
        Assert.Equal(0, q.PendingCount);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"Replay di {n} modifiche in {sw.Elapsed.TotalSeconds:0.0}s");
        Assert.Equal("modifica T-BD-0500", _repoA.LoadCurrent(tests[499])!.Descrizione);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("master")]
    [InlineData("unauth")]
    public void Replay_TransientAuthorizeError_KeepsEntryPending(string kind)
    {
        var t1 = Seed(NewTest("T-AUTH-RETRY"));
        var q = Queue("auth_" + kind);
        q.Enqueue(Edit(t1, t => t.Descrizione = "dopo"));

        PendingAuthorization Authorize(string _) => kind switch
        {
            "io" => throw new IOException("errore transitorio lettura operatori"),
            "master" => throw new MasterDataReadException("operatori.json", "file in aggiornamento"),
            _ => throw new UnauthorizedAccessException("accesso temporaneamente negato")
        };

        var svc = new PendingChangeReplayService(q, new IPendingChangeApplier[] { new TestPendingChangeApplier(_repoA) }, Authorize, () => true);
        var report = svc.ReplayOnce();

        Assert.True(report.TransientFailure);
        Assert.Equal(0, report.Rejected);
        Assert.Equal(1, q.PendingCount);
        Assert.Equal(PendingChangeState.Pending, Assert.Single(q.Snapshot()).State);
    }
}
