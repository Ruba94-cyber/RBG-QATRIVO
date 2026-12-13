using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// P1 OneDrive: avvio con idratazione limitata ai file di controllo, rivalutazione automatica del blocco con backoff,
/// "offline" solo informativo, coda di caricamento mai bloccante. Fake IOneDriveAccesso/IOneDrivePendenteStore + file system reale.
/// </summary>
[Collection("OneDriveStatico")]
public sealed class OneDriveAvvioResilienzaTests : IDisposable
{
    private readonly string _radice = Path.Combine(Path.GetTempPath(), "TestLoom_OdRes_" + Guid.NewGuid().ToString("N"));
    private readonly FinoOneDriveAccesso _od = new();
    private readonly PendenteStoreInMemoria _store = new();
    private readonly OneDriveSyncService _precedente = OneDriveSync.Servizio;
    private DateTime _ora = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
    private DateTime _oraRiprova = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    public OneDriveAvvioResilienzaTests()
    {
        Directory.CreateDirectory(_radice);
        OneDriveSyncGate.AzzeraTutto();
        OneDriveSync.ImpostaMonitorPerTest(null, null);
        OneDriveSync.OraUtcRiprova = () => _oraRiprova;
    }

    public void Dispose()
    {
        OneDriveSyncGate.AzzeraTutto();
        OneDriveSync.ImpostaMonitorPerTest(null, null);
        OneDriveSync.Servizio = _precedente;
        OneDriveSync.OraUtcRiprova = () => DateTime.UtcNow;
        FileProblemToleranceTracker.AttributiOverrideForTests = null;
        FileProblemToleranceTracker.NowUtcOverrideForTests = null;
        try { Directory.Delete(_radice, true); } catch (IOException) { }
    }

    private string P(string relativo) => Path.Combine(_radice, relativo);

    private OneDriveSyncService Servizio() =>
        new(_od, _store, null, attesa: (t, ct) => { ct.ThrowIfCancellationRequested(); _ora += t; return Task.CompletedTask; }, oraUtc: () => _ora);

    private OneDriveMonitorContinuo Monitor() => new(_od, new OneDriveMonitorOptions(), () => _ora);

    // ------------------------------------------------------------------ (1) classificazione file di controllo

    [Theory]
    [InlineData("version-manifest.json", true)]
    [InlineData("accesso-config.json", true)]
    [InlineData("operatori.json", true)]
    [InlineData("ticketing-config.json", true)]
    [InlineData(@"_ditm\workspace-id.json", true)]
    [InlineData(@"_ditm\master-v2\manifest.json", true)]
    [InlineData(@"_ditm\master-v2\ready.json", true)]
    [InlineData(@"_ditm\master-v2\journal\PC1\current.ndjson", true)]
    [InlineData(@"_ditm\master-v2\journal\PC1\seg-000001.ndjson", true)]
    [InlineData(@"_ditm\master-v2\journal\PC1\checkpoint\manifest.json", true)]
    [InlineData(@"_ditm\transactions\abc.pending.json", true)]
    [InlineData(@"_ditm\transactions\committed\PC1\abc.committed.json", true)]
    [InlineData(@"_ditm\master-v2\conflitti-risolti\x\y.json", false)]
    [InlineData(@"testcases\BCM\testcase_1.json", false)]
    [InlineData(@"_ditm\record-journal\PC1\current.ndjson", false)]
    [InlineData(@"segnalazioni\segnalazione_1.json", false)]
    [InlineData(@"allegati\test\a\foto.png", false)]
    public void EDiControllo_ClassificaIFile(string relativo, bool atteso) =>
        Assert.Equal(atteso, OneDriveSyncService.EDiControllo(_radice, P(relativo)));

