using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Finto OneDrive: stato dei file, client, orologio virtuale. Nessuna attesa reale, nessun OneDrive reale.</summary>
internal sealed class FinoOneDriveAccesso : IOneDriveAccesso
{
    public bool DentroOneDrive = true;
    public bool Client = true;
    public bool ClientAvviabile = true;
    public int AvvioClientChiamate;
    public bool ScaricaFallisce;
    public bool ScansioneLancia;
    public List<FileCloud> File = new();
    public List<string> Scaricati = new();
    public IReadOnlyCollection<string> UltimiSospetti = Array.Empty<string>();
    /// <summary>Numero di scansioni dopo il quale i file in attesa di caricamento risultano caricati (null = mai).</summary>
    public int? CaricatiDopoScansioni;
    public int Scansioni;
    public Action? SuScansione;

    public bool EDentroOneDrive(string percorso) => DentroOneDrive;
    public bool ClientInEsecuzione() => Client;
    public HashSet<string> Spariti = new(StringComparer.OrdinalIgnoreCase);
    public bool FileEsiste(string percorso) => !Spariti.Contains(percorso);
    public bool AvviaClient() { AvvioClientChiamate++; if (ClientAvviabile) Client = true; return ClientAvviabile; }

    public ScansioneCloud Scansiona(string radice, IReadOnlyCollection<string> percorsiSospetti, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ScansioneLancia) throw new IOException("scansione non riuscita");
        Scansioni++;
        UltimiSospetti = percorsiSospetti;
        SuScansione?.Invoke();
        if (CaricatiDopoScansioni is { } n && Scansioni > n)
            File = File.Where(f => f.Stato != StatoFileCloud.InAttesaCaricamento).ToList();
        return new ScansioneCloud(File.Count + 5, File.Where(f => f.Stato != StatoFileCloud.Locale).ToList());
    }

    public bool Internet { get; set; } = true;
    public bool InternetOnline() => Internet;
    /// <summary>Segnale locale "radice raggiungibile e scrivibile" (indipendente dalla sonda di rete).</summary>
    public bool RadiceScrivibile = true;
    public bool RadiceRaggiungibileScrivibile(string radice) => RadiceScrivibile;
    /// <summary>Se valorizzato, il richiamo fallisce solo per i percorsi che soddisfano il predicato.</summary>
    public Func<string, bool>? ScaricaFalliscePer;
    public List<string> Sollecitati { get; } = new();
    public void Sollecita(string percorso) => Sollecitati.Add(percorso);

    public void Scarica(string percorso, CancellationToken ct)
    {
        if (ScaricaFallisce || ScaricaFalliscePer?.Invoke(percorso) == true) throw new IOException("richiamo non riuscito");
        lock (Scaricati) Scaricati.Add(percorso);
        lock (File)
            File = File.Select(f => f.Percorso == percorso ? f with { Stato = StatoFileCloud.Locale } : f).ToList();
    }
}

internal sealed class PendenteStoreInMemoria : IOneDrivePendenteStore
{
    public OneDrivePendente? Valore;
    public OneDrivePendente? Leggi(string radice) => Valore;
    public void Salva(string radice, OneDrivePendente pendente) => Valore = pendente;
    public void Cancella(string radice) => Valore = null;
}

[Collection("OneDriveStatico")]
public sealed class OneDriveSyncServiceTests : IDisposable
{
    private readonly string _radice = Path.Combine(Path.GetTempPath(), "TestLoom_OneDrive_" + Guid.NewGuid().ToString("N"));
    private readonly FinoOneDriveAccesso _od = new();
    private readonly PendenteStoreInMemoria _store = new();
    private DateTime _ora = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    public OneDriveSyncServiceTests() => Directory.CreateDirectory(_radice);

    public void Dispose()
    {
        OneDriveSyncGate.AzzeraTutto();
        try { Directory.Delete(_radice, true); } catch (IOException) { }
    }

    private string P(string relativo) => Path.Combine(_radice, relativo);

    private OneDriveSyncService Servizio(OneDriveSyncOptions? o = null) =>
        new(_od, _store, o,
            attesa: (t, ct) => { ct.ThrowIfCancellationRequested(); _ora += t; return Task.CompletedTask; },
            oraUtc: () => _ora);

