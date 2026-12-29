using TestLoom.App.Models;
using TestLoom.App.Services;
using Xunit.Abstractions;

namespace TestLoom.App.Tests;

/// <summary>Chaos 01-03, 19-21, 36-37: concorrenza reale (thread) e consegna disordinata (simulatore). SIMULAZIONE su disco locale, non OneDrive reale.</summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class ChaosConcurrencyTests(ITestOutputHelper output)
{
    /// <summary>
    /// N PC REALI (processi MultiPcHost) modificano concorrentemente lo stesso Test "caldo" e un Test proprio, con repository reali.
    /// Un salvataggio con revisione obsoleta deve essere respinto (mai sovrascrittura silenziosa): rev finale = 1 + successi.
    /// </summary>
    private void RunHosts(ChaosEnv env, int hosts, int opsEach, int seed)
    {
        var rootHost = env.Root + "_hosts";
        var list = new List<ChaosHost>();
        try
        {
            // il primo host fa bootstrap e crea il Test caldo; gli altri partono dopo (workspace gia' inizializzato)
            list.Add(new ChaosHost(env.Root, Path.Combine(rootHost, "h0")));
            Assert.True(list[0].Send("createTest", ("id", "T-HOT-0001"), ("descrizione", "base")).Ok);
            for (var i = 1; i < hosts; i++) list.Add(new ChaosHost(env.Root, Path.Combine(rootHost, $"h{i}")));
            int ok = 0, rejected = 0;
            var own = new System.Collections.Concurrent.ConcurrentBag<string>();
            var threads = list.Select((h, i) => new Thread(() =>
            {
                var rng = new Random(seed * 17 + i);
                var myId = $"T-OWN-{i:D3}";
                for (var op = 0; op < opsEach; op++)
                {
                    h.Send("refresh");
                    if (op == 0 && h.Send("createTest", ("id", myId), ("descrizione", $"own{i}")).Ok) own.Add(myId);
                    var r = h.Send("editTest", ("id", "T-HOT-0001"), ("descrizione", $"h{i}-op{op}"));
                    if (r.Ok) Interlocked.Increment(ref ok); else Interlocked.Increment(ref rejected);
                    Thread.Sleep(rng.Next(0, 40));
                }
            })).ToList();
            threads.ForEach(t => t.Start()); threads.ForEach(t => t.Join());
            output.WriteLine($"hosts={hosts} ok={ok} rejected={rejected} own={own.Count}");
            Assert.True(ok >= 1);
            var finale = JsonIo.TryRead<TestCase>(Directory.GetFiles(env.Paths.TestCasesDir, "testcase_T-HOT-0001.json", SearchOption.AllDirectories).Single(), out var err);
            Assert.NotNull(finale);
            Assert.Equal(1 + ok, finale!.RevisioneDati);   // nessun aggiornamento perso, nessuna revisione fantasma
            var ids = Directory.GetFiles(env.Paths.TestCasesDir, "testcase_*.json", SearchOption.AllDirectories).Select(f => JsonIo.TryRead<TestCase>(f, out _)!.Id).ToList();
            Assert.Equal(ids.Count, ids.Distinct().Count());
            foreach (var id in own) Assert.Contains(id, ids);
        }
        finally { list.ForEach(h => h.Dispose()); }
    }

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos01_TwoOperatorsSaveConcurrently(int seed) => ChaosRun.Execute(output, "Chaos01", seed, env =>
    {
        RunHosts(env, 2, 6, seed);
        env.AssertIntegrity("due operatori");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos02_FiveOperatorsSaveConcurrently(int seed) => ChaosRun.Execute(output, "Chaos02", seed, env =>
    {
        RunHosts(env, 5, 4, seed);
        env.AssertIntegrity("cinque operatori");
    });

    [Theory, MemberData(nameof(ChaosSeeds.One), MemberType = typeof(ChaosSeeds))]
    public void Chaos03_TenConcurrentOperations(int seed) => ChaosRun.Execute(output, "Chaos03", seed, env =>
    {
        RunHosts(env, 10, 3, seed);
        env.AssertIntegrity("dieci operatori");
    });

    /// <summary>
    /// DIFETTO REALE (stesso processo, thread diversi - es. thread UI + manutenzione): WorkflowTransactionService.Begin -> RecoverPending legge il manifest
    /// di una transazione VIVA di un altro thread prima di controllare _attive (e prima che Begin la registri): la lettura senza FileShare.Delete fa fallire
    /// il MoveFile del manifest del proprietario (UnauthorizedAccessException), il commit/rollback del proprietario fallisce e lascia marker + tx-* orfani
    /// che bloccano tutte le scritture per l'intero lease (180 s). Riproduzione deterministica a seed fisso.
    /// </summary>
    [Theory, MemberData(nameof(ChaosSeeds.One), MemberType = typeof(ChaosSeeds))]
    public void ChaosDefect01_InProcessThreads_RecoverPendingDisturbsLiveTransaction(int seed) => ChaosRun.Execute(output, "ChaosDefect01", seed, env =>
    {
        var stop = false;
        var intruder = new Thread(() => { while (!Volatile.Read(ref stop)) { try { WorkflowTransactionService.RecoverPending(env.Paths); } catch { } } });
        intruder.Start();
        var failures = new List<string>();
        try
        {
            for (var i = 0; i < 60; i++)
            {
                var r = env.PairSave(0, $"live{i}", env.ReadTc(0)!.RevisioneDati);
                if (!r.Committed) { failures.Add(r.Error!); break; }
            }
        }
        finally { Volatile.Write(ref stop, true); intruder.Join(); }
        Assert.True(failures.Count == 0, "una transazione viva e' stata rovinata da RecoverPending di un altro thread: " + string.Join(" | ", failures));
        env.AssertIntegrity("difetto in-process");
    });

    /// <summary>La recovery di un altro thread, nell'istante in cui la transazione nuova diventa visibile su disco, non deve toccarla (senza ripetizioni né attese).</summary>
    [Theory, MemberData(nameof(ChaosSeeds.One), MemberType = typeof(ChaosSeeds))]
    public void RecoveryDuranteLaCreazione_NonToccaLaTransazioneNuova(int seed) => ChaosRun.Execute(output, "ChaosDefect01Creazione", seed, env =>
    {
        var visti = 0; var toccata = false; Exception? errore = null;
        WorkflowTransactionService.TransazioneVisibileTestHook = root =>
        {
            if (root != env.Paths.Root) return;
            visti++;
            var t = new Thread(() => { try { WorkflowTransactionService.RecoverPending(env.Paths); } catch (Exception ex) { errore = ex; } });
            var prima = WorkflowTransactionService.TransactionDirectoriesForRecovery(root);
            t.Start(); t.Join();
            toccata = prima.Count != 1 || !Directory.Exists(prima[0]);
        };
        try
        {
            var r = env.PairSave(0, "nuova", env.ReadTc(0)!.RevisioneDati);
            Assert.True(r.Committed, r.Error);
        }
        finally { WorkflowTransactionService.TransazioneVisibileTestHook = null; }
        Assert.Equal(1, visti);
        Assert.False(toccata, "la recovery ha chiuso la transazione viva di un altro thread");
        Assert.Null(errore);
        env.AssertIntegrity("recovery durante la creazione");
    });

    /// <summary>Un altro programma (antivirus, seconda finestra) che legge il manifest per un attimo non deve far fallire il salvataggio.</summary>
    [Theory, MemberData(nameof(ChaosSeeds.One), MemberType = typeof(ChaosSeeds))]
    public void ManifestLettoPerUnAttimoDaUnAltroProgramma_IlSalvataggioRiesce(int seed) => ChaosRun.Execute(output, "ManifestOccupato", seed, env =>
    {
        Thread? lettore = null;
        var r = env.PairSave(0, "occupato", env.ReadTc(0)!.RevisioneDati, passo =>
        {
            if (passo != "afterMarker") return;
            var manifest = Path.Combine(Assert.Single(WorkflowTransactionService.TransactionDirectoriesForRecovery(env.Paths.Root)), "manifest.json");
            var aperto = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
            lettore = new Thread(() => { Thread.Sleep(80); aperto.Dispose(); });
            lettore.Start();
        });
        lettore!.Join();
        Assert.True(r.Committed, r.Error);
        env.AssertIntegrity("manifest occupato");
    });

    /// <summary>Una transazione che finisce mentre un altro thread ne elenca la cartella non è un "salvataggio interrotto".</summary>
    [Theory, MemberData(nameof(ChaosSeeds.One), MemberType = typeof(ChaosSeeds))]
    public void RecoveryDuranteLaFine_NonSegnalaUnFalsoSalvataggioInterrotto(int seed) => ChaosRun.Execute(output, "ChaosDefect01Fine", seed, env =>
    {
        var stop = false; Exception? errore = null;
        var altri = Enumerable.Range(0, 3).Select(_ => new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
                try { WorkflowTransactionService.RecoverPending(env.Paths); }
                catch (Exception ex) { Interlocked.CompareExchange(ref errore, ex, null); return; }
        })).ToList();
        altri.ForEach(t => t.Start());
        try { for (var i = 0; i < 300 && Volatile.Read(ref errore) == null; i++) using (WorkflowTransactionService.Begin(env.Paths, $"vuota-{i}")) { } }
        finally { Volatile.Write(ref stop, true); altri.ForEach(t => t.Join()); }
        Assert.Null(errore);
    });

    // ---- 19-21: due PC con repository reali -----------------------------------------------------------------------------

    private static TestCaseRepository Repo(ChaosEnv env, string name) =>
        new(env.Paths, new LocalTestIndexStore(env.Root, Path.Combine(env.Root + "_local", name)), $"chaos-{name}");

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos19_TwoPcsEditSameTest_NoSilentOverwrite(int seed) => ChaosRun.Execute(output, "Chaos19", seed, env =>
    {
        var a = Repo(env, "pcA"); var b = Repo(env, "pcB");
        var tc = new TestCase { Uid = Guid.NewGuid(), Id = "TC-SAME-1", Componente = "ECM", Veicoli = ["Dalia"], Veicolo = "Dalia", Descrizione = "v0", ModificatoDa = "x" };
        a.Save(tc, isNew: true);
        b.RefreshIndex();
        var ta = a.GetById("TC-SAME-1")!; var tb = b.GetById("TC-SAME-1")!;
        var rev = ta.RevisioneDati;
        var first = env.Rng.Next(2) == 0;
        ta.Descrizione = "dal PC A"; tb.Descrizione = "dal PC B";
        var primo = first ? a : b; var secondo = first ? b : a;
        var tPrimo = first ? ta : tb; var tSecondo = first ? tb : ta;
        primo.Save(tPrimo, isNew: false, revisioneAttesa: rev);
        var ex = Assert.Throws<ConflittoRevisioneException>(() => secondo.Save(tSecondo, isNew: false, revisioneAttesa: rev));
        output.WriteLine($"conflitto rilevato: {ex.Message}");
        var finale = JsonIo.TryRead<TestCase>(primo.FilePathOf(tPrimo), out _)!;
        Assert.Equal(tPrimo.Descrizione, finale.Descrizione);          // la modifica committata e' intatta
        Assert.Equal(rev + 1, finale.RevisioneDati);                   // una sola revisione avanzata
        env.AssertIntegrity("stesso test");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos20_TwoPcsEditDifferentEntities_BothSurvive(int seed) => ChaosRun.Execute(output, "Chaos20", seed, env =>
    {
        var loc = env.Root + "_hosts";
        using var a = new ChaosHost(env.Root, Path.Combine(loc, "a"));
        Assert.True(a.Send("createTest", ("id", "T-DIFF-A"), ("descrizione", "a0")).Ok);
        Assert.True(a.Send("createTest", ("id", "T-DIFF-B"), ("descrizione", "b0")).Ok);
        using var b = new ChaosHost(env.Root, Path.Combine(loc, "b"));
        int okA = 0, okB = 0;
        var ta = new Thread(() => { for (var i = 0; i < 5; i++) { a.Send("refresh"); if (a.Send("editTest", ("id", "T-DIFF-A"), ("descrizione", $"a{i + 1}")).Ok) okA++; Thread.Sleep(env.Rng.Next(0, 30)); } });
        var tb = new Thread(() => { for (var i = 0; i < 5; i++) { b.Send("refresh"); if (b.Send("editTest", ("id", "T-DIFF-B"), ("descrizione", $"b{i + 1}")).Ok) okB++; Thread.Sleep(env.Rng.Next(0, 30)); } });
        ta.Start(); tb.Start(); ta.Join(); tb.Join();
        Assert.Equal(5, okA); Assert.Equal(5, okB);   // entita' diverse: nessun conflitto lecito
        string R(string id) => JsonIo.TryRead<TestCase>(Directory.GetFiles(env.Paths.TestCasesDir, $"testcase_{id}.json", SearchOption.AllDirectories).Single(), out _)!.Descrizione;
        Assert.Equal("a5", R("T-DIFF-A")); Assert.Equal("b5", R("T-DIFF-B"));
        env.AssertIntegrity("entita' diverse");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos21_OperatorModifiedDuringSave_NoLostOrPhantomUpdate(int seed) => ChaosRun.Execute(output, "Chaos21", seed, env =>
    {
        // Mentre un salvataggio e' a meta' (Test scritto, NC no) un altro operatore tenta di salvare la stessa coppia: deve essere respinto dalla barriera, non interlacciarsi.
        ChaosSaveResult? intruder = null;
        var r = env.PairSave(0, "principale", env.ReadTc(0)!.RevisioneDati, hook: fase =>
        {
            if (fase != "afterWrite1") return;
            intruder = env.PairSave(0, "intruso", env.ReadTc(0)!.RevisioneDati - 1);
            // lo stesso thread ha una transazione attiva: Begin lancia -> respinto; da un altro thread:
            ChaosSaveResult? other = null;
            var th = new Thread(() => other = env.PairSave(0, "intruso-thread", 2));
            th.Start(); th.Join();
            Assert.False(other!.Committed, "un secondo operatore non deve poter salvare durante la transazione in corso");
        });
        Assert.True(r.Committed, r.Error);
        Assert.False(intruder!.Committed);
        env.AssertIntegrity("modifica durante salvataggio");
    });

    // ---- 36-37: ricevuta duplicata e consegna disordinata ---------------------------------------------------------------

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos36_ReceiptPublishedMultipleTimes_IsIdempotent(int seed) => ChaosRun.Execute(output, "Chaos36", seed, env =>
    {
        var id = Guid.NewGuid();
        var rec = new WorkflowTransactionCommitReceipt
        {
            Id = id, StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow, DeviceId = ChaosEnv.Foreign, Device = "X", Description = "dup",
            Entries = [new WorkflowTransactionCommitEntry
            {
                RelativePath = WorkflowTransactionVisibilityService.NormalizeRelativePath(env.Root, env.NcPath(0)),
                FinalSha256 = WorkflowTransactionVisibilityService.Hash([1, 2, 3]), LogicallyDeleted = false
            }]
        };
        for (var i = 0; i < 5 + env.Rng.Next(5); i++) WorkflowCommitLedgerService.Publish(env.Paths, rec);
        var lines = File.ReadAllLines(Path.Combine(env.LedgerDir(ChaosEnv.Foreign), "current.ndjson")).Where(l => l.Contains(id.ToString("N")) || l.Contains(id.ToString())).ToList();
        Assert.Single(lines);
        Assert.Equal(EsitoRicevutaCommit.Committed, WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, ChaosEnv.Foreign, id, out _));
        // Stessa ricevuta con contenuto diverso: rifiutata, mai accettata in silenzio.
        rec.Description = "diversa"; rec.Entries[0].FinalSha256 = WorkflowTransactionVisibilityService.Hash([9]);
        Assert.Throws<InvalidDataException>(() => WorkflowCommitLedgerService.Publish(env.Paths, rec));
        // Una vera transazione committata due volte via recovery non duplica nulla.
        Assert.True(env.PairSave(0, "x", 1).Committed);
        WorkflowTransactionService.RecoverPending(env.Paths);
        env.AssertIntegrity("ricevuta ripetuta");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos37_RandomOrderPropagation_ConvergesWithoutLossOrTornPairs(int seed) => ChaosRun.Execute(output, "Chaos37", seed, env =>
    {
        var rootB = env.Root + "_B";
        var sim = new OneDriveFolderSyncSimulator(env.Root, rootB, seed) { OrdineArbitrario = true, RitardoDiDefaultTick = 2 };
        var peer = new ChaosEnv(seed, env.Pairs, rootB, seedData: false);
        env.Rebind();
        sim.PropagaFinoAConvergenza();
        peer.AdoptDiskAsCommitted();
        for (var i = 0; i < 12; i++)
        {
            var k = env.Rng.Next(env.Pairs);
            Assert.True(env.PairSave(k, $"s{i}", env.ReadTc(k)!.RevisioneDati).Committed);
            sim.Propaga(ritardoTickPerNuoviCambiamenti: env.Rng.Next(0, 4));
        }
        sim.PropagaFinoAConvergenza(200);
        // Convergenza: i due lati hanno byte identici per ogni file di dominio, nessuna coppia a meta'.
        for (var k = 0; k < env.Pairs; k++)
        {
            Assert.Equal(File.ReadAllBytes(env.TcPath(k)), File.ReadAllBytes(peer.TcPath(k)));
            Assert.Equal(File.ReadAllBytes(env.NcPath(k)), File.ReadAllBytes(peer.NcPath(k)));
            Assert.Equal(env.ReadTc(k)!.RevisioneDati, env.ReadNc(k)!.RevisioneDati);
        }
        env.AssertIntegrity("lato A");
        peer.AdoptDiskAsCommitted();
        peer.AssertIntegrity("lato B");
        Assert.True(peer.GuardBlocks(out _) == false);
        peer.Dispose();
    });
}