    [Fact]
    public async Task Avvio_22022FileSoloOnline_SoloIlControlloELaBarriera_NonBloccaENonVaInTimeout()
    {
        _od.File.Add(new FileCloud(P("version-manifest.json"), StatoFileCloud.SoloOnline, 10));
        _od.File.Add(new FileCloud(P(@"_ditm\master-v2\ready.json"), StatoFileCloud.SoloOnline, 10));
        _od.File.Add(new FileCloud(P(@"_ditm\transactions\committed\PC1\a.committed.json"), StatoFileCloud.SoloOnline, 10));
        for (var i = 0; i < 22019; i++)
            _od.File.Add(new FileCloud(P($@"testcases\BCM\t{i}.json"), StatoFileCloud.SoloOnline, 10));
        var s = Servizio();
        OneDriveSync.Servizio = s;
        var inizio = _ora;

        var r = await OneDriveSync.VerificaEApplicaAsync(_radice, null);

        Assert.Equal(EsitoSyncOneDrive.SincronizzazioneInCorso, r.Esito);
        Assert.True(r.Sicuro);
        Assert.False(OneDriveSyncGate.Attivo(_radice)); // mai read-only per il bulk
        Assert.True(_ora - inizio < TimeSpan.FromSeconds(10)); // ben sotto TimeoutAvvio (45 s)
        lock (_od.Scaricati)
        {
            Assert.Contains(P("version-manifest.json"), _od.Scaricati);
            Assert.Contains(P(@"_ditm\master-v2\ready.json"), _od.Scaricati);
        }
        await s.AttendiBulk();
        Assert.Equal(22022, _od.Scaricati.Count);
        Assert.Equal(0, s.BulkRimanenti(_radice));
        Assert.False(OneDriveSyncGate.Attivo(_radice));
    }

    [Fact]
    public async Task Avvio_StatoBulkInCorso_ESurfacedComeNonBloccante()
    {
        var gate = new ManualResetEventSlim(false);
        _od.File.Add(new FileCloud(P("version-manifest.json"), StatoFileCloud.SoloOnline, 10));
        for (var i = 0; i < 5; i++) _od.File.Add(new FileCloud(P($@"testcases\t{i}.json"), StatoFileCloud.SoloOnline, 10));
        var bloccante = new BulkBloccatoAccesso(_od, gate);
        var s = new OneDriveSyncService(bloccante, _store, null, (t, ct) => Task.CompletedTask, () => _ora);
        OneDriveSync.Servizio = s;

        var r = await OneDriveSync.VerificaEApplicaAsync(_radice, null);

        Assert.Equal(EsitoSyncOneDrive.SincronizzazioneInCorso, r.Esito);
        Assert.Equal(5, s.BulkRimanenti(_radice));
        Assert.False(string.IsNullOrEmpty(OneDriveSync.TestoStatoInformativo(_radice)));
        Assert.False(OneDriveSyncGate.Attivo(_radice));
        Assert.True(WorkspaceWritePolicy.CanWrite(new DataPaths(_radice)) || OneDriveSyncGate.Esito(_radice) == null);
        gate.Set();
        await s.AttendiBulk();
        Assert.Equal(0, s.BulkRimanenti(_radice));
        Assert.Equal("", OneDriveSync.TestoStatoInformativo(_radice));
    }

    [Fact]
    public async Task Avvio_BulkCheNonSiScarica_NonDiventaMaiBlocco()
    {
        _od.File.Add(new FileCloud(P("version-manifest.json"), StatoFileCloud.SoloOnline, 10));
        _od.File.Add(new FileCloud(P(@"testcases\t1.json"), StatoFileCloud.SoloOnline, 10));
        _od.ScaricaFalliscePer = p => p.Contains("testcases");
        var s = Servizio();
        OneDriveSync.Servizio = s;

        var r = await OneDriveSync.VerificaEApplicaAsync(_radice, null);
        await s.AttendiBulk();

        Assert.Equal(EsitoSyncOneDrive.SincronizzazioneInCorso, r.Esito);
        Assert.False(OneDriveSyncGate.Attivo(_radice));
        Assert.Equal(0, s.BulkRimanenti(_radice));
    }

    [Fact]
    public async Task Avvio_FileDiControlloNonScaricabili_Timeout_ENonSiAvviaIlBulk()
    {
        _od.File.Add(new FileCloud(P("version-manifest.json"), StatoFileCloud.SoloOnline, 10));
        _od.File.Add(new FileCloud(P(@"testcases\t1.json"), StatoFileCloud.SoloOnline, 10));
        _od.ScaricaFalliscePer = p => p.EndsWith("version-manifest.json");
        var s = Servizio();

        var r = await s.VerificaEForzaAvvioAsync(_radice);

        Assert.Equal(EsitoSyncOneDrive.Timeout, r.Esito);
        Assert.Equal(1, r.DaScaricare);
        Assert.Equal(0, s.BulkRimanenti(_radice));
    }