    [Fact]
    public void Riconcilia_CodaVuota_ChiudeIlPromemoriaDeiFileRegistrati()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 1, Percorsi = new List<string> { "x.json" } };
        // OneDrive ha finito di caricare: nessun file risulta piu' in attesa.
        Assert.True(Servizio().RiconciliaPendenteRegistrato(_radice));
        Assert.Null(_store.Valore);
    }

    [Fact]
    public void Riconcilia_FileAncoraInCoda_NonCancellaIlPromemoria()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 1, Percorsi = new List<string> { "x.json" } };
        _od.File.Add(new FileCloud(P("x.json"), StatoFileCloud.InAttesaCaricamento, 1));
        Assert.False(Servizio().RiconciliaPendenteRegistrato(_radice));
        Assert.NotNull(_store.Valore);
    }

    [Fact]
    public void Riconcilia_ClientSpento_NonAffermaNulla()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 1, Percorsi = new List<string> { "x.json" } };
        _od.Client = false;
        Assert.False(Servizio().RiconciliaPendenteRegistrato(_radice));
        Assert.NotNull(_store.Valore);
    }

    [Fact]
    public void Riconcilia_AlcuniFileCaricati_RiduceIlPromemoriaAQuelliRimasti()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 2, Percorsi = new List<string> { "a.json", "b.json" } };
        _od.File.Add(new FileCloud(P("b.json"), StatoFileCloud.InAttesaCaricamento, 1));
        Assert.True(Servizio().RiconciliaPendenteRegistrato(_radice));
        Assert.Equal(1, _store.Valore!.NumeroFile);
    }

    [Fact]
    public void Riconcilia_FileSparitoDalDisco_ChiudeIlPromemoriaDaSolo()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 1, Percorsi = new List<string> { "x.json" } };
        _od.File.Add(new FileCloud(P("x.json"), StatoFileCloud.InAttesaCaricamento, 1));
        _od.Spariti.Add(P("x.json"));
        Assert.True(Servizio().RiconciliaPendenteRegistrato(_radice));
        Assert.Null(_store.Valore);
    }

    [Fact]
    public void ControllaESollecita_TuttoCaricato_ChiudeIlPromemoria()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 1, Percorsi = new List<string> { "x.json" } };
        var e = Servizio().ControllaESollecita(_radice);
        Assert.True(e.Chiuso);
        Assert.Empty(e.Restanti);
        Assert.Null(_store.Valore);
    }

    [Fact]
    public void ControllaESollecita_FileAncoraInCoda_ElencaIFileEChiedeARiprovare()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 1, Percorsi = new List<string> { "x.json" } };
        _od.File.Add(new FileCloud(P("x.json"), StatoFileCloud.InAttesaCaricamento, 1));
        var e = Servizio().ControllaESollecita(_radice);
        Assert.False(e.Chiuso);
        Assert.Equal(new[] { "x.json" }, e.Restanti);
        Assert.Equal(1, e.Sollecitati);
        Assert.Contains(P("x.json"), _od.Sollecitati);
        Assert.NotNull(_store.Valore);
    }

    [Fact]
    public void ControllaESollecita_ClientSpento_LoDiceENonChiudeNulla()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 1, Percorsi = new List<string> { "x.json" } };
        _od.Client = false; _od.ClientAvviabile = false;
        var e = Servizio().ControllaESollecita(_radice);
        Assert.False(e.ClientAttivo);
        Assert.False(e.Chiuso);
        Assert.NotNull(_store.Valore);
    }

    [Fact]
    public void ChiudiPromemoriaSuConfermaUtente_EliminaSoloIlPromemoriaLocale()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 2, Percorsi = new List<string> { "a.json", "b.json" } };
        Servizio().ChiudiPromemoriaSuConfermaUtente(_radice);
        Assert.Null(_store.Valore);
    }

    [Fact]
    public void ControllaESollecita_ClientSpento_LoRiavviaDaSolo()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 1, Percorsi = new List<string> { "x.json" } };
        _od.Client = false; _od.ClientAvviabile = true;
        var e = Servizio().ControllaESollecita(_radice);
        Assert.True(e.ClienteAvviato);
        Assert.Equal(1, _od.AvvioClientChiamate);
        Assert.True(e.ClientAttivo);
    }

    [Fact]
    public void ControllaESollecita_FileNonPiuPresente_LoTogliedalPromemoria()
    {
        _store.Valore = new OneDrivePendente { RegistratoIlUtc = _ora, NumeroFile = 1, Percorsi = new List<string> { "x.json" } };
        _od.File.Add(new FileCloud(P("x.json"), StatoFileCloud.InAttesaCaricamento, 1));
        _od.Spariti.Add(P("x.json"));
        var e = Servizio().ControllaESollecita(_radice);
        Assert.True(e.Chiuso);
        Assert.Equal(1, e.Scomparsi);
        Assert.Null(_store.Valore);
    }

    [Fact]
    public void ControllaESollecita_NessunPromemoria_NonFaNulla()
    {
        var e = Servizio().ControllaESollecita(_radice);
        Assert.True(e.NessunPendente);
        Assert.Equal(0, _od.Scansioni);
    }

    [Fact]
    public async Task CartellaNonOneDrive_NonApplicabile_NessunAccesso()
    {
        _od.DentroOneDrive = false;
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.NonApplicabile, r.Esito);
        Assert.True(r.Sicuro);
        Assert.Equal(0, _od.Scansioni);
    }

    [Fact]
    public async Task Avvio_ScaricaIFileDiControllo_ELIdratazioneDelResto_VaInBackground()
    {
        // Modificato: prima "Completata" scaricava TUTTO entro il timeout (impossibile con 22000 file). Ora solo i file di
        // controllo (requisiti.json nella radice) sono attesi; il testcase di dominio si idrata in background senza bloccare.
        _od.File.Add(new FileCloud(P("requisiti.json"), StatoFileCloud.SoloOnline, 10));
        _od.File.Add(new FileCloud(P(@"testcases\BCM\testcase_1.json"), StatoFileCloud.SoloOnline, 10));
        var avanzamenti = new List<AvanzamentoSyncOneDrive>();

        var s = Servizio();
        var r = await s.VerificaEForzaAvvioAsync(_radice, new SincronoProgress(avanzamenti.Add));

        Assert.Equal(EsitoSyncOneDrive.SincronizzazioneInCorso, r.Esito);
        Assert.True(r.Sicuro);
        Assert.Contains(P("requisiti.json"), _od.Scaricati);
        Assert.Contains(avanzamenti, a => a.Fase == FaseSyncOneDrive.Scaricamento && a.Totale == 2 && a.DaScaricare == 1);
        await s.AttendiBulk();
        Assert.Equal(2, _od.Scaricati.Count);
        Assert.Equal(0, s.BulkRimanenti(_radice));
    }

    [Fact]
    public async Task Avvio_AllegatiSoloOnline_SonoVolutiENonVengonoScaricati()
    {
        _od.File.Add(new FileCloud(P(@"allegati\test\abc\foto.png"), StatoFileCloud.SoloOnline, 5_000_000));
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Completata, r.Esito);
        Assert.Empty(_od.Scaricati);
    }

    [Fact]
    public async Task Avvio_FileTemporaneiEDiProva_NonContano()
    {
        _od.File.Add(new FileCloud(P(".testloom-write-probe-1"), StatoFileCloud.InAttesaCaricamento, 1));
        _od.File.Add(new FileCloud(P("x.json.tmp"), StatoFileCloud.InAttesaCaricamento, 1));
        _od.File.Add(new FileCloud(P("~$lock.json"), StatoFileCloud.InAttesaCaricamento, 1));
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Completata, r.Esito);
    }

    [Fact]
    public async Task Avvio_ClientSpento_LoAvviaEProcede()
    {
        _od.Client = false;
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Completata, r.Esito);
        Assert.Equal(1, _od.AvvioClientChiamate);
    }

    [Fact]
    public async Task Avvio_ClientNonAvviabile_ClientNonAttivo_ENonSicuro()
    {
        _od.Client = false;
        _od.ClientAvviabile = false;
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.ClientNonAttivo, r.Esito);
        Assert.False(r.Sicuro);
    }

    [Fact]
    public async Task Avvio_SenzaInternet_ConClienteERadiceScrivibile_NonBlocca()
    {
        // Modificato: la sonda TCP/HTTP da sola da' falsi negativi con proxy/VPN; con client attivo e radice scrivibile e
        // nessun file di controllo mancante, "offline" e' solo informativo (prima: Offline -> sola lettura).
        _od.Internet = false;
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Completata, r.Esito);
        Assert.True(r.Sicuro);
    }

    [Fact]
    public async Task Avvio_SenzaInternet_RadiceNonRaggiungibile_ConControlloMancante_EsitoOffline()
    {
        _od.Internet = false;
        _od.RadiceScrivibile = false;
        _od.ScaricaFallisce = true;
        _od.File.Add(new FileCloud(P("version-manifest.json"), StatoFileCloud.SoloOnline, 10));
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Offline, r.Esito);
        Assert.False(r.Sicuro);
    }

    [Fact]
    public async Task Avvio_SenzaInternet_MaControlloNonScaricabile_Timeout_NonOffline()
    {
        _od.Internet = false;
        _od.ScaricaFallisce = true;
        _od.File.Add(new FileCloud(P("version-manifest.json"), StatoFileCloud.SoloOnline, 10));
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Timeout, r.Esito);
    }

    [Fact]
    public async Task FileInCoda_VengonoSollecitatiUnaSolaVolta()
    {
        _od.File.Add(new FileCloud(P("a.json"), StatoFileCloud.InAttesaCaricamento, 10));

        await Servizio().VerificaEForzaAvvioAsync(_radice);

        Assert.Equal(new[] { P("a.json") }, _od.Sollecitati);
    }

    [Fact]
    public async Task Avvio_SoloCaricamentiInSospeso_NonBloccaLaScrittura()
    {
        _od.File.Add(new FileCloud(P("a.json"), StatoFileCloud.InAttesaCaricamento, 10));
        _od.File.Add(new FileCloud(P("b.json"), StatoFileCloud.InAttesaCaricamento, 10));

        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);

        Assert.Equal(EsitoSyncOneDrive.CaricamentoInCorso, r.Esito);
        Assert.Equal(0, r.DaScaricare);
        Assert.Equal(2, r.DaCaricare);
        Assert.True(r.Sicuro);
    }

    [Fact]
    public async Task Avvio_RichiamoCheFallisce_ScadeAlTimeoutVirtuale_ConConteggi()
    {
        _od.ScaricaFallisce = true;
        _od.File.Add(new FileCloud(P("requisiti.json"), StatoFileCloud.SoloOnline, 10));
        _od.File.Add(new FileCloud(P("componente.json"), StatoFileCloud.SoloOnline, 10));
        _od.File.Add(new FileCloud(P("a.json"), StatoFileCloud.InAttesaCaricamento, 10));
        var inizio = _ora;

        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);

        Assert.Equal(EsitoSyncOneDrive.Timeout, r.Esito);
        Assert.Equal(2, r.DaScaricare);
        Assert.Equal(1, r.DaCaricare);
        Assert.False(r.Sicuro);
        Assert.True(_ora - inizio >= TimeSpan.FromSeconds(45));
        Assert.True(_ora - inizio < TimeSpan.FromSeconds(50));
    }

    [Fact]
    public async Task Avvio_CaricamentoLocaleInSospeso_NonAttende_ProseguaSubito()
    {
        _od.File.Add(new FileCloud(P("a.json"), StatoFileCloud.InAttesaCaricamento, 10));
        _od.CaricatiDopoScansioni = 3;
        var inizio = _ora;
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.CaricamentoInCorso, r.Esito);
        Assert.Equal(1, _od.Scansioni);
        Assert.True(_ora - inizio < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Avvio_PendenteDellaChiusuraPrecedente_VieneVerificatoEPoiCancellato()
    {
        _store.Valore = new OneDrivePendente { NumeroFile = 1, Percorsi = { "a.json" } };
        var r = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Completata, r.Esito);
        Assert.Contains("a.json", _od.UltimiSospetti);
        Assert.Null(_store.Valore);
    }

    [Fact]
    public async Task Chiusura_AttendeIlCaricamento_Completata_ECancellaIlPendente()
    {
        _store.Valore = new OneDrivePendente { NumeroFile = 9 };
        _od.File.Add(new FileCloud(P("a.json"), StatoFileCloud.InAttesaCaricamento, 10));
        _od.File.Add(new FileCloud(P("b.json"), StatoFileCloud.SoloOnline, 10)); // alla chiusura non interessa
        _od.CaricatiDopoScansioni = 2;

        var r = await Servizio().AttendiCaricamentoChiusuraAsync(_radice);

        Assert.Equal(EsitoSyncOneDrive.Completata, r.Esito);
        Assert.Empty(_od.Scaricati);
        Assert.Null(_store.Valore);
    }

    [Fact]
    public async Task Chiusura_TimeoutVenti_PersistePendente_ChiudeConAvviso()
    {
        _od.File.Add(new FileCloud(P(@"testcases\BCM\testcase_9.json"), StatoFileCloud.InAttesaCaricamento, 10));
        _od.File.Add(new FileCloud(P("requisiti.json"), StatoFileCloud.InAttesaCaricamento, 10));
        var inizio = _ora;

        var r = await Servizio().AttendiCaricamentoChiusuraAsync(_radice);

        Assert.Equal(EsitoSyncOneDrive.Timeout, r.Esito);
        Assert.Equal(2, r.DaCaricare);
        Assert.InRange((_ora - inizio).TotalSeconds, 20, 25);
        Assert.NotNull(_store.Valore);
        Assert.Equal(2, _store.Valore!.NumeroFile);
        Assert.Contains(@"testcases\BCM\testcase_9.json", _store.Valore.Percorsi);
        Assert.Contains("requisiti.json", _store.Valore.Percorsi);
    }

    [Fact]
    public async Task Chiusura_PendentePersistitoEPoiRipreso_AlProssimoAvvio()
    {
        _od.File.Add(new FileCloud(P("a.json"), StatoFileCloud.InAttesaCaricamento, 10));
        var chiusura = await Servizio().AttendiCaricamentoChiusuraAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Timeout, chiusura.Esito);
        Assert.NotNull(_store.Valore);

        // Prossimo avvio: OneDrive nel frattempo ha caricato.
        _od.CaricatiDopoScansioni = 0;
        var avvio = await Servizio().VerificaEForzaAvvioAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Completata, avvio.Esito);
        Assert.Contains("a.json", _od.UltimiSospetti);
        Assert.Null(_store.Valore);
    }

    [Fact]
    public async Task Chiusura_AnnullataDall_Utente_PersistePendente()
    {
        _od.File.Add(new FileCloud(P("a.json"), StatoFileCloud.InAttesaCaricamento, 10));
        using var cts = new CancellationTokenSource();
        _od.SuScansione = () => { if (_od.Scansioni == 2) cts.Cancel(); };

        var r = await Servizio().AttendiCaricamentoChiusuraAsync(_radice, null, cts.Token);

        Assert.Equal(EsitoSyncOneDrive.Annullata, r.Esito);
        Assert.NotNull(_store.Valore);
        Assert.Equal(1, _store.Valore!.NumeroFile);
    }

    [Fact]
    public async Task Chiusura_NienteDaCaricare_RapidaSenzaAttese()
    {
        var inizio = _ora;
        var r = await Servizio().AttendiCaricamentoChiusuraAsync(_radice);
        Assert.Equal(EsitoSyncOneDrive.Completata, r.Esito);
        Assert.Equal(inizio, _ora);
    }

    [Fact]
    public async Task ErroreImprevisto_DiventaErrore_NonLanciaENonBloccaLApp()
    {
        _od.ScansioneLancia = true;
        var r = await OneDriveSyncDiTest(Servizio()).VerificaEApplicaAsync();
        Assert.Equal(EsitoSyncOneDrive.Errore, r.Esito);
        Assert.False(OneDriveSyncGate.Attivo(_radice));
    }

    [Fact]
    public async Task EsitoNonRiuscito_AttivaSolaLettura_PoliticaDiScritturaFailClosed_RiprovaRiuscitaLoSblocca()
    {
        _od.ScaricaFallisce = true;
        _od.File.Add(new FileCloud(P("requisiti.json"), StatoFileCloud.SoloOnline, 10));
        var ap = OneDriveSyncDiTest(Servizio());

        var r = await ap.VerificaEApplicaAsync();

        Assert.Equal(EsitoSyncOneDrive.Timeout, r.Esito);
        Assert.True(OneDriveSyncGate.Attivo(_radice));
        Assert.Contains("1", OneDriveSyncGate.Motivo(_radice));
        var paths = new DataPaths(_radice);
        Assert.False(WorkspaceWritePolicy.CanWrite(paths));
        var ex = Assert.Throws<IOException>(() => WorkspaceWritePolicy.EnsureCanWrite(paths, "Salvataggio test"));
        Assert.Contains("OneDrive", ex.Message);
        Assert.Equal(StatoCondivisione.SolaLettura, OneDriveSyncGate.Esito(_radice)!.Stato);

        // Riprova: il richiamo ora riesce.
        _od.ScaricaFallisce = false;
        var riprova = await ap.VerificaEApplicaAsync();
        Assert.Equal(EsitoSyncOneDrive.Completata, riprova.Esito);
        Assert.False(OneDriveSyncGate.Attivo(_radice));
        Assert.Null(OneDriveSyncGate.Esito(_radice));
    }

    [Fact]
    public async Task ClientNonAttivo_AttivaSolaLetturaConMessaggioDedicato()
    {
        _od.Client = false;
        _od.ClientAvviabile = false;
        await OneDriveSyncDiTest(Servizio()).VerificaEApplicaAsync();
        Assert.True(OneDriveSyncGate.Attivo(_radice));
        Assert.Contains("OneDrive", OneDriveSyncGate.Motivo(_radice));
        Assert.Contains("Riprova", OneDriveSyncGate.Motivo(_radice), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppState_ConBloccoOneDrive_ApreInSolaLettura_ENonScriveSulCondiviso()
    {
        var paths = new DataPaths(_radice);
        paths.EnsureStructure();
        OneDriveSyncGate.Blocca(_radice, "OneDrive non allineato (test).");

        using var state = TestStateFactory.Create();
        state.ImpostaCartella(_radice);

        Assert.True(state.InizializzazioneWorkspaceCompletata);
        Assert.Equal(StatoCondivisione.SolaLettura, state.StatoCondivisione.Stato);
        Assert.Contains("OneDrive", state.StatoCondivisione.Messaggio);
        Assert.False(state.PuoScrivere);
        Assert.False(File.Exists(Path.Combine(_radice, ".testloom-write-probe")));

        // Dopo lo sblocco ("Riprova" riuscito) la rilettura riporta il workspace operativo.
        OneDriveSyncGate.Sblocca(_radice);
        state.RileggiDaDisco();
        Assert.Equal(StatoCondivisione.Operativa, state.StatoCondivisione.Stato);
    }

    [Fact]
    public void Localizzazione_TuttiITestiOneDrive_HannoItalianoInglese_E_Francese()
    {
        var chiavi = new[]
        {
            "OneDriveVerificaTesto", "OneDriveAvvioClientTesto", "OneDriveScaricamentoFmt", "OneDriveAttesaCaricamentoFmt",
            "OneDriveSolaLetturaTimeoutFmt", "OneDriveSolaLetturaClientTesto", "OneDriveRiprovaBtn", "OneDriveUscitaTitolo",
            "OneDriveUscitaTesto", "OneDriveUscitaFmt", "OneDriveUscitaChiudiSubito", "OneDriveUscitaChiudi", "OneDriveUscitaAvvisoFmt",
        };
        foreach (var k in chiavi)
            Assert.True(LocalizationService.TraduzioniFrancesi.ContainsKey(k), "manca FR: " + k);
        var loc = LocalizationService.Instance;
        var lingua = loc.Lingua;
        try
        {
            foreach (var l in new[] { "it", "en", "fr" })
            {
                loc.Lingua = l;
                foreach (var k in chiavi) Assert.NotEqual(k, loc.Traduci(k));
            }
            loc.Lingua = "it";
            Assert.Contains("3", OneDriveSync.TestoAvanzamento(new AvanzamentoSyncOneDrive(FaseSyncOneDrive.Scaricamento, 0, 4, 3, 1, TimeSpan.Zero)));
        }
        finally { loc.Lingua = lingua; }
    }

    // ---- helper ---------------------------------------------------------------------------------------------

    private OneDriveSyncDiTestHelper OneDriveSyncDiTest(OneDriveSyncService s) => new(s, _radice);

    /// <summary>Applica l'esito del servizio come fa <see cref="OneDriveSync.VerificaEApplicaAsync"/>, con il servizio di test.</summary>
    private sealed class OneDriveSyncDiTestHelper
    {
        private readonly OneDriveSyncService _s;
        private readonly string _radice;
        public OneDriveSyncDiTestHelper(OneDriveSyncService s, string radice) { _s = s; _radice = radice; }

        public async Task<RisultatoSyncOneDrive> VerificaEApplicaAsync()
        {
            var precedente = OneDriveSync.Servizio;
            OneDriveSync.Servizio = _s;
            try { return await OneDriveSync.VerificaEApplicaAsync(_radice, null); }
            finally { OneDriveSync.Servizio = precedente; }
        }
    }

    private sealed class SincronoProgress : IProgress<AvanzamentoSyncOneDrive>
    {
        private readonly Action<AvanzamentoSyncOneDrive> _a;
        public SincronoProgress(Action<AvanzamentoSyncOneDrive> a) => _a = a;
        public void Report(AvanzamentoSyncOneDrive value) => _a(value);
    }
}
