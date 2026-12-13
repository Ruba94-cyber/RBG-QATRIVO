using System.Diagnostics;
using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Servizio di salute dello storage su cartelle temporanee reali: radice rinominata/vuota, marker orfani v1/v2, upload fermi,
/// idempotenza, assenza di blocco del thread chiamante.</summary>
[Collection("SharedGuardStatics")]
public sealed class StorageHealthServiceTests : IDisposable
{
    private const string PcAltro = "pc-federico-simulato";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "TestLoom_Health_" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _local;
    private readonly DataPaths _paths;
    private readonly OneDriveSyncService _precedenteOd = OneDriveSync.Servizio;
    private readonly List<StorageHealthService> _servizi = new();

    public StorageHealthServiceTests()
    {
        _root = Path.Combine(_base, "shared");
        _local = Path.Combine(_base, "local");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_local);
        _paths = new DataPaths(_root);
        _paths.EnsureStructure();
        Dispose_Osservatore();
        // Ledger del PC altro visibile (ricevuta "AssenteCertificata" per le transazioni non registrate).
        WorkflowCommitLedgerService.Publish(_paths, new WorkflowTransactionCommitReceipt
        {
            Id = Guid.NewGuid(), StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow, DeviceId = PcAltro, Device = "FEDERICO",
            Description = "altra",
            Entries = [new WorkflowTransactionCommitEntry
            {
                RelativePath = WorkflowTransactionVisibilityService.NormalizeRelativePath(_root, _paths.NonConformitaFile("NC-ALTRA")),
                FinalSha256 = WorkflowTransactionVisibilityService.Hash(new byte[] { 1 }), LogicallyDeleted = false
            }]
        });
    }

    private static void Dispose_Osservatore() => SharedWorkflowTransactionGuard.Osservatore = new LockLeaseObservationTracker();

    public void Dispose()
    {
        foreach (var s in _servizi) s.Dispose();
        OneDriveSync.Servizio = _precedenteOd;
        OneDriveSyncGate.AzzeraTutto();
        Dispose_Osservatore();
        try { Directory.Delete(_base, recursive: true); } catch { }
    }

    private StorageHealthService Crea(Func<StorageHealthSource?>? source = null, StorageHealthOptions? o = null)
    {
        var s = new StorageHealthService(source ?? (() => new StorageHealthSource(_root)),
            o ?? new StorageHealthOptions { LocalBaseDirectory = _local, CatalogRefresh = TimeSpan.Zero, MissingKeySpacing = TimeSpan.Zero, MissingKeyRecheckDelay = TimeSpan.Zero });
        _servizi.Add(s);
        return s;
    }

    private void ScriviChiavi()
    {
        File.WriteAllText(_paths.VersionManifestFile, "{}");
        File.WriteAllText(WorkspaceIdentityService.SharedIdFile(_paths), JsonSerializer.Serialize(new { WorkspaceId = Guid.NewGuid() }));
        new MasterDataRepository<Operatore>(_paths.OperatoriFile).Save(new List<Operatore> { new() { Nome = "Admin", Ruolo = RuoloOperatore.Master } });
    }

    /// <summary>Contratto aggiornato (punto 10): l'assenza di un file chiave gia' visto e' "non verificabile" solo dopo
    /// <see cref="StorageHealthOptions.MissingKeyConfirmations"/> controlli consecutivi, non al primo File.Exists negativo.</summary>
    private static async Task<StorageHealthSnapshot> RunConfermato(StorageHealthService s, int volte = 3)
    {
        StorageHealthSnapshot snap = null!;
        for (var i = 0; i < volte; i++) snap = await s.RunAsync("test");
        return snap;
    }

    private string MarkerPath(Guid id) => Path.Combine(_root, "_ditm", "transactions", $"{id:N}.pending.json");

    private Guid ScriviMarker(bool v2, bool lease, bool scaduto = true)
    {
        var id = Guid.NewGuid();
        var m = new WorkflowTransactionMarker
        {
            Id = id, DeviceId = PcAltro, Device = "FEDERICO", Description = "salvataggio orfano", StartedUtc = DateTime.UtcNow.AddHours(-1),
            SchemaVersion = v2 ? 2 : 0, Phase = v2 ? "Active" : null, Entries = v2 ? new() : null,
            HeartbeatUtc = lease ? DateTime.UtcNow.AddMinutes(scaduto ? -30 : 0) : null, LeaseSeconds = lease ? 60 : null,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath(id))!);
        File.WriteAllBytes(MarkerPath(id), JsonSerializer.SerializeToUtf8Bytes(m, JsonIo.Options));
        return id;
    }

    // ------------------------------------------------------------------ radice

    [Fact]
    public async Task RadiceVuotaMaiVerificata_ENuovaInstallazione_NonAllarme()
    {
        var snap = await Crea().RunAsync("test");
        Assert.Equal(SharedRootCondition.Ok, snap.RootCondition);
        Assert.True(snap.RootLooksNew);
    }

    [Fact]
    public async Task RadiceCheEraPiena_ORaoraVuota_NonVerificabile_MaiNuovaInstallazione()
    {
        ScriviChiavi();
        var s = Crea();
        var prima = await s.RunAsync("test");
        Assert.Equal(SharedRootCondition.Ok, prima.RootCondition);
        Assert.False(prima.RootLooksNew);

        File.Delete(_paths.VersionManifestFile);
        File.Delete(WorkspaceIdentityService.SharedIdFile(_paths));
        File.Delete(_paths.OperatoriFile);

        var dopo = await RunConfermato(s);
        Assert.Equal(SharedRootCondition.NotVerifiable, dopo.RootCondition);
        Assert.False(dopo.RootLooksNew);
        Assert.Equal(OperationalState.Critical, dopo.State.State);
        Assert.Equal(OperationalReason.RootNotVerifiable, dopo.State.Reason);
        Assert.Contains("non verificabile", dopo.RootDetail);
    }

    [Fact]
    public async Task RadiceCheEraPiena_ChiaviMancanti_NonVerificabile()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("test");
        File.Delete(WorkspaceIdentityService.SharedIdFile(_paths));
        var dopo = await RunConfermato(s);
        Assert.Equal(SharedRootCondition.NotVerifiable, dopo.RootCondition);
        Assert.Contains("workspace-id.json", dopo.RootDetail);
    }

    [Fact]
    public async Task IdentitaDiversa_NonVerificabile()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("test");
        File.WriteAllText(WorkspaceIdentityService.SharedIdFile(_paths), JsonSerializer.Serialize(new { WorkspaceId = Guid.NewGuid() }));
        Assert.Equal(SharedRootCondition.NotVerifiable, (await s.RunAsync("test")).RootCondition);
    }

    [Fact]
    public async Task RadiceRinominata_Irraggiungibile_LavoroLocaleConsentito()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("test");
        var rinominata = _root + "_old";
        Directory.Move(_root, rinominata);

        var snap = await s.RunAsync("test");

        Assert.Equal(SharedRootCondition.Unreachable, snap.RootCondition);
        Assert.Equal(OperationalState.OfflineWorking, snap.State.State);
        Assert.True(snap.State.LocalWorkAllowed);
        Directory.Move(rinominata, _root);
    }

    // ------------------------------------------------------------------ marker

    [Fact]
    public async Task MarkerOrfanoV2_Dimostrabile_AutoRisolto_InQuarantenaConEvidenza_Idempotente()
    {
        ScriviChiavi();
        // CONTRATTO NUOVO (hotfix): AbortedProven non si risolve alla prima osservazione; il marker deve restare immutato per GraziaConProva (3 min, monotono).
        var clock = new TestMonotonicClock(); SharedWorkflowTransactionGuard.Osservatore = clock.CreateTracker();
        var id = ScriviMarker(v2: true, lease: true);
        var s = Crea();

        await s.RunAsync("osserva"); Assert.True(File.Exists(MarkerPath(id)), "non risolto alla prima osservazione");
        clock.Advance(TimeSpan.FromMinutes(4));
        var snap = await s.RunAsync("test");

        Assert.False(File.Exists(MarkerPath(id)));
        Assert.Equal(1, snap.ResolvedThisRun);
        Assert.Equal(1, snap.QuarantinedTransactions);
        Assert.Empty(snap.Markers);
        Assert.Equal(0, snap.TransactionsInRecovery);
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "_ditm", "quarantine", "transactions"), $"{id:N}.*"));

        var ancora = await s.RunAsync("test");   // idempotente
        Assert.Equal(0, ancora.ResolvedThisRun);
        Assert.Equal(1, ancora.QuarantinedTransactions);
    }

    [Fact]
    public async Task MarkerOrfanoV1_SenzaLease_RestaBloccante_ESegnalato_NonRiparato()
    {
        ScriviChiavi();
        var id = ScriviMarker(v2: false, lease: false);
        var snap = await Crea().RunAsync("test");

        Assert.True(File.Exists(MarkerPath(id)));            // mai cancellato senza prova
        Assert.Equal(1, snap.TransactionsInRecovery);
        Assert.False(snap.MarkersConsistent);
        Assert.Equal(OperationalState.Recovering, snap.State.State);
        Assert.Equal(OperationalReason.TransactionRecovering, snap.State.Reason);
        Assert.Contains(snap.Markers, m => m.Device == "FEDERICO" && m.Expired);
    }

    [Fact]
    public async Task MarkerVivoDiAltroPc_NonCambiaStato_ENonViene_Toccato()
    {
        ScriviChiavi();
        var id = ScriviMarker(v2: true, lease: true, scaduto: false);
        var snap = await Crea().RunAsync("test");

        Assert.True(File.Exists(MarkerPath(id)));
        Assert.Equal(1, snap.TransactionsInProgressElsewhere);
        Assert.Equal(0, snap.TransactionsInRecovery);
    }

    [Fact]
    public async Task NessunaRiparazioneInVisualizzatoreLocale()
    {
        ScriviChiavi();
        var id = ScriviMarker(v2: true, lease: true);
        WorkspaceReadOnlyService.SetEnabled(_root, true);
        try
        {
            Assert.True(WorkspaceReadOnlyService.IsEnabled(_root));
            var snap = await Crea().RunAsync("test");
            Assert.True(File.Exists(MarkerPath(id)));
            Assert.Equal(0, snap.ResolvedThisRun);
        }
        finally { WorkspaceReadOnlyService.SetEnabled(_root, false); }
    }

    [Fact]
    public async Task AnteprimaRiparazioni_SolaLettura_ElencaCioCheVerrebbeMessoInQuarantena()
    {
        var orfano = ScriviMarker(v2: true, lease: true);
        var legacy = ScriviMarker(v2: false, lease: false);
        var items = await Crea().PreviewRepairsAsync();

        Assert.Equal(2, items.Count);
        Assert.True(items.Single(i => i.MarkerId == orfano).WouldQuarantine);
        Assert.False(items.Single(i => i.MarkerId == legacy).WouldQuarantine);
        Assert.True(File.Exists(MarkerPath(orfano)));   // l'anteprima non modifica nulla
        Assert.True(File.Exists(MarkerPath(legacy)));
    }

    [Fact]
    public async Task Riconciliazione_RisolveGliOrfani()
    {
        // CONTRATTO NUOVO (hotfix): AbortedProven non si risolve alla prima osservazione; il marker deve restare immutato per GraziaConProva (3 min, monotono).
        var clock = new TestMonotonicClock(); SharedWorkflowTransactionGuard.Osservatore = clock.CreateTracker();
        var id = ScriviMarker(v2: true, lease: true);
        var s = Crea();
        await s.RunAsync("osserva"); Assert.True(File.Exists(MarkerPath(id)), "non risolto alla prima osservazione");
        clock.Advance(TimeSpan.FromMinutes(4));
        var r = await s.ReconcileAsync();
        Assert.False(File.Exists(MarkerPath(id)));
        Assert.Contains(s.Log, l => l.Kind == "riconciliazione-manuale");
        Assert.True(r.MarkersAfter == 0);
    }

    // ------------------------------------------------------------------ upload / bozze / journal

    [Fact]
    public async Task UploadFermo_SyncPending_SincronizzazioneNonVerificata_ConAvviso()
    {
        ScriviChiavi();
        var store = new PendenteStoreInMemoria
        {
            Valore = new OneDrivePendente { RegistratoIlUtc = DateTime.UtcNow.AddHours(-2), NumeroFile = 4, Percorsi = ["testcases/a.json"] }
        };
        OneDriveSync.Servizio = new OneDriveSyncService(new FinoOneDriveAccesso { DentroOneDrive = true }, store);

        var snap = await Crea().RunAsync("test");

        Assert.True(snap.OneDriveManaged);
        Assert.Equal(4, snap.PendingUploads);
        Assert.Equal(OperationalState.SyncPending, snap.State.State);
        Assert.Equal(SyncEvidence.NotVerified, snap.State.Sync);
        Assert.Contains(snap.Warnings, w => w.Contains("fermo da oltre 30 minuti"));
    }

    [Fact]
    public async Task OneDriveGestito_MaCodaNonMisurata_NonDichiaraMaiSincronizzato()
    {
        ScriviChiavi();
        OneDriveSync.Servizio = new OneDriveSyncService(new FinoOneDriveAccesso { DentroOneDrive = true }, new PendenteStoreInMemoria());
        OneDriveSync.ImpostaMonitorPerTest(null, null);

        var snap = await Crea().RunAsync("test");

        Assert.Equal(SyncEvidence.NotVerified, snap.State.Sync);
        Assert.Contains("non verificata", StorageHealthText.Sync(snap.State.Sync));
    }

    [Fact]
    public void CodaDelJournal_UltimaRigaTroncata_Rilevata()
    {
        var f = Path.Combine(_base, "current.ndjson");
        File.WriteAllText(f, "{\"a\":1}\n{\"b\":2}\n");
        Assert.True(StorageHealthService.UltimaRigaValida(f)!.Ok);
        File.WriteAllText(f, "{\"a\":1}\n{\"b\":");
        Assert.False(StorageHealthService.UltimaRigaValida(f)!.Ok);
        Assert.Null(StorageHealthService.UltimaRigaValida(Path.Combine(_base, "assente.ndjson")));
    }

    [Fact]
    public async Task JournalTroncato_SegnalatoSoloDopoConfermaConsecutiva_NonRiparato()
    {
        ScriviChiavi();
        var dir = Path.Combine(_root, "_ditm", "journal", "pc-x");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "current.ndjson");
        File.WriteAllText(file, "{\"a\":1}\n{\"b\":");
        var prima = File.ReadAllBytes(file);
        var s = Crea();

        var uno = await s.RunAsync("periodico");
        Assert.False(uno.JournalTailDamaged);
        var due = await s.RunAsync("periodico");
        Assert.True(due.JournalTailDamaged);
        Assert.Equal(OperationalState.Recovering, due.State.State);
        Assert.Equal(prima, File.ReadAllBytes(file));   // non riparato
    }

    // ------------------------------------------------------------------ thread UI / robustezza

    [Fact]
    public async Task RunAsync_NonBloccaIlChiamante_AnchePerUnControlloLento()
    {
        ScriviChiavi();
        var s = Crea();
        s.PauseInsideCheckForTest = () => Thread.Sleep(600);

        var sw = Stopwatch.StartNew();
        var task = s.RunAsync("test");
        var chiamata = sw.ElapsedMilliseconds;
        s.NotifyCriticalOperation();
        s.NotifyIoError(new IOException("x"));
        var dopoNotifiche = sw.ElapsedMilliseconds;

        Assert.True(chiamata < 100, $"RunAsync ha bloccato il chiamante per {chiamata} ms");
        Assert.True(dopoNotifiche < 150, $"Le notifiche hanno bloccato il chiamante per {dopoNotifiche} ms");
        Assert.False(task.IsCompleted);
        await task;
    }

    [Fact]
    public void RunAsync_DaThreadConSynchronizationContext_NonBloccaEIlRisultatoNonDeadlocka()
    {
        ScriviChiavi();
        var s = Crea();
        s.PauseInsideCheckForTest = () => Thread.Sleep(400);
        long ms = -1;
        var t = new Thread(() =>
        {
            // Simula il thread UI: un contesto di sincronizzazione che serializza i post su questo thread.
            var ctx = new SingleThreadContext();
            SynchronizationContext.SetSynchronizationContext(ctx);
            var sw = Stopwatch.StartNew();
            _ = s.RunAsync("test");
            ms = sw.ElapsedMilliseconds;
        });
        t.Start();
        Assert.True(t.Join(5000));
        Assert.InRange(ms, 0, 100);
    }

    private sealed class SingleThreadContext : SynchronizationContext { }

    [Fact]
    public async Task ControlloOltreIlTetto_ProduceStatoPrudente_SenzaBloccare()
    {
        var s = Crea(o: new StorageHealthOptions { LocalBaseDirectory = _local, CheckTimeout = TimeSpan.FromMilliseconds(150) });
        s.PauseInsideCheckForTest = () => Thread.Sleep(1500);
        var snap = await s.RunAsync("test");
        Assert.Equal(SharedRootCondition.Slow, snap.RootCondition);
        Assert.Equal(OperationalState.Recovering, snap.State.State);
    }

    // ------------------------------------------------------------------ revisione avversariale: punto 10 (chiavi chiave) e punto 9 (single-flight)

    [Fact]
    public async Task Punto10_PrimaAssenzaDiUnaChiaveVista_NonECriticaNeBloccaIlLavoroLocale()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("test");
        File.Delete(WorkspaceIdentityService.SharedIdFile(_paths));    // sostituzione transitoria di OneDrive: il file sta per tornare

        var primo = await s.RunAsync("test");

        // Prima del fix: NotVerifiable -> Critical -> LocalWorkAllowed=false al primo File.Exists negativo.
        Assert.NotEqual(SharedRootCondition.NotVerifiable, primo.RootCondition);
        Assert.NotEqual(OperationalState.Critical, primo.State.State);
        Assert.True(primo.State.LocalWorkAllowed);
        Assert.Contains("workspace-id.json", primo.RootDetail);
    }

    [Fact]
    public async Task Punto10_LaChiaveTornaDuranteLeConferme_AzzeraIlContatore_MaiCritical()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("test");
        var idFile = WorkspaceIdentityService.SharedIdFile(_paths);
        var contenuto = File.ReadAllText(idFile);

        File.Delete(idFile);
        await s.RunAsync("test"); await s.RunAsync("test");               // 2 conferme su 3
        File.WriteAllText(idFile, contenuto);                              // il client di sync consegna il file
        var tornata = await s.RunAsync("test");
        File.Delete(idFile);
        await s.RunAsync("test"); var dopoRicomparsa = await s.RunAsync("test");   // il contatore riparte da zero

        Assert.Equal(SharedRootCondition.Ok, tornata.RootCondition);
        Assert.NotEqual(SharedRootCondition.NotVerifiable, dopoRicomparsa.RootCondition);
        Assert.True(dopoRicomparsa.State.LocalWorkAllowed);
    }

    [Fact]
    public async Task Punto10_LeConfermeSonoDistanziate_UnaRaffica_NonBasta()
    {
        ScriviChiavi();
        var adesso = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var s = new StorageHealthService(() => new StorageHealthSource(_root),
            new StorageHealthOptions { LocalBaseDirectory = _local, MissingKeySpacing = TimeSpan.FromSeconds(20), MissingKeyRecheckDelay = TimeSpan.Zero }, () => adesso);
        _servizi.Add(s);
        await s.RunAsync("test");
        File.Delete(WorkspaceIdentityService.SharedIdFile(_paths));

        for (var i = 0; i < 5; i++) await s.RunAsync("raffica");          // 5 controlli nello stesso istante = 1 sola conferma
        Assert.NotEqual(SharedRootCondition.NotVerifiable, s.Latest.RootCondition);

        adesso = adesso.AddSeconds(25); await s.RunAsync("periodico");     // 2a conferma a distanza
        adesso = adesso.AddSeconds(25); var terza = await s.RunAsync("periodico");
        Assert.Equal(SharedRootCondition.NotVerifiable, terza.RootCondition);
        Assert.False(terza.State.LocalWorkAllowed);
    }

    [Fact]
    public async Task Punto10_AccettaNuovaBaseline_SoloMaster_ConAudit_ERimuoveLaChiaveDallaMemoria()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("test");
        File.Delete(WorkspaceIdentityService.SharedIdFile(_paths));      // rimozione legittima (es. riorganizzazione voluta dal Master)
        var bloccata = await RunConfermato(s);
        Assert.Equal(SharedRootCondition.NotVerifiable, bloccata.RootCondition);
        var audit = new List<(string Azione, string Target, string Dettagli)>();

        var rifiutata = await s.AcceptNewBaselineAsync("Mario", () => false, (a, t, d) => audit.Add((a, t, d)));
        Assert.False(rifiutata.Accepted);
        Assert.Empty(audit);
        Assert.Equal(SharedRootCondition.NotVerifiable, (await s.RunAsync("test")).RootCondition);   // senza Master nulla cambia

        var accettata = await s.AcceptNewBaselineAsync("Mario", () => true, (a, t, d) => audit.Add((a, t, d)));
        Assert.True(accettata.Accepted);
        Assert.Contains("workspace-id.json", accettata.RemovedKeys);
        var (azione, _, dettagli) = Assert.Single(audit);
        Assert.Equal("AccettaNuovaBaselineStorage", azione);
        Assert.Contains("workspace-id.json", dettagli);

        var dopo = await s.RunAsync("test");
        Assert.Equal(SharedRootCondition.Ok, dopo.RootCondition);
        Assert.True(dopo.State.LocalWorkAllowed);
        // la memoria e' persistente: anche un nuovo servizio (riavvio) non la considera piu' una chiave attesa
        var riavviato = Crea();
        Assert.Equal(SharedRootCondition.Ok, (await riavviato.RunAsync("test")).RootCondition);
    }

    [Fact]
    public async Task Punto10_AccettaNuovaBaseline_ConCartellaVerificata_NonFaNulla()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("test");

        var r = await s.AcceptNewBaselineAsync("Mario", () => true);

        Assert.False(r.Accepted);
    }

    [Fact]
    public async Task Punto9_UnControlloOltreIlTetto_NonFaImpilareUnSecondCollect()
    {
        var s = Crea(o: new StorageHealthOptions { LocalBaseDirectory = _local, CheckTimeout = TimeSpan.FromMilliseconds(100) });
        var avvii = 0;
        using var sblocca = new ManualResetEventSlim(false);
        s.PauseInsideCheckForTest = () => { Interlocked.Increment(ref avvii); sblocca.Wait(TimeSpan.FromSeconds(30)); };

        var a = await s.RunAsync("periodico");     // scade il tetto: share "appesa"
        var b = await s.RunAsync("periodico");     // 30 s dopo: prima del fix partiva un secondo Collect
        var c = await s.RunAsync("errore-io");

        Assert.Equal(SharedRootCondition.Slow, a.RootCondition);
        Assert.Equal(SharedRootCondition.Slow, b.RootCondition);
        Assert.Equal(SharedRootCondition.Slow, c.RootCondition);
        Assert.Equal(1, Volatile.Read(ref avvii));
        sblocca.Set();
        await Task.Delay(300);                      // il Collect appeso finisce
        s.PauseInsideCheckForTest = null;
        var d = await s.RunAsync("dopo");
        Assert.NotEqual(SharedRootCondition.Slow, d.RootCondition);
        Assert.Equal(1, Volatile.Read(ref avvii));  // il pause hook e' stato tolto: nessun altro blocco, nuovo Collect regolare
    }

    [Fact]
    public async Task Punto9_CollectNonSiSovrappongono_MaiDueContemporaneamente()
    {
        var s = Crea(o: new StorageHealthOptions { LocalBaseDirectory = _local, CheckTimeout = TimeSpan.FromMilliseconds(50) });
        var contemporanei = 0; var massimo = 0;
        s.PauseInsideCheckForTest = () =>
        {
            var n = Interlocked.Increment(ref contemporanei);
            lock (this) massimo = Math.Max(massimo, n);
            Thread.Sleep(200);
            Interlocked.Decrement(ref contemporanei);
        };

        for (var i = 0; i < 6; i++) { await s.RunAsync("periodico"); await Task.Delay(30); }
        await Task.Delay(500);

        Assert.Equal(1, massimo);
    }

    [Fact]
    public async Task Costo_TipicoSottoSogliaGenerosa_ESingleFlight()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("riscaldamento");
        var snap = await s.RunAsync("misura");
        Assert.True(snap.Duration < TimeSpan.FromSeconds(1), $"controllo troppo lento: {snap.Duration.TotalMilliseconds} ms");
    }

    [Fact]
    public async Task ErroreDiSalvataggio_ForzaUnRicontrollo_EStatoRecovering_FinoAlSalvataggioRiuscito()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("test");
        s.NotifyIoError(new IOException("disco"));
        var snap = await s.RunAsync("dopo-errore");
        Assert.True(snap.RecentIoError);
        Assert.Equal(OperationalState.Recovering, snap.State.State);
        s.NotifySaveSucceeded();
        Assert.False((await s.RunAsync("dopo-salvataggio")).RecentIoError);
    }

    [Fact]
    public async Task SenzaWorkspaceAperto_NessunaVerificaEStatoNonVerificato()
    {
        var snap = await Crea(() => null).RunAsync("test");
        Assert.Equal(OperationalReason.NotChecked, snap.State.Reason);
        Assert.Equal(OperationalState.Recovering, snap.State.State);
    }

    [Fact]
    public async Task ChangedEvent_EsceConLaFotografia()
    {
        ScriviChiavi();
        var s = Crea();
        var tcs = new TaskCompletionSource<StorageHealthSnapshot>();
        s.Changed += x => tcs.TrySetResult(x);
        await s.RunAsync("test");
        Assert.Same(s.Latest, await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