    [Fact]
    public void PlaceholderNonIdratato_NonLeggibile_NonEntraTraIFileConProblemi()
    {
        var file = P("requisiti.json");
        File.WriteAllText(file, "{ rotto");
        var ora = DateTime.UtcNow;
        FileProblemToleranceTracker.NowUtcOverrideForTests = () => ora;
        var tracker = new FileProblemToleranceTracker();
        var problema = new FileConProblemi { Percorso = file, Errore = "non leggibile" };

        // File regolare illeggibile: dopo soglia (2 tentativi e 2 minuti) e' un problema reale.
        tracker.AggiornaCompleto(new[] { problema });
        ora += TimeSpan.FromMinutes(3);
        Assert.Single(tracker.AggiornaCompleto(new[] { problema }));

        // Stesso file ma segnaposto cloud non idratato (RECALL_ON_DATA_ACCESS): sincronizzazione in corso, non corruzione.
        FileProblemToleranceTracker.AttributiOverrideForTests = _ => (FileAttributes)0x00400000;
        var t2 = new FileProblemToleranceTracker();
        t2.AggiornaCompleto(new[] { problema });
        ora += TimeSpan.FromMinutes(3);
        Assert.Empty(t2.AggiornaCompleto(new[] { problema }));
        Assert.Empty(t2.PercorsiTracciati());
    }

    // ------------------------------------------------------------------ (2) rivalutazione automatica con backoff

    private async Task BloccaPerTimeoutAsync()
    {
        _od.ScaricaFallisce = true;
        _od.File.Add(new FileCloud(P("version-manifest.json"), StatoFileCloud.SoloOnline, 10));
        OneDriveSync.Servizio = Servizio();
        OneDriveSync.ImpostaMonitorPerTest(Monitor(), _radice);
        var r = await OneDriveSync.VerificaEApplicaAsync(_radice, null);
        Assert.Equal(EsitoSyncOneDrive.Timeout, r.Esito);
        Assert.True(OneDriveSyncGate.Attivo(_radice));
    }

    [Fact]
    public async Task BloccoDiAvvio_SiSciogliDaSoloConBackoffEsponenziale()
    {
        await BloccaPerTimeoutAsync();

        Assert.False(OneDriveSync.ControlloContinuo(_radice));            // primo giro: programma il tentativo a +15 s
        _oraRiprova += TimeSpan.FromSeconds(14);
        Assert.False(OneDriveSync.ControlloContinuo(_radice));            // non ancora dovuto: nessuna verifica
        Assert.Equal(0, OneDriveSync.TentativiAutomatici);

        _oraRiprova += TimeSpan.FromSeconds(1);                           // 15 s: primo tentativo, fallisce
        Assert.False(OneDriveSync.ControlloContinuo(_radice));
        Assert.Equal(1, OneDriveSync.TentativiAutomatici);
        Assert.True(OneDriveSyncGate.Attivo(_radice));

        _oraRiprova += TimeSpan.FromSeconds(29);                          // prossimo a +30 s
        OneDriveSync.ControlloContinuo(_radice);
        Assert.Equal(1, OneDriveSync.TentativiAutomatici);
        _oraRiprova += TimeSpan.FromSeconds(1);
        OneDriveSync.ControlloContinuo(_radice);
        Assert.Equal(2, OneDriveSync.TentativiAutomatici);

        // Condizioni rientrate: al prossimo tentativo (+60 s) il blocco cade da solo, senza "Riprova".
        _od.ScaricaFallisce = false;
        _oraRiprova += TimeSpan.FromSeconds(60);
        Assert.True(OneDriveSync.ControlloContinuo(_radice));
        Assert.False(OneDriveSyncGate.Attivo(_radice));
    }

    [Fact]
    public async Task BloccoDiAvvio_BackoffHaTettoACinqueMinuti()
    {
        await BloccaPerTimeoutAsync();
        OneDriveSync.ControlloContinuo(_radice); // programma
        var attese = new[] { 15, 30, 60, 120, 300, 300, 300 };
        for (var i = 0; i < attese.Length; i++)
        {
            _oraRiprova += TimeSpan.FromSeconds(attese[i] - 1);
            OneDriveSync.ControlloContinuo(_radice);
            Assert.Equal(i, OneDriveSync.TentativiAutomatici);            // un secondo prima: non dovuto
            _oraRiprova += TimeSpan.FromSeconds(1);
            OneDriveSync.ControlloContinuo(_radice);
            Assert.Equal(i + 1, OneDriveSync.TentativiAutomatici);
        }
    }

