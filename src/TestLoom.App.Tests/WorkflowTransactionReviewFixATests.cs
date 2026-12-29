using System.Text;
using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// Revisione avversariale dell'hotfix storage (fix A): test di caratterizzazione per ogni difetto trovato.
/// Numerazione = numero del punto della revisione (1, 2, 3, 4, 5, 6, 17). Tutto su disco locale con il ChaosEnv.
/// </summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class WorkflowTransactionReviewFixATests : IDisposable
{
    private static string Hash(byte[] b) => WorkflowTransactionVisibilityService.Hash(b);

    public void Dispose()
    {
        // Seam statici del guard: sempre ai valori di produzione, qualunque sia l'esito del test.
        SharedWorkflowTransactionGuard.ProvaSincronizzazione = SharedWorkflowTransactionGuard.ProvaSincronizzazionePredefinita;
        SharedWorkflowTransactionGuard.MarkerMaxAge = TimeSpan.FromMinutes(15);
        SharedWorkflowTransactionGuard.GraziaMarkerIllegibile = TimeSpan.FromMinutes(10);
        SharedWorkflowTransactionGuard.MtimeRecenteMinimo = TimeSpan.FromMinutes(2);
        WorkflowTransactionService.MarkerWriteTestHook = null;
    }

    private static WorkflowTransactionMarker MarkerGrezzo(Guid id, string deviceId, DateTime startedUtc, DateTime heartbeatUtc, int entries = 0) => new()
    {
        Id = id, DeviceId = deviceId, Device = "ALTRO-PC", MachineName = "ALTRO-PC", Description = "salvataggio",
        StartedUtc = startedUtc, HeartbeatUtc = heartbeatUtc, LeaseSeconds = 180, SchemaVersion = 2, Phase = "Active",
        Entries = new List<WorkflowTransactionMarkerEntry>()
    };

    // ------------------------------------------------------------------------------------------------------------------
    // 1 (ALTA) Rollback non conclusivo: il battito deve fermarsi; limite assoluto di età del marker.
    // ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Fix1_RollbackWithUnknownLedger_StopsTheHeartbeatTimer()
    {
        using var env = new ChaosEnv(101, 1);
        var timerPrima = WorkflowTransactionService.TimerBattitoAttivi;
        // Ledger del device leggibile (una ricevuta precedente), poi bloccato: la pubblicazione fallisce e l'esito e' Sconosciuto.
        WorkflowCommitLedgerService.Publish(env.Paths, new WorkflowTransactionCommitReceipt
        {
            Id = Guid.NewGuid(), StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow, DeviceId = DeviceIdentityService.GetOrCreate(), Device = "t",
            Description = "precedente",
            Entries = [new WorkflowTransactionCommitEntry
            {
                RelativePath = WorkflowTransactionVisibilityService.NormalizeRelativePath(env.Root, env.Paths.NonConformitaFile("NC-X")),
                FinalSha256 = Hash(new byte[] { 1 })
            }]
        });
        var ledgerFile = Directory.EnumerateFiles(Path.Combine(env.Root, "_ditm", "transactions", "committed"), "current.ndjson", SearchOption.AllDirectories).Single();

        using (new FileStream(ledgerFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Throws<WorkflowVerificaPendenteException>(() =>
            {
                using var tx = WorkflowTransactionService.Begin(env.Paths, "rollback-sconosciuto");
                WorkflowTransactionService.ProtectFile(env.TcPath(0));
                Assert.Equal(timerPrima + 1, WorkflowTransactionService.TimerBattitoAttivi);   // marker pubblicato: il battito gira
                JsonIo.WriteAtomic(env.TcPath(0), new TestCase { Uid = Guid.NewGuid(), Id = ChaosEnv.TcId(0), Componente = "ECM", Descrizione = "x", RevisioneDati = 2 });
                tx.Commit();
            });
        }
        // Uscita non conclusiva (esito Sconosciuto): senza il fix il timer restava vivo per sempre e il marker non scadeva mai.
        Assert.Equal(timerPrima, WorkflowTransactionService.TimerBattitoAttivi);
    }

    [Fact]
    public void Fix1_RollbackWithManifestPersistFailure_StopsTheHeartbeatTimer()
    {
        using var env = new ChaosEnv(102, 1);
        var timerPrima = WorkflowTransactionService.TimerBattitoAttivi;
        var tx = WorkflowTransactionService.Begin(env.Paths, "persist-fallito");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        Assert.Equal(timerPrima + 1, WorkflowTransactionService.TimerBattitoAttivi);

        // Il manifest locale non e' piu' scrivibile (disco pieno / antivirus): PersistManifest del rollback lancia.
        var manifest = Directory.EnumerateFiles(env.LocalTxDir, "manifest.json", SearchOption.AllDirectories).Single();
        File.SetAttributes(manifest, FileAttributes.ReadOnly);
        try { Assert.ThrowsAny<Exception>(() => tx.Dispose()); }
        finally { File.SetAttributes(manifest, FileAttributes.Normal); }

        Assert.Equal(timerPrima, WorkflowTransactionService.TimerBattitoAttivi);
    }

    [Fact]
    public void Fix1_MarkerOlderThanTheAbsoluteLimit_IsNotLive_EvenWithAFreshHeartbeat()
    {
        using var env = new ChaosEnv(103, 1);
        env.SeedForeignLedger();
        var id = Guid.NewGuid();
        // Proprietario "altrove" con battito FRESCO ma avviato 20 minuti fa: un battito che non si ferma mai non deve congelare nessuno.
        env.WriteMarker(MarkerGrezzo(id, ChaosEnv.Foreign, DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow));
        Assert.False(env.ReadBlocks(out var msg), "la lettura non deve essere bloccata da un marker oltre il limite assoluto: " + msg);

        // Controllo: lo stesso marker, avviato da 2 minuti con battito fresco, e' vivo e blocca la lettura (finestra di commit).
        var vivo = Guid.NewGuid();
        env.WriteMarker(MarkerGrezzo(vivo, ChaosEnv.Foreign, DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow));
        File.Delete(env.MarkerPath(id));
        Assert.True(env.ReadBlocks(out _));
    }

    [Fact]
    public void Fix1_AbsoluteLimit_DoesNotApplyToALiveLocalTransaction()
    {
        using var env = new ChaosEnv(104, 1);
        using var tx = WorkflowTransactionService.Begin(env.Paths, "lunga-ma-viva");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        var id = env.CurrentMarkerId();
        var marker = env.ReadMarker(id);
        marker.StartedUtc = DateTime.UtcNow.AddMinutes(-40);
        marker.HeartbeatUtc = DateTime.UtcNow;
        env.WriteMarker(marker);

        // Proprietario locale ancora attivo in questo processo (_attive): il marker resta vivo e la recovery non lo tocca.
        var ex = Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureRecoveryMarkerNotLive(env.Paths, id, marker.DeviceId));
        Assert.Contains("ancora attivo", ex.Message);

        // Lo stesso marker attribuito a un altro dispositivo (non in _attive qui) e' oltre il limite: non e' piu' vivo.
        marker.DeviceId = ChaosEnv.Foreign;
        env.WriteMarker(marker);
        SharedWorkflowTransactionGuard.EnsureRecoveryMarkerNotLive(env.Paths, id, ChaosEnv.Foreign);
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 2 (ALTA) Un battito non ricrea il marker cancellato da un altro PC; commit rifiutato; hash rifatti prima del ledger.
    // ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Fix2_MarkerDeletedByAnotherPc_IsNeverRecreated_AndTheCommitIsRefused()
    {
        using var env = new ChaosEnv(201, 1);
        var tcPrima = File.ReadAllBytes(env.TcPath(0));
        var ncPrima = File.ReadAllBytes(env.NcPath(0));
        var tx = WorkflowTransactionService.Begin(env.Paths, "marker-cancellato");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        var id = env.CurrentMarkerId();
        JsonIo.WriteAtomic(env.TcPath(0), new TestCase { Uid = env.ReadTc(0)!.Uid, Id = ChaosEnv.TcId(0), Componente = "ECM", Descrizione = "nuovo", RevisioneDati = 2 });

        File.Delete(env.MarkerPath(id));   // un altro PC (ripristino D4 / chiusura di un marker scaduto) ha chiuso il marker

        // La Capture successiva aggiorna il marker (nuove prove): prima del fix lo ricreava, rendendo vano il controllo File.Exists del Commit.
        Assert.Throws<WorkspaceRootChangedException>(() => WorkflowTransactionService.ProtectFile(env.NcPath(0)));
        Assert.False(File.Exists(env.MarkerPath(id)), "il marker cancellato da un altro PC non deve essere ricreato");

        Assert.Throws<WorkspaceRootChangedException>(() => tx.Commit());
        tx.Dispose();   // rollback sicuro: Test e NC tornano alla before-image

        Assert.Equal(tcPrima, File.ReadAllBytes(env.TcPath(0)));
        Assert.Equal(ncPrima, File.ReadAllBytes(env.NcPath(0)));
        Assert.False(File.Exists(env.MarkerPath(id)));
        Assert.Equal(EsitoRicevutaCommit.AssenteCertificata,
            WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, DeviceIdentityService.GetOrCreate(), id, out _));
    }

    [Fact]
    public void Fix2_HeartbeatAfterTheMarkerWasDeleted_DoesNotRecreateIt_AndStopsTheTimer()
    {
        using var env = new ChaosEnv(202, 1);
        var timerPrima = WorkflowTransactionService.TimerBattitoAttivi;
        using var tx = WorkflowTransactionService.Begin(env.Paths, "battito-in-ritardo");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        var id = env.CurrentMarkerId();
        File.Delete(env.MarkerPath(id));

        tx.EseguiBattitoPeriodico();   // lo stesso percorso del timer

        Assert.False(File.Exists(env.MarkerPath(id)));
        Assert.True(tx.MarkerPerso);
        Assert.Equal(timerPrima, WorkflowTransactionService.TimerBattitoAttivi);
        Assert.Throws<WorkspaceRootChangedException>(() => tx.Commit());
    }

    [Fact]
    public void Fix2_FileRestoredByAnotherPc_CommitIsRefused_BeforeThePublicationOfTheReceipt()
    {
        using var env = new ChaosEnv(203, 1);
        var tcPrima = File.ReadAllBytes(env.TcPath(0));
        var ncPrima = File.ReadAllBytes(env.NcPath(0));
        var tx = WorkflowTransactionService.Begin(env.Paths, "file-ripristinato");
        var id = Guid.Empty;
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        id = env.CurrentMarkerId();
        JsonIo.WriteAtomic(env.TcPath(0), new TestCase { Uid = env.ReadTc(0)!.Uid, Id = ChaosEnv.TcId(0), Componente = "ECM", Descrizione = "nuovo", RevisioneDati = 2 });
        WorkflowTransactionService.ProtectFile(env.NcPath(0));
        JsonIo.WriteAtomic(env.NcPath(0), new NonConformita { Uid = env.ReadNc(0)!.Uid, Id = ChaosEnv.NcId(0), Descrizione = "nuovo", RevisioneDati = 2 });

        File.WriteAllBytes(env.TcPath(0), tcPrima);   // un altro PC ha ripristinato il Test (il marker e' ancora li')

        Assert.Throws<IOException>(() => tx.Commit());
        tx.Dispose();
        Assert.Equal(tcPrima, File.ReadAllBytes(env.TcPath(0)));
        Assert.Equal(ncPrima, File.ReadAllBytes(env.NcPath(0)));
        Assert.Equal(EsitoRicevutaCommit.AssenteCertificata,
            WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, DeviceIdentityService.GetOrCreate(), id, out _));
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 3 (ALTA) Marker illeggibile / senza Id: la lettura non e' mai bloccata; la scrittura lo mette in quarantena con evidenza.
    // ------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("zero")]
    [InlineData("troncato")]
    [InlineData("idVuoto")]
    [InlineData("idNullo")]
    public void Fix3_UnreadableOrIdlessMarker_NeverBlocksReads_AndIsQuarantinedWithEvidenceForWrites(string kind)
    {
        using var env = new ChaosEnv(300, 1);
        Directory.CreateDirectory(env.MarkersDir);
        var file = Path.Combine(env.MarkersDir, $"{Guid.NewGuid():N}.pending.json");
        byte[] contenuto = kind switch
        {
            "zero" => [],
            "troncato" => Encoding.UTF8.GetBytes("{\"Id\":\"3f2c"),
            "idVuoto" => Encoding.UTF8.GetBytes("{\"Id\":\"00000000-0000-0000-0000-000000000000\",\"DeviceId\":\"x\"}"),
            _ => Encoding.UTF8.GetBytes("{\"DeviceId\":\"x\"}"),
        };
        File.WriteAllBytes(file, contenuto);

        Assert.False(env.ReadBlocks(out var msg), "la lettura non deve mai essere bloccata da un marker illeggibile/senza Id: " + msg);

        Assert.False(SharedWorkflowTransactionGuard.CanWriteConsistently(env.Paths, out _), "il permesso di scrittura resta fail-closed (senza effetti collaterali)");
        Assert.True(File.Exists(file));
        Assert.True(env.GuardBlocks(out _), "la scrittura resta fail-closed finche' non c'e' evidenza");
        env.AdvanceMinutes(5);
        Assert.True(env.GuardBlocks(out _), "5 minuti non bastano (osservazione monotona)");
        Assert.True(File.Exists(file));

        env.AdvanceMinutes(7);   // oltre la grazia di 10 minuti, marker immutato
        Assert.False(env.GuardBlocks(out var dopo), dopo);

        Assert.False(File.Exists(file));
        var evidenza = Directory.GetFiles(Path.Combine(env.Root, "_ditm", "quarantine", "transactions"), "unreadable-*.json").Single();
        using var doc = JsonDocument.Parse(File.ReadAllBytes(evidenza));
        Assert.Equal("UnreadableMarker", doc.RootElement.GetProperty("Outcome").GetString());
        Assert.Equal(contenuto.Length, doc.RootElement.GetProperty("RawLength").GetInt32());
        Assert.Equal(contenuto, Convert.FromBase64String(doc.RootElement.GetProperty("RawBase64").GetString()!));
    }

    [Fact]
    public void Fix3_UnreadableMarkerRewrittenDuringTheObservation_RestartsTheWindow_AndIsNeverDeleted()
    {
        using var env = new ChaosEnv(301, 1);
        Directory.CreateDirectory(env.MarkersDir);
        var file = Path.Combine(env.MarkersDir, $"{Guid.NewGuid():N}.pending.json");
        File.WriteAllBytes(file, []);
        Assert.True(env.GuardBlocks(out _));
        env.AdvanceMinutes(8);
        File.WriteAllBytes(file, Encoding.UTF8.GetBytes("{\"Id\":\"3f2c"));   // consegna parziale ancora in corso: cambia lunghezza
        Assert.True(env.GuardBlocks(out _));
        env.AdvanceMinutes(8);                                               // 16 min dal primo avvistamento, ma solo 8 dall'ultima modifica
        Assert.True(env.GuardBlocks(out _));
        Assert.True(File.Exists(file));
        Assert.False(Directory.Exists(Path.Combine(env.Root, "_ditm", "quarantine", "transactions")) &&
                     Directory.GetFiles(Path.Combine(env.Root, "_ditm", "quarantine", "transactions")).Length > 0);
    }

    [Fact]
    public void Fix3_ReadablePathIsUnchanged_ALiveMarkerStillBlocksReads()
    {
        using var env = new ChaosEnv(302, 1);
        Directory.CreateDirectory(env.MarkersDir);
        env.WriteMarker(MarkerGrezzo(Guid.NewGuid(), ChaosEnv.Foreign, DateTime.UtcNow.AddSeconds(-5), DateTime.UtcNow));
        Assert.True(env.ReadBlocks(out _));
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 4 (MEDIA) Snapshot + firma del marker nella stessa sezione critica di Capture/Record*.
    // ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Fix4_HeartbeatSnapshotAndConcurrentCapture_NeverLeavesAMarkerOlderThanItsProofSignature()
    {
        using var env = new ChaosEnv(401, 1);
        using var tx = WorkflowTransactionService.Begin(env.Paths, "corsa-marker");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        var id = env.CurrentMarkerId();

        var dentro = new ManualResetEventSlim();
        var armato = true;
        WorkflowTransactionService.MarkerWriteTestHook = () =>
        {
            if (!armato) return;
            armato = false;
            dentro.Set();
            Thread.Sleep(600);   // il battito ha gia' costruito il marker con 1 entry e sta per scriverlo
        };

        var battito = new Thread(() => tx.EseguiBattitoPeriodico());
        battito.Start();
        Assert.True(dentro.Wait(5000));

        WorkflowTransactionService.ProtectFile(env.NcPath(0));   // Capture della 2a entry mentre il battito tiene il suo snapshot
        battito.Join();

        // Il marker pubblicato deve contenere ENTRAMBE le entry: il battito con N entry non puo' aver sovrascritto N+1 dichiarandolo aggiornato.
        Assert.Equal(2, env.ReadMarker(id).Entries!.Count);
    }

    [Fact]
    public void Fix4_ConcurrentHeartbeatsWhileCapturingManyFiles_NoExceptionAndTheFinalMarkerListsEveryEntry()
    {
        using var env = new ChaosEnv(402, 1);
        using var tx = WorkflowTransactionService.Begin(env.Paths, "stress-marker");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        var id = env.CurrentMarkerId();
        var errori = new List<Exception>();
        var stop = false;
        var battito = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                try { tx.EseguiBattitoPeriodico(); }
                catch (Exception ex) { lock (errori) errori.Add(ex); }
            }
        });
        battito.Start();

        const int n = 30;
        for (var i = 0; i < n; i++)
        {
            var p = env.Paths.NonConformitaFile($"NC-FIXA4-{i:D3}");
            JsonIo.WriteAtomic(p, new NonConformita { Uid = Guid.NewGuid(), Id = $"NC-FIXA4-{i:D3}", RevisioneDati = 1 });
            WorkflowTransactionService.ProtectFile(p);
        }
        Volatile.Write(ref stop, true);
        battito.Join();

        Assert.Empty(errori);
        tx.EseguiBattitoPeriodico();
        Assert.Equal(n + 1, env.ReadMarker(id).Entries!.Count);
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 5 (MEDIA) Conflitti di rollback uniformi e classificazione su TUTTI gli errori.
    // ------------------------------------------------------------------------------------------------------------------

    private static string LocalTx(ChaosEnv env) => Directory.GetDirectories(env.LocalTxDir, "tx-*").Single();

    private static WorkflowTransactionManifest ReadManifest(string txDir) =>
        JsonSerializer.Deserialize<WorkflowTransactionManifest>(File.ReadAllBytes(Path.Combine(txDir, "manifest.json")), JsonIo.Options)!;

    private static void WriteManifest(string txDir, WorkflowTransactionManifest m) =>
        File.WriteAllBytes(Path.Combine(txDir, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(m, JsonIo.Options));

    private static byte[] Altrui => Encoding.UTF8.GetBytes("{ \"lavoro\": \"di un altro PC\" }");

    [Fact]
    public void Fix5_PendingIntentWithForeignContent_IsAConflict_ThePcIsNotBlockedForever()
    {
        using var env = new ChaosEnv(501, 1);
        var id = ChaosCrashTests.Fabricate(env, "afterWrite2");
        var tx = LocalTx(env);
        var m = ReadManifest(tx);
        m.Entries[0].MutationCompleted = false;      // intenzione registrata ma non confermata
        m.Entries[0].IntendedSha256 = Hash(Encoding.UTF8.GetBytes("atteso-da-noi"));
        m.Entries[0].FinalSha256 = null;
        WriteManifest(tx, m);
        File.WriteAllBytes(env.TcPath(0), Altrui);   // contenuto non riconducibile alla transazione
        env.AdvanceMinutes(10);

        WorkflowTransactionService.RecoverPending(env.Paths);   // prima del fix: InvalidDataException a vita

        Assert.Equal(Altrui, File.ReadAllBytes(env.TcPath(0)));
        Assert.Empty(Directory.GetDirectories(env.LocalTxDir, "tx-*"));
        Assert.True(Directory.GetDirectories(Path.Combine(env.LocalTxDir, "quarantine")).Length == 1);
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    [Fact]
    public void Fix5_PendingIntentWithMissingFileAndNoDelete_IsAConflict()
    {
        using var env = new ChaosEnv(502, 1);
        var id = ChaosCrashTests.Fabricate(env, "afterWrite2");
        var tx = LocalTx(env);
        var m = ReadManifest(tx);
        m.Entries[0].MutationCompleted = false;
        m.Entries[0].IntendedSha256 = Hash(Encoding.UTF8.GetBytes("atteso-da-noi"));
        m.Entries[0].FinalSha256 = null;
        WriteManifest(tx, m);
        File.Delete(env.TcPath(0));                  // sparito dopo l'intenzione, senza che fosse una delete nostra
        env.AdvanceMinutes(10);

        WorkflowTransactionService.RecoverPending(env.Paths);

        Assert.Empty(Directory.GetDirectories(env.LocalTxDir, "tx-*"));
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    [Fact]
    public void Fix5_LegacyManifestAmbiguity_IsAConflict_NotAPlainIoError()
    {
        using var env = new ChaosEnv(503, 1);
        var id = ChaosCrashTests.Fabricate(env, "afterWrite2");
        var tx = LocalTx(env);
        var m = ReadManifest(tx);
        m.MutationTrackingVersion = 0;               // manifest v0
        foreach (var e in m.Entries) { e.FinalSha256 = null; e.MutationCompleted = false; }
        WriteManifest(tx, m);
        File.WriteAllBytes(env.TcPath(0), Altrui);   // ne' before-image ne' output: ambiguo
        env.AdvanceMinutes(10);

        WorkflowTransactionService.RecoverPending(env.Paths);

        Assert.Equal(Altrui, File.ReadAllBytes(env.TcPath(0)));
        Assert.Empty(Directory.GetDirectories(env.LocalTxDir, "tx-*"));
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    [Theory, InlineData(true), InlineData(false)] // false = ordine dei marker fino alla 7.9.5
    public void Fix5_MixedErrors_ConflictFirstThenRealIoError_IsNotQuarantined_AndKeepsTheRecoveryArea(bool ultimoProtetto)
    {
        using var env = new ChaosEnv(504, 1) { ProteggiUltimoFile = ultimoProtetto };
        ChaosCrashTests.Fabricate(env, "afterWrite2");
        var tx = LocalTx(env);
        // Il rollback scorre le entry al contrario: la entry 1 e' la PRIMA a fallire, con un conflitto (altro PC); poi la entry 0
        // fallisce per un errore non di conflitto (before-image sparita). Prima del fix si classificava solo il primo errore -> quarantena e
        // before-image della entry 0 perse. Entry 1 = Test se la NC e' dichiarata in anticipo, altrimenti NC.
        var primoFallito = ultimoProtetto ? env.TcPath(0) : env.NcPath(0);
        File.WriteAllBytes(primoFallito, Altrui);
        File.Delete(Path.Combine(tx, "before-0000.bin"));
        env.AdvanceMinutes(10);

        var ex = Assert.Throws<InvalidDataException>(() => WorkflowTransactionService.RecoverPending(env.Paths));

        Assert.IsNotType<WorkflowRollbackConflictException>(ex.InnerException!.InnerException);
        Assert.Single(Directory.GetDirectories(env.LocalTxDir, "tx-*"));           // area di recovery conservata, nessuna quarantena
        Assert.Equal(Altrui, File.ReadAllBytes(primoFallito));
    }

    [Fact]
    public void Fix5_AllErrorsAreConflicts_IsQuarantined()
    {
        using var env = new ChaosEnv(505, 1);
        var id = ChaosCrashTests.Fabricate(env, "afterWrite2");
        File.WriteAllBytes(env.NcPath(0), Altrui);
        File.WriteAllBytes(env.TcPath(0), Altrui);
        env.AdvanceMinutes(10);

        WorkflowTransactionService.RecoverPending(env.Paths);

        Assert.Empty(Directory.GetDirectories(env.LocalTxDir, "tx-*"));
        Assert.Equal(Altrui, File.ReadAllBytes(env.TcPath(0)));
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 6 (MEDIA) Ripristino D4: prova di sincronizzazione fresca, riverifica per file, rinuncia su mtime recente.
    // ------------------------------------------------------------------------------------------------------------------

    private static (Guid Id, byte[] TcBefore, byte[] NcBefore) TornPair(ChaosEnv env, string phase = "afterCapture2")
    {
        env.SeedForeignLedger();
        var tcBefore = File.ReadAllBytes(env.TcPath(0)); var ncBefore = File.ReadAllBytes(env.NcPath(0));
        var id = ChaosCrashTests.Fabricate(env, phase);
        env.MakeOwnerForeign(id, 30);
        return (id, tcBefore, ncBefore);
    }

    [Fact]
    public void Fix6_StaleLocalViewOfOneDrive_NoRestore_UntilAFreshSyncProofExists()
    {
        using var env = new ChaosEnv(601, 1);
        var (id, tcBefore, ncBefore) = TornPair(env);
        var tcTorn = File.ReadAllBytes(env.TcPath(0));
        string? motivo = "handshake non riuscito";
        SharedWorkflowTransactionGuard.ProvaSincronizzazione = (p, m) => motivo;

        Assert.True(env.GuardBlocks(out _));           // primo avvistamento: inizia l'osservazione monotona
        env.AdvanceMinutes(125);                       // ben oltre ogni grazia
        Assert.True(env.GuardBlocks(out var msg));
        Assert.Contains("rinviato", msg);
        Assert.Equal(tcTorn, File.ReadAllBytes(env.TcPath(0)));   // nessun file toccato
        Assert.True(File.Exists(env.MarkerPath(id)));              // marker NON messo in quarantena
        env.AdvanceMinutes(125);
        Assert.True(env.GuardBlocks(out _));
        Assert.Equal(tcTorn, File.ReadAllBytes(env.TcPath(0)));

        motivo = null;                                  // la sincronizzazione e' provata fresca
        env.DriveGuardUntilClear(10);
        Assert.Equal(tcBefore, File.ReadAllBytes(env.TcPath(0)));
        Assert.Equal(ncBefore, File.ReadAllBytes(env.NcPath(0)));
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    [Fact]
    public void Fix6_RecentlyTouchedFile_IsNeverReplaced_TheRestoreWaits()
    {
        using var env = new ChaosEnv(602, 1);
        var (id, tcBefore, _) = TornPair(env);
        var tcTorn = File.ReadAllBytes(env.TcPath(0));
        Assert.True(env.GuardBlocks(out _));
        env.AdvanceMinutes(125);
        // Il Test e' stato appena sincronizzato/aperto da un altro PC: mtime di 30 secondi fa (sull'orologio del guard). Contenuto identico.
        File.SetLastWriteTimeUtc(env.TcPath(0), SharedWorkflowTransactionGuard.OraUtc().AddSeconds(-30));

        Assert.True(env.GuardBlocks(out var msg));
        Assert.Equal(tcTorn, File.ReadAllBytes(env.TcPath(0)));
        Assert.True(File.Exists(env.MarkerPath(id)));

        env.AdvanceMinutes(3);                          // ora il file e' fermo da oltre 2 minuti
        env.DriveGuardUntilClear(10);
        Assert.Equal(tcBefore, File.ReadAllBytes(env.TcPath(0)));
    }

    [Fact]
    public void Fix6_RecentlyTouchedMarker_TheRestoreWaits()
    {
        using var env = new ChaosEnv(603, 1);
        var (id, tcBefore, _) = TornPair(env);
        var tcTorn = File.ReadAllBytes(env.TcPath(0));
        Assert.True(env.GuardBlocks(out _));
        env.AdvanceMinutes(125);
        File.SetLastWriteTimeUtc(env.MarkerPath(id), SharedWorkflowTransactionGuard.OraUtc().AddSeconds(-30));

        Assert.True(env.GuardBlocks(out _));
        Assert.Equal(tcTorn, File.ReadAllBytes(env.TcPath(0)));
        Assert.True(File.Exists(env.MarkerPath(id)));
    }

    [Theory, InlineData(true), InlineData(false)] // false = ordine dei marker fino alla 7.9.5
    public void Fix6_EveryMutationRechecksTheLedgerAndMarker_NotOnlyTheFirstOne(bool ultimoProtetto)
    {
        using var env = new ChaosEnv(604, 1) { ProteggiUltimoFile = ultimoProtetto };
        var (id, tcBefore, ncBefore) = TornPair(env, "afterWrite2");   // entrambi i file allo stato finale: due ripristini
        // Ordine inverso delle entry: con la NC dichiarata in anticipo il primo ripristinato e' il Test.
        var (primo, primoPrima, secondo) = ultimoProtetto ? (env.TcPath(0), tcBefore, env.NcPath(0)) : (env.NcPath(0), ncBefore, env.TcPath(0));
        var secondoTorn = File.ReadAllBytes(secondo);
        var marker = env.ReadMarker(id);

        var chiamate = 0;
        // Valido prima della prima mutazione, poi il ledger/marker cambiano (es. il proprietario torna e pubblica la ricevuta).
        var r = ForeignTransactionResolver.TryRestoreBeforeImages(env.Paths, marker, () => ++chiamate < 2);

        Assert.False(r.Restored);
        Assert.True(r.Attempted);                       // la prima entry (ordine inverso) e' stata ripristinata
        Assert.True(r.Deferred);                        // poi si interrompe senza proseguire e senza quarantena
        Assert.Equal(2, chiamate);
        Assert.Equal(primoPrima, File.ReadAllBytes(primo));
        Assert.Equal(secondoTorn, File.ReadAllBytes(secondo));
    }

    [Fact]
    public void Fix6_ValidatorFailingBeforeTheFirstMutation_IsDeferredNotQuarantined()
    {
        using var env = new ChaosEnv(605, 1);
        var (id, _, _) = TornPair(env, "afterWrite2");
        var tcTorn = File.ReadAllBytes(env.TcPath(0));
        var r = ForeignTransactionResolver.TryRestoreBeforeImages(env.Paths, env.ReadMarker(id), () => false);
        Assert.False(r.Restored);
        Assert.False(r.Attempted);
        Assert.True(r.Deferred);
        Assert.Equal(tcTorn, File.ReadAllBytes(env.TcPath(0)));
    }

    [Fact]
    public void Fix6_HandshakeProof_RequiresARecentConfirmedReport()
    {
        try
        {
            var conferma = new HandshakeReport(StatoHandshake.Confermata, 5, []);
            var adesso = DateTime.UtcNow;
            SyncHandshake.ImpostaReportPerTest(conferma, adesso.AddMinutes(-1));
            Assert.True(SyncHandshake.ProvaRecente(TimeSpan.FromMinutes(5), () => adesso));
            Assert.False(SyncHandshake.ProvaRecente(TimeSpan.FromSeconds(30), () => adesso));       // troppo vecchio
            SyncHandshake.ImpostaReportPerTest(new HandshakeReport(StatoHandshake.InAttesa, 5, []), adesso);
            Assert.False(SyncHandshake.ProvaRecente(TimeSpan.FromMinutes(5), () => adesso));        // non confermato
            SyncHandshake.ImpostaReportPerTest(new HandshakeReport(StatoHandshake.NessunaPostazione, 5, []), adesso);
            Assert.False(SyncHandshake.ProvaRecente(TimeSpan.FromMinutes(5), () => adesso));        // nessuna postazione: nessuna prova
            SyncHandshake.ImpostaReportPerTest(null, null);
            Assert.False(SyncHandshake.ProvaRecente(TimeSpan.FromMinutes(5), () => adesso));
        }
        finally { SyncHandshake.ImpostaReportPerTest(null, null); }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 17 (BASSA) Stato misto non ripristinabile: l'evidenza e la nota dicono che serve il Master; niente radice fantasma.
    // ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Fix17_BeforeImageAbove192KB_IsFlaggedOmittedInTheMarker()
    {
        using var env = new ChaosEnv(1701, 1);
        // Test molto grande: la sua before-image non entra nel marker (limite 192 KB).
        JsonIo.WriteAtomic(env.TcPath(0), new TestCase { Uid = env.ReadTc(0)!.Uid, Id = ChaosEnv.TcId(0), Componente = "ECM", Descrizione = new string('x', 220_000), RevisioneDati = 1 });
        env.AdoptPair(0);
        var id = ChaosCrashTests.Fabricate(env, "afterWrite2");
        var marker = env.ReadMarker(id);

        var grande = Assert.Single(marker.Entries!, e => e.BeforeImageOmitted == true);
        Assert.Contains("T-CH-000", grande.RelativePath, StringComparison.OrdinalIgnoreCase);
        Assert.Null(grande.BeforeImageBase64);
        Assert.All(marker.Entries!.Where(e => e != grande), e => Assert.Null(e.BeforeImageOmitted));
    }

    [Fact]
    public void Fix17_MixedStateWithoutRestore_QuarantineAndIncidentNoticeSayMasterIsNeeded()
    {
        using var env = new ChaosEnv(1702, 1);
        var (id, _, _) = TornPair(env);
        var marker = env.ReadMarker(id);
        foreach (var e in marker.Entries!) { e.BeforeImageBase64 = null; e.BeforeImageOmitted = true; }
        env.WriteMarker(marker);
        var torn = File.ReadAllBytes(env.TcPath(0));

        env.DriveGuardUntilClear(125);

        Assert.Equal(torn, File.ReadAllBytes(env.TcPath(0)));    // lo stato misto resta (non ripristinabile) ...
        var evidenza = Path.Combine(env.Root, "_ditm", "quarantine", "transactions", $"{id:N}.json");
        using (var doc = JsonDocument.Parse(File.ReadAllBytes(evidenza)))
        {
            Assert.True(doc.RootElement.GetProperty("RequiresMaster").GetBoolean());   // ... ma e' documentato nell'evidenza
            Assert.Contains("Master", doc.RootElement.GetProperty("Detail").GetString());
            Assert.NotEmpty(doc.RootElement.GetProperty("PathsWithoutBeforeImage").EnumerateArray());
        }
        var nota = JsonSerializer.Deserialize<IncidentNoticeFile>(
            File.ReadAllBytes(Path.Combine(env.Root, "_ditm", "incident-notices", ChaosEnv.Foreign, $"{id:N}.json")), JsonIo.Options)!;
        Assert.True(nota.RequiresMaster);
        Assert.Contains("ContactMaster", nota.RecommendedSteps);
        Assert.Contains("DoNotShutDown", nota.RecommendedSteps);
        Assert.Contains("Master", nota.Detail);
    }

    [Fact]
    public void Fix17_RestorableMixedState_DoesNotRequireTheMaster()
    {
        using var env = new ChaosEnv(1703, 1);
        var (id, _, _) = TornPair(env);
        env.DriveGuardUntilClear(125);
        var nota = Path.Combine(env.Root, "_ditm", "incident-notices", ChaosEnv.Foreign, $"{id:N}.json");
        if (File.Exists(nota))
            Assert.False(JsonSerializer.Deserialize<IncidentNoticeFile>(File.ReadAllBytes(nota), JsonIo.Options)!.RequiresMaster);
    }

    [Fact]
    public void Fix17_QuarantineAndUnreadableQuarantine_NeverRecreateAVanishedSharedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "TestLoom_FixA17_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var paths = new DataPaths(root);
        paths.EnsureStructure();
        WorkspaceRootGuard.Register(root);
        var markerDir = Path.Combine(root, "_ditm", "transactions");
        Directory.CreateDirectory(markerDir);
        var file = Path.Combine(markerDir, $"{Guid.NewGuid():N}.pending.json");
        File.WriteAllBytes(file, []);
        var impronta = ForeignTransactionResolver.ImprontaFile(file);
        var marker = MarkerGrezzo(Guid.NewGuid(), "pc-x", DateTime.UtcNow, DateTime.UtcNow);

        Directory.Delete(root, recursive: true);   // cartella condivisa rinominata/spostata a meta' lavoro

        ForeignTransactionResolver.QuarantineUnreadableMarker(paths, file, impronta, "test");   // marker gia' sparito con la radice: nessun lavoro da fare
        Assert.False(ForeignTransactionResolver.Quarantine(paths, file, marker,
            new ForeignTransactionResolution(ForeignTransactionOutcome.AbortedProven, "x", []), "test"));
        Assert.False(Directory.Exists(root), "la radice condivisa sparita non va ricreata dalla quarantena");
    }
}
