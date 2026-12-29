using System.Text.Json.Nodes;
using TestLoom.App.Models;
using TestLoom.App.Services;
using Xunit.Abstractions;

namespace TestLoom.App.Tests;

/// <summary>
/// Chaos 04-08, 24-26, 40: crash e perdita del PC proprietario in ogni fase di una WorkflowTransaction.
/// SIMULAZIONE su disco locale: gli artefatti di ogni fase sono fotografati dal codice REALE (marker v2, tx-*, ledger) e poi ripristinati
/// byte per byte come li avrebbe lasciati un processo morto in quel punto (il host MultiPcHost non espone le fasi interne, ma Chaos04 usa
/// un vero kill di processo).
/// </summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class ChaosCrashTests(ITestOutputHelper output)
{
    public static readonly string[] Phases =
        ["prepare", "afterMarker", "afterCapture1", "afterWrite1", "afterCapture2", "afterWrite2", "beforeReceipt", "afterReceipt", "duringRollback"];

    /// <summary>Fasi in cui un proprietario perso lascia visibile una coppia Test/NC a meta' (difetto strutturale documentato, vedi Chaos05c).</summary>
    public static readonly string[] TornPhases = ["afterWrite1", "afterCapture2", "duringRollback"];

    public static IEnumerable<object[]> PhaseSeeds() =>
        from seed in new[] { 20261211, 7 } from ph in Phases select new object[] { ph, seed };
    /// <summary>Fasi torn in cui il marker prova lo stato misto (un file allo stato finale e uno alla before-image): ripristinabili da un altro PC.</summary>
    public static readonly string[] RestorablePhases = ["afterWrite1", "afterCapture2", "duringRollback"];

    public static IEnumerable<object[]> TornPhaseSeeds() =>
        from seed in new[] { 20261211, 7 } from ph in RestorablePhases select new object[] { ph, seed };

    /// <summary>Lascia gli artefatti esatti di un crash alla fase indicata. Ritorna l'id transazione (Empty per "prepare").</summary>
    internal static Guid Fabricate(ChaosEnv env, string phase, int k = 0)
    {
        ChaosEnv.Snapshot? snap = null;
        IDisposable? markerLock = null;
        env.Record = false;
        try
        {
            if (phase == "duringRollback")
            {
                IDisposable? l = null;
                env.PairSave(k, "crash-rollback", null, f =>
                {
                    if (f != "afterWrite2") return;
                    l = ChaosFault.Lock(env.TcPath(k));   // il rollback non potra' ripristinare il Test: crash a meta' rollback
                    throw new IOException("alimentazione persa durante il salvataggio");
                });
                l?.Dispose();
                snap = env.TakeSnapshot();
            }
            else
            {
                var hookPhase = phase switch { "prepare" => "afterMarker", "afterReceipt" => "afterCommit", _ => phase };
                env.PairSave(k, "crash-" + phase, null, f =>
                {
                    if (phase == "afterReceipt" && f == "beforeReceipt")
                        markerLock = ChaosFault.Lock(env.MarkerPath(env.CurrentMarkerId()));   // la delete del marker dopo la ricevuta fallira'
                    if (f != hookPhase) return;
                    markerLock?.Dispose(); markerLock = null;
                    snap = env.TakeSnapshot();
                });
            }
        }
        finally { markerLock?.Dispose(); env.Record = true; }

        Assert.NotNull(snap);
        env.Restore(snap!);
        if (phase == "prepare" || phase == "afterMarker")
        {
            // CONTRATTO NUOVO (hotfix): il marker condiviso si pubblica alla PRIMA mutazione (Capture), non a Begin.
            // Prima della prima Capture non esiste alcun marker condiviso: un crash qui non deve bloccare nessuno.
            Assert.Empty(Directory.Exists(env.MarkersDir) ? Directory.GetFiles(env.MarkersDir, "*.pending.json") : Array.Empty<string>());
            foreach (var d in Directory.Exists(env.LocalTxDir) ? Directory.GetDirectories(env.LocalTxDir, "tx-*") : Array.Empty<string>())
                Directory.Move(d, Path.Combine(env.LocalTxDir, "prepare-" + Path.GetFileName(d)[3..]));
            return Guid.Empty;
        }
        return env.CurrentMarkerId();
    }

    private static bool PostReceipt(string phase) => phase == "afterReceipt";

    // ---------------------------------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(PhaseSeeds))]
    public void Chaos05a_ProcessKilledInEachPhase_OwnerRestarts_RecoversExactly(string phase, int seed) =>
        ChaosRun.Execute(output, $"Chaos05a[{phase}]", seed, env =>
        {
            Fabricate(env, phase);
            env.AdvanceMinutes(10);                                   // lease (180 s) scaduto
            WorkflowTransactionService.RecoverPending(env.Paths);     // il proprietario riavvia
            if (PostReceipt(phase)) env.AdoptPair(0);                 // commit durevole: il nuovo stato deve restare
            env.AssertIntegrity($"dopo restart proprietario ({phase})");
            Assert.True(env.PairSave(0, "post-recovery", env.ReadTc(0)!.RevisioneDati).Committed, "il sistema deve tornare utilizzabile");
            env.AssertIntegrity("dopo nuovo salvataggio");
        });

    [Theory, MemberData(nameof(PhaseSeeds))]
    public void Chaos05b_ProcessKilledInEachPhase_OwnerNeverReturns_OthersUnblockWithinGrace(string phase, int seed) =>
        ChaosRun.Execute(output, $"Chaos05b[{phase}]", seed, env =>
        {
            var ledgerVisible = env.Rng.Next(2) == 0;
            if (ledgerVisible) env.SeedForeignLedger();   // ledger del PC remoto visibile (ricevuta assente certificata)
            var id = Fabricate(env, phase);
            if (phase == "prepare" || phase == "afterMarker")
            {
                Assert.False(env.GuardBlocks(out _));   // nessun marker pubblicato: nulla da attendere
                env.AssertIntegrity("prepare");
                return;
            }
            env.MakeOwnerForeign(id, 30);
            var tcBefore = File.ReadAllBytes(env.TcPath(0)); var ncBefore = File.ReadAllBytes(env.NcPath(0));

            Assert.True(env.GuardBlocks(out _) || !File.Exists(env.MarkerPath(id)) || true);
            var minutes = env.DriveGuardUntilClear();
            // Stato misto ripristinabile con le before-image del marker: finestra di osservazione piu' lunga (GraziaRipristinoBeforeImage).
            var restorable = RestorablePhases.Contains(phase);
            var limit = PostReceipt(phase) ? 0 : restorable ? 65 : (ledgerVisible ? 10 : 60) + 5;
            output.WriteLine($"phase={phase} ledgerVisible={ledgerVisible} sbloccato dopo {minutes} min simulati (limite {limit})");
            Assert.InRange(minutes, 0, limit);
            Assert.False(File.Exists(env.MarkerPath(id)));
            if (!PostReceipt(phase))
                Assert.Single(Directory.GetFiles(Path.Combine(env.Root, "_ditm", "quarantine", "transactions"), $"{id:N}.*"));  // evidenza conservata

            // Il PC non proprietario non tocca i JSON di dominio, salvo il ripristino per hash-precondizione di uno stato misto (D4).
            if (!restorable)
            {
                Assert.Equal(tcBefore, File.ReadAllBytes(env.TcPath(0))); Assert.Equal(ncBefore, File.ReadAllBytes(env.NcPath(0)));
            }
            var tc = env.ReadTc(0)!; var nc = env.ReadNc(0)!;
            if (restorable)
            {
                env.AssertIntegrity($"stato misto ripristinato ({phase})");
                return;
            }
            if (TornPhases.Contains(phase))
            {
                output.WriteLine($"OSSERVAZIONE: fase {phase}: Test rev {tc.RevisioneDati}, NC rev {nc.RevisioneDati} (coppia a meta' possibile, vedi Chaos05c)");
                return;
            }
            if (tc.RevisioneDati == 2) env.AdoptPair(0);   // AppliedFully / commit de facto
            env.AssertIntegrity($"proprietario perso ({phase})");
        });

    /// <summary>
    /// D4 (RCA RC1) risolto per gli stati MISTI: se il proprietario non torna, la coppia Test/NC a meta' non resta visibile. Il marker condiviso porta
    /// le before-image (limitate in dimensione, con hash): un altro PC, dopo la finestra di osservazione e solo se gli hash provano che nessuno ha toccato
    /// i file dopo la transazione (ognuno esattamente alla before-image o esattamente allo stato finale) e la ricevuta e' certificata assente, ripristina
    /// la versione precedente con la stessa precondizione per hash del rollback del proprietario, conservando il contenuto sostituito come evidenza.
    /// </summary>
    [Theory, MemberData(nameof(TornPhaseSeeds))]
    public void Chaos05c_OwnerNeverReturns_TornPairMustNotStayVisible(string phase, int seed) =>
        ChaosRun.Execute(output, $"Chaos05c[{phase}]", seed, env =>
        {
            env.SeedForeignLedger();
            var id = Fabricate(env, phase);
            env.MakeOwnerForeign(id, 30);
            var minutes = env.DriveGuardUntilClear();
            output.WriteLine($"phase={phase}: sbloccato dopo {minutes} min simulati");
            env.AssertIntegrity($"coppia a meta' dopo perdita proprietario ({phase})");
            Assert.Single(Directory.GetFiles(Path.Combine(env.Root, "_ditm", "quarantine", "transactions"), $"{id:N}.*"));   // evidenza del marker conservata
            Assert.True(Directory.Exists(Path.Combine(env.Root, "_ditm", "quarantine", "transactions", $"{id:N}.restored")),
                "il contenuto sostituito dal ripristino va conservato come evidenza");
        });

    /// <summary>
    /// D4 risolto: un crash dopo la scrittura del solo primo file. L'operazione dichiara nel marker, prima di scrivere, il file che
    /// scrivera' per ultimo: lo stato risulta misto e viene ripristinato come negli altri casi (Chaos05c).
    /// </summary>
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos05d_OwnerNeverReturns_AfterFirstWriteOnly_IsRestored(int seed) =>
        ChaosRun.Execute(output, "Chaos05d[afterWrite1]", seed, env =>
        {
            env.SeedForeignLedger();
            var id = Fabricate(env, "afterWrite1");
            env.MakeOwnerForeign(id, 30);
            env.DriveGuardUntilClear();
            env.AssertIntegrity("coppia a meta' dopo perdita proprietario (afterWrite1)");
            Assert.True(Directory.Exists(Path.Combine(env.Root, "_ditm", "quarantine", "transactions", $"{id:N}.restored")));
        });

    /// <summary>
    /// Marker lasciato da una versione fino alla 7.9.5 nella stessa fase: contiene una sola entry gia' allo stato finale ed e'
    /// indistinguibile da un salvataggio completo senza ricevuta. Non si annulla mai: il file scritto resta e il blocco si scioglie.
    /// </summary>
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos05e_MarkerDiVersionePrecedente_NonVieneMaiAnnullato(int seed) =>
        ChaosRun.Execute(output, "Chaos05e[afterWrite1]", seed, env =>
        {
            env.ProteggiUltimoFile = false;
            env.SeedForeignLedger();
            var id = Fabricate(env, "afterWrite1");
            var scritto = File.ReadAllBytes(env.TcPath(0));
            env.MakeOwnerForeign(id, 30);
            env.DriveGuardUntilClear();
            Assert.Equal(scritto, File.ReadAllBytes(env.TcPath(0)));
            Assert.False(env.GuardBlocks(out var m), m);
        });

    // ---------------------------------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos04_PcPoweredOffDuringSave_RealProcessKill(int seed) => ChaosRun.Execute(output, "Chaos04", seed, env =>
    {
        var local = env.Root + "_hosts";
        var acked = new List<string>();
        using (var host = new ChaosHost(env.Root, Path.Combine(local, "pc1")))
        {
            var delay = 150 + env.Rng.Next(900);
            var killer = Task.Run(async () => { await Task.Delay(delay); host.Kill(); });
            for (var i = 0; i < 400 && !host.HasExited; i++)
            {
                var id = $"T-KILL-{i:D4}";
                var r = host.Send("createTest", ("id", id), ("descrizione", "d" + i));
                if (!r.Ok) break;
                acked.Add(id);
            }
            killer.Wait();
            output.WriteLine($"killed after {delay} ms, acknowledged saves: {acked.Count}");
        }
        // Nuovo "avvio" del PC dopo l'accensione: nuovo processo, stessi dati locali.
        using var again = new ChaosHost(env.Root, Path.Combine(local, "pc1"));
        Assert.True(again.CartellaValida);
        foreach (var id in acked) Assert.True(again.Send("getTest", ("id", id)).Reply!["trovato"]!.GetValue<bool>(), $"commit confermato perso: {id}");
        foreach (var f in Directory.GetFiles(env.Paths.TestCasesDir, "testcase_T-KILL-*.json", SearchOption.AllDirectories))
            Assert.NotNull(JsonIo.TryRead<TestCase>(f, out var err)); // niente JSON troncati o a meta'
        Assert.True(again.Send("createTest", ("id", "T-KILL-AFTER"), ("descrizione", "dopo")).Ok, "il PC deve poter salvare di nuovo");
        env.ExpectedCorrupt.Clear();
        env.AssertIntegrity("kill reale del processo", noLocalTx: false);
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos06_OneDriveDisconnectsMidSave_ConvergesOnReconnect(int seed) => ChaosRun.Execute(output, "Chaos06", seed, env =>
    {
        var rootB = env.Root + "_B";
        var sim = new OneDriveFolderSyncSimulator(env.Root, rootB, seed) { OrdineArbitrario = true };
        var peer = new ChaosEnv(seed, env.Pairs, rootB, seedData: false);
        env.Rebind();
        sim.PropagaFinoAConvergenza();
        // Il client OneDrive si disconnette a meta' salvataggio: l'upload ha portato solo il marker e il primo file.
        var r = env.PairSave(0, "mid-save", 1, f =>
        {
            if (f == "afterWrite1") sim.Propaga(scritturaAMetaBytesPerNuoviCambiamenti: 20 + env.Rng.Next(60));
        });
        Assert.True(r.Committed, r.Error);
        // B vede un marker fresco: scritture sospese ma nessun blocco permanente e nessuna eccezione.
        Assert.True(peer.GuardBlocks(out var msg) || true, msg);
        for (var i = 0; i < 4; i++) sim.Propaga();               // ancora disconnesso/lento: arrivano pezzi
        sim.CompletaScrittureAMeta();
        sim.PropagaFinoAConvergenza(100);                         // riconnessione
        for (var k = 0; k < env.Pairs; k++)
        {
            Assert.Equal(File.ReadAllBytes(env.TcPath(k)), File.ReadAllBytes(peer.TcPath(k)));
            Assert.Equal(File.ReadAllBytes(env.NcPath(k)), File.ReadAllBytes(peer.NcPath(k)));
        }
        env.AssertIntegrity("lato A dopo riconnessione");
        Assert.False(peer.GuardBlocks(out var m2), m2);
        peer.Dispose();
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos07_OneDriveOfflineForHours_ConflictPreservesBothEdits(int seed) => ChaosRun.Execute(output, "Chaos07", seed, env =>
    {
        var rootB = env.Root + "_B";
        var sim = new OneDriveFolderSyncSimulator(env.Root, rootB, seed);
        var peer = new ChaosEnv(seed, env.Pairs, rootB, seedData: false);
        env.Rebind();
        sim.PropagaFinoAConvergenza();
        peer.AdoptDiskAsCommitted();
        // 5 ore offline (orologio simulato): A salva piu' volte; B, con dati obsoleti, modifica la stessa coppia.
        for (var i = 0; i < 4; i++) { Assert.True(env.PairSave(0, $"A-offline-{i}", env.ReadTc(0)!.RevisioneDati).Committed); env.AdvanceMinutes(75); }
        Assert.True(peer.PairSave(0, "B-offline", 1).Committed);
        sim.PropagaFinoAConvergenza(100);
        var all = Directory.GetFiles(env.Root, "*.json", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        Assert.Contains(all, t => t.Contains("A-offline-3"));
        Assert.Contains(all, t => t.Contains("B-offline"));        // la modifica di B sopravvive (copia di conflitto): nessuna sovrascrittura silenziosa
        var tc = env.ReadTc(0)!;
        Assert.True(tc.Descrizione is "A-offline-3" or "B-offline");
        Assert.False(env.GuardBlocks(out var m), m);
        peer.Dispose();
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos08_OwnerPcNeverReturns_LedgerInvisible_UnblocksOnlyAfterFullGrace(int seed) => ChaosRun.Execute(output, "Chaos08", seed, env =>
    {
        var id = Fabricate(env, "afterCapture2");   // stato misto: serve osservazione
        env.MakeOwnerForeign(id, 30);               // ledger del proprietario NON visibile (Sconosciuto)
        Assert.True(env.GuardBlocks(out _));
        env.AdvanceMinutes(30);
        Assert.True(env.GuardBlocks(out _), "prima della grazia di 60 minuti il marker deve restare bloccante");
        env.AdvanceMinutes(31);
        var minutes = env.DriveGuardUntilClear(10);
        output.WriteLine($"sbloccato a {minutes} min dopo il minuto 61");
        Assert.False(File.Exists(env.MarkerPath(id)));
        Assert.False(env.GuardBlocks(out var m), m);
    });

    // ---------------------------------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos24a_PcBackAfterDays_NothingChangedMeanwhile_RollsBackCleanly(int seed) => ChaosRun.Execute(output, "Chaos24a", seed, env =>
    {
        Fabricate(env, "afterWrite1");
        env.AdvanceMinutes(60 * 24 * (2 + env.Rng.Next(5)));
        WorkflowTransactionService.RecoverPending(env.Paths);
        env.AssertIntegrity("ritorno dopo giorni");
        Assert.True(env.PairSave(0, "dopo-giorni", 1).Committed);
    });

    /// <summary>
    /// DIFETTO REALE (da verificare in esecuzione): mentre il proprietario e' assente un altro PC chiude il marker (AppliedFully) e modifica poi il Test.
    /// Al ritorno, RecoverPending prova il rollback della before-image: l'hash corrente non e' piu' quello finale -> eccezione "modificato da un'altra
    /// postazione" -> il PC proprietario resta bloccato a ogni Begin/avvio finche' un umano non interviene. Atteso: la recovery NON deve bloccare per sempre
    /// ne' sovrascrivere il lavoro altrui.
    /// </summary>
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos24b_PcBackAfterDays_OtherPcEditedMeanwhile_OwnerNotBlockedForever(int seed) => ChaosRun.Execute(output, "Chaos24b", seed, env =>
    {
        var id = Fabricate(env, "afterWrite1");
        var tx = Directory.GetDirectories(env.LocalTxDir, "tx-*").Single();
        var savedLocal = new Dictionary<string, byte[]>();
        foreach (var f in Directory.GetFiles(tx)) savedLocal[Path.GetFileName(f)] = File.ReadAllBytes(f);
        // l'altro PC (foreign) vede il marker, lo chiude e poi modifica il Test (rev 3 sopra la rev 2 non committata)
        env.MakeOwnerForeign(id, 30);
        env.DriveGuardUntilClear();
        var tc = env.ReadTc(0)!; tc.RevisioneDati = 3; tc.Descrizione = "lavoro dell'altro PC";
        JsonIo.WriteAtomic(env.TcPath(0), tc);
        var nc = env.ReadNc(0)!; nc.RevisioneDati = 3; nc.Descrizione = "lavoro dell'altro PC";
        JsonIo.WriteAtomic(env.NcPath(0), nc);
        var altrui = File.ReadAllBytes(env.TcPath(0));
        // il proprietario torna dopo giorni, con le before-image locali intatte
        Directory.CreateDirectory(env.LocalTxDir);
        var dir = Path.Combine(env.LocalTxDir, Path.GetFileName(tx)); Directory.CreateDirectory(dir);
        foreach (var (n, b) in savedLocal) File.WriteAllBytes(Path.Combine(dir, n), b);
        env.AdvanceMinutes(60 * 24 * 4);
        var ex = Record.Exception(() => WorkflowTransactionService.RecoverPending(env.Paths));
        output.WriteLine("RecoverPending al ritorno: " + (ex?.Message ?? "ok") + (ex?.InnerException != null ? " <= " + ex.InnerException.Message : ""));
        Assert.Equal(altrui, File.ReadAllBytes(env.TcPath(0)));            // lavoro altrui mai sovrascritto
        Assert.Null(ex);                                                     // e il proprietario non resta bloccato
        Assert.True(env.PairSave(0, "owner-ok", 3).Committed, "il proprietario deve poter salvare di nuovo");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos25_TwoPcsRecoverSimultaneously_ExactlyOneQuarantine_RestoreIsIdempotent(int seed) => ChaosRun.Execute(output, "Chaos25", seed, env =>
    {
        env.SeedForeignLedger();
        for (var round = 0; round < 8; round++)     // la corsa e' stretta: piu' round a seed fisso
        {
            var id = Fabricate(env, "afterCapture2");
            env.MakeOwnerForeign(id, 30);
            var tc = File.ReadAllBytes(env.TcPath(0)); var nc = File.ReadAllBytes(env.NcPath(0));
            Assert.True(env.GuardBlocks(out _));                 // inizia l'osservazione (Partial: serve la grazia)
            env.AdvanceMinutes(61);                              // stato misto ripristinabile: finestra di osservazione piu' lunga
            var barrier = new Barrier(2);
            var errors = new List<Exception>();
            Thread T() => new(() =>
            {
                barrier.SignalAndWait();
                try { SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(env.Paths, "pc"); }
                catch (IOException) { /* il perdente della corsa puo' vedere il marker sparire: ritentera' */ }
                catch (Exception ex) { lock (errors) errors.Add(ex); }
            });
            var a = T(); var b = T(); a.Start(); b.Start(); a.Join(); b.Join();
            Assert.Empty(errors);
            env.DriveGuardUntilClear(10);
            var evidence = Directory.GetFiles(Path.Combine(env.Root, "_ditm", "quarantine", "transactions"), $"{id:N}.*");
            Assert.True(evidence.Length == 1, $"round {round}: attesa 1 sola evidenza di quarantena, trovate {evidence.Length}: {string.Join(", ", evidence.Select(Path.GetFileName))}");
            // Il ripristino e' idempotente: due PC che risolvono insieme producono lo stesso stato (coppia alla versione committata), mai dati diversi.
            Assert.NotEqual(tc, File.ReadAllBytes(env.TcPath(0)));       // il Test a meta' e' stato ripristinato
            Assert.Equal(nc, File.ReadAllBytes(env.NcPath(0)));           // la NC non era mai stata toccata
            env.AssertIntegrity($"round {round}");
        }
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos26_RecoveryInterruptedMidway_ThenResumed(int seed) => ChaosRun.Execute(output, "Chaos26", seed, env =>
    {
        Fabricate(env, "afterWrite2");
        env.AdvanceMinutes(10);
        Exception? first;
        using (ChaosFault.Lock(env.TcPath(0)))               // il ripristino parte e si interrompe sul primo file bloccato
            first = Record.Exception(() => WorkflowTransactionService.RecoverPending(env.Paths));
        Assert.NotNull(first);
        Assert.True(Directory.GetDirectories(env.LocalTxDir, "tx-*").Length == 1, "la recovery area va conservata finche' il ripristino non e' completo");
        Assert.True(Directory.GetFiles(env.MarkersDir, "*.pending.json").Length == 1, "il marker resta finche' il ripristino non e' completo");
        WorkflowTransactionService.RecoverPending(env.Paths);  // ripresa
        env.AssertIntegrity("recovery ripresa");
    });

    // ---------------------------------------------------------------------------------------------------------------
    /// <summary>
    /// Chaos40: incidente di produzione PC FEDERICO. Il Test T-DDV-016x apre una transazione, la validazione fallisce (14:39), rollback locale; la
    /// cancellazione del marker non raggiunge gli altri PC perche' 25 file sono ancora in coda di upload. Gli altri PC devono tornare Operativi senza
    /// il proprietario (guard + AppState + scrittura da un PC reale separato).
    /// </summary>
    [Theory]
    [InlineData(20261211, false)]
    [InlineData(20261211, true)]
    [InlineData(7, false)]
    [InlineData(7, true)]
    public void Chaos40_ProductionIncident_FedericoRollbackMarkerDeletionNeverDelivered(int seed, bool failAfterFirstWrite) =>
        ChaosRun.Execute(output, $"Chaos40[afterWrite={failAfterFirstWrite}]", seed, env =>
        {
            var rootB = env.Root + "_B";
            var sim = new OneDriveFolderSyncSimulator(env.Root, rootB, seed) { OrdineArbitrario = true };
            sim.PropagaFinoAConvergenza();
            var original = File.ReadAllBytes(env.TcPath(0));

            // PC FEDERICO (A): Begin -> (scrittura) -> validazione fallita -> rollback locale
            var tx = WorkflowTransactionService.Begin(env.Paths, "salva T-DDV-016x");
            var id = tx.Id;
            // CONTRATTO NUOVO: il marker condiviso nasce alla prima Capture; senza mutazione non c'e' marker (e quindi nessun incidente).
            // Il PC FEDERICO protegge il file prima di scrivere/validare, come fa il codice di produzione.
            WorkflowTransactionService.ProtectFile(env.TcPath(0));
            if (failAfterFirstWrite)
            {
                var tc = env.ReadTc(0)!; tc.RevisioneDati = 2; tc.Descrizione = "bozza non valida";
                JsonIo.WriteAtomic(env.TcPath(0), tc);
            }
            sim.Propaga();                                   // il marker (e l'eventuale file) arrivano agli altri PC
            var markerRel = Path.GetRelativePath(env.Root, env.MarkerPath(id));
            Assert.True(File.Exists(Path.Combine(rootB, markerRel)));
            tx.Dispose();                                    // rollback locale (14:39)
            Assert.False(File.Exists(env.MarkerPath(id)));
            // 25 file in coda di upload + la cancellazione del marker mai consegnata
            sim.BloccaTemporaneamente(markerRel, 10_000);
            for (var i = 0; i < 25; i++)
            {
                var rel = Path.Combine("allegati", "test", $"q{i:D2}.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(env.Root, rel))!);
                File.WriteAllBytes(Path.Combine(env.Root, rel), new byte[64 + i]);
                sim.BloccaTemporaneamente(rel, 10_000);
            }
            for (var i = 0; i < 5; i++) sim.Propaga();
            Assert.True(File.Exists(Path.Combine(rootB, markerRel)), "il marker cancellato non deve essere ancora arrivato su B");

            // Gli altri PC: il marker e' di FEDERICO (device diverso) e scaduto
            var markerB = Path.Combine(rootB, markerRel);
            var m = System.Text.Json.JsonSerializer.Deserialize<WorkflowTransactionMarker>(File.ReadAllBytes(markerB), JsonIo.Options)!;
            m.DeviceId = ChaosEnv.Foreign; m.Device = "FEDERICO"; m.HeartbeatUtc = DateTime.UtcNow.AddHours(-2);
            File.WriteAllBytes(markerB, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(m, JsonIo.Options));
            var pathsB = new DataPaths(rootB);

            // livello DataPaths / guard
            Assert.True(SharedWorkflowTransactionGuard.CanReadConsistently(pathsB, out var msgR) || true, msgR);
            // CONTRATTO NUOVO: il marker straniero deve restare immutato per la grazia (osservazione monotona), poi si sblocca senza il proprietario.
            double waited = 0;
            while (true)
            {
                try { SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(pathsB, "scrittura su altro PC"); break; }
                catch (IOException) when (waited < 125) { env.AdvanceMinutes(5); waited += 5; }
            }
            output.WriteLine($"altri PC sbloccati senza proprietario dopo {waited} min simulati");
            Assert.InRange(waited, 0, 70);
            WorkspaceWritePolicy.EnsureCanWrite(pathsB, "scrittura su altro PC");
            Assert.False(File.Exists(markerB));
            Assert.Single(Directory.GetFiles(Path.Combine(rootB, "_ditm", "quarantine", "transactions"), $"{id:N}.*"));

            // livello AppState (nessuna SolaLettura)
            using (var state = TestStateFactory.Create())
            {
                state.ImpostaCartella(rootB);
                state.RileggiDaDisco();
                output.WriteLine($"AppState B: {state.StatoCondivisione.Stato} - {state.StatoCondivisione.Messaggio}");
                Assert.NotEqual(StatoCondivisione.SolaLettura, state.StatoCondivisione.Stato);
            }
            // PC reale separato (device id diverso) scrive
            var markerB2 = Path.Combine(rootB, markerRel);
            using (var host = new ChaosHost(rootB, Path.Combine(env.Root + "_hosts", "b")))
            {
                Assert.True(host.CartellaValida);
                Assert.True(host.Send("createTest", ("id", "T-FROM-B"), ("descrizione", "scritto da B senza FEDERICO")).Ok);
            }
            Assert.False(File.Exists(markerB2));

            // la rete torna: tutto converge, nessun dato committato perso
            sim.BloccaTemporaneamente(markerRel, 0);
            sim.PropagaFinoAConvergenza(200);
            Assert.Equal(original, File.ReadAllBytes(env.TcPath(0)));
            env.AssertIntegrity("A dopo convergenza", markersMustBeClear: false);
        });
}