    [Fact]
    public async Task BloccoDiAvvio_ClientNonAttivoPoiTorna_RiprovaAutomaticaLoSciogliee_PulsanteManualeFunzionaAncora()
    {
        _od.Client = false;
        _od.ClientAvviabile = false;
        OneDrive_ImpostaServizio();
        var r = await OneDriveSync.VerificaEApplicaAsync(_radice, null);
        Assert.Equal(EsitoSyncOneDrive.ClientNonAttivo, r.Esito);
        Assert.True(OneDriveSyncGate.Attivo(_radice));

        // Riprova manuale ancora operativa (stessa API del pulsante): ancora senza client, resta bloccato.
        r = await OneDriveSync.VerificaEApplicaAsync(_radice, null);
        Assert.True(OneDriveSyncGate.Attivo(_radice));

        _od.Client = true;
        OneDriveSync.ControlloContinuo(_radice);
        _oraRiprova += TimeSpan.FromSeconds(15);
        Assert.True(OneDriveSync.ControlloContinuo(_radice));
        Assert.False(OneDriveSyncGate.Attivo(_radice));

        // E il pulsante manuale su un blocco nuovo sblocca comunque.
        OneDriveSyncGate.Blocca(_radice, "x");
        await OneDriveSync.VerificaEApplicaAsync(_radice, null);
        Assert.False(OneDriveSyncGate.Attivo(_radice));
    }

    private void OneDrive_ImpostaServizio()
    {
        OneDriveSync.Servizio = Servizio();
        OneDriveSync.ImpostaMonitorPerTest(Monitor(), _radice);
    }

    // ------------------------------------------------------------------ (3) offline informativo

    [Fact]
    public void Monitor_SondaInternetNegativa_ConClienteERadiceScrivibile_EDegradatoInformativoNonBlocca()
    {
        OneDrive_ImpostaServizio();
        _od.Internet = false;
        Assert.False(OneDriveSync.ControlloContinuo(_radice));
        _ora += TimeSpan.FromMinutes(10);
        Assert.False(OneDriveSync.ControlloContinuo(_radice));
        Assert.False(OneDriveSyncGate.Attivo(_radice));
        Assert.True(Monitor().Controlla(_radice).Sicuro);
        var m = Monitor();
        m.Controlla(_radice);
        _ora += TimeSpan.FromMinutes(2);
        var r = m.Controlla(_radice);
        Assert.True(r.OfflineInformativo);
        Assert.True(r.Sicuro);
        Assert.False(string.IsNullOrEmpty(OneDriveSync.TestoStatoInformativo(_radice)));
    }

    [Fact]
    public void Monitor_ClientAssente_RestaIlSoloVeroBloccoDiRete()
    {
        OneDrive_ImpostaServizio();
        _od.Client = false;
        _od.ClientAvviabile = false;
        _od.Internet = false;
        OneDriveSync.ControlloContinuo(_radice);
        _ora += TimeSpan.FromSeconds(61);
        Assert.True(OneDriveSync.ControlloContinuo(_radice));
        Assert.True(OneDriveSyncGate.Attivo(_radice));
    }

    // ------------------------------------------------------------------ (4) coda di caricamento: mai bloccante

    private void AggiungiInCoda(int n)
    {
        for (var i = 0; i < n; i++) _od.File.Add(new FileCloud(P($@"testcases\q{i}.json"), StatoFileCloud.InAttesaCaricamento, 10));
    }

    [Fact]
    public void CodaDiCaricamentoFermaPerOre_NonBloccaMai_AvvisoSoloOltre30Minuti()
    {
        OneDrive_ImpostaServizio();
        AggiungiInCoda(25);

        Assert.False(OneDriveSync.ControlloContinuo(_radice));
        Assert.Equal(25, OneDriveSync.ModificheInCoda);
        _ora += TimeSpan.FromMinutes(20);
        Assert.False(OneDriveSync.ControlloContinuo(_radice));
        Assert.False(OneDriveSync.AvvisoCodaFerma);                       // 20 min: ancora nessun avviso
        _ora += TimeSpan.FromMinutes(11);
        Assert.False(OneDriveSync.ControlloContinuo(_radice));
        Assert.True(OneDriveSync.AvvisoCodaFerma);                        // >30 min: avviso
        _ora += TimeSpan.FromHours(5);
        Assert.False(OneDriveSync.ControlloContinuo(_radice));
        Assert.False(OneDriveSyncGate.Attivo(_radice));                   // mai un blocco
        Assert.True(WorkspaceWritePolicy.CanWrite(new DataPaths(_radice)) || !OneDriveSyncGate.Attivo(_radice));
        Assert.Contains("25", OneDriveSync.TestoStatoInformativo(_radice));
    }

    [Fact]
    public void BloccoDelMonitor_SiSciogliAncheConCodaDiCaricamentoFerma()
    {
        OneDrive_ImpostaServizio();
        AggiungiInCoda(3);
        _od.Client = false;
        OneDriveSync.ControlloContinuo(_radice);
        _ora += TimeSpan.FromMinutes(11);
        Assert.True(OneDriveSync.ControlloContinuo(_radice));
        Assert.True(OneDriveSyncGate.Attivo(_radice));

        _od.Client = true; // torna il client, la coda e' ancora ferma da >10 min: non deve restare read-only per questo
        Assert.True(OneDriveSync.ControlloContinuo(_radice));
        Assert.False(OneDriveSyncGate.Attivo(_radice));
    }

    [Fact]
    public async Task FilePendenti0x80020_SuFileSystemReale_NonBloccanoMaiLAvvio()
    {
        // ARCHIVE|PINNED (0x80020) senza reparse/offline: non e' un segnaposto, conta solo come "in coda" diagnostica.
        var file = P(@"testcases\x.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{}");
        File.SetAttributes(file, (FileAttributes)0x80020);
        var reale = new OneDriveAccessoWindows();
        var scan = reale.Scansiona(_radice, new[] { @"testcases\x.json" }, CancellationToken.None);
        Assert.Contains(scan.DaAllineare, f => f.Percorso == file && f.Stato == StatoFileCloud.InAttesaCaricamento);

        var ibrido = new AccessoConScansioneReale(_od, reale);
        var s = new OneDriveSyncService(ibrido, _store, null, (t, ct) => Task.CompletedTask, () => _ora);
        OneDriveSync.Servizio = s;
        var r = await OneDriveSync.VerificaEApplicaAsync(_radice, null);

        Assert.Equal(EsitoSyncOneDrive.CaricamentoInCorso, r.Esito);
        Assert.True(r.Sicuro);
        Assert.False(OneDriveSyncGate.Attivo(_radice));
        Assert.Contains("1", OneDriveSync.TestoStatoInformativo(_radice));
        File.SetAttributes(file, FileAttributes.Normal);
    }

    // ------------------------------------------------------------------ helper

    private sealed class BulkBloccatoAccesso : IOneDriveAccesso
    {
        private readonly FinoOneDriveAccesso _i;
        private readonly ManualResetEventSlim _gate;
        public BulkBloccatoAccesso(FinoOneDriveAccesso i, ManualResetEventSlim gate) { _i = i; _gate = gate; }
        public bool EDentroOneDrive(string p) => _i.EDentroOneDrive(p);
        public bool ClientInEsecuzione() => _i.ClientInEsecuzione();
        public bool AvviaClient() => _i.AvviaClient();
        public ScansioneCloud Scansiona(string r, IReadOnlyCollection<string> s, CancellationToken ct) => _i.Scansiona(r, s, ct);
        public void Scarica(string percorso, CancellationToken ct)
        {
            if (percorso.Contains("testcases")) _gate.Wait(TimeSpan.FromSeconds(20), ct);
            _i.Scarica(percorso, ct);
        }
    }

    private sealed class AccessoConScansioneReale : IOneDriveAccesso
    {
        private readonly FinoOneDriveAccesso _i;
        private readonly OneDriveAccessoWindows _reale;
        public AccessoConScansioneReale(FinoOneDriveAccesso i, OneDriveAccessoWindows reale) { _i = i; _reale = reale; }
        public bool EDentroOneDrive(string p) => true;
        public bool ClientInEsecuzione() => true;
        public bool AvviaClient() => true;
        public ScansioneCloud Scansiona(string r, IReadOnlyCollection<string> s, CancellationToken ct) =>
            _reale.Scansiona(r, new[] { @"testcases\x.json" }, ct);
        public void Scarica(string percorso, CancellationToken ct) { }
    }
}
