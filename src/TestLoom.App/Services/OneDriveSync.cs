namespace TestLoom.App.Services;

/// <summary>
/// Punto di ingresso dell'app per la sincronizzazione OneDrive: servizio predefinito (sostituibile dai test), testi localizzati
/// e applicazione dell'esito dell'avvio al blocco di scrittura <see cref="OneDriveSyncGate"/>.
/// </summary>
public static class OneDriveSync
{
    private static OneDriveSyncService _servizio = new(new OneDriveAccessoWindows(), new OneDrivePendenteStore());

    public static OneDriveSyncService Servizio
    {
        get => _servizio;
        internal set => _servizio = value;
    }

    /// <summary>
    /// Verifica e forza la sincronizzazione (avvio o "Riprova") e ne applica l'esito: sola lettura se non riuscita, altrimenti
    /// sblocco. Un errore imprevisto del servizio (<see cref="EsitoSyncOneDrive.Errore"/>) NON blocca l'app: è un difetto di TestLoom, non
    /// una prova che OneDrive sia indietro, ed è già registrato nel crash log. Non lancia eccezioni.
    /// </summary>
    private static RegistroScrittureOneDrive? _registro;
    private static readonly object _gateRegistro = new();

    /// <summary>
    /// Attiva (una volta per radice) il registro delle scritture: ogni file salvato sotto <paramref name="radice"/> viene annotato
    /// nello store locale dei pendenti. Senza OneDrive sotto la radice non fa nulla. Può toccare il disco: fuori dal thread UI.
    /// </summary>
    public static void AttivaRegistroScritture(string radice)
    {
        try
        {
            if (!Servizio.Applicabile(radice)) return;
            lock (_gateRegistro)
            {
                var completa = Path.GetFullPath(radice);
                if (_registro != null && string.Equals(_registroRadice, completa, StringComparison.OrdinalIgnoreCase)) return;
                _registro?.Dispose();
                _registro = new RegistroScrittureOneDrive(completa, Servizio.Store, Servizio.Opzioni.MassimoPercorsiPersistiti);
                _registroRadice = completa;
                var registro = _registro;
                JsonIo.DopoScritturaRiuscita = registro.Registra;
                Servizio.PrimaDellaVerifica = registro.Svuota;
            }
        }
        catch (Exception ex) { CrashLogService.Registra("Attivazione registro scritture OneDrive", ex); }
    }

    private static string? _registroRadice;

    /// <summary>Scritture di dati fatte in questa sessione sotto la cartella OneDrive (0 = nulla da inviare in chiusura).</summary>
    public static int ScrittureInSessione => _registro?.ScrittureRilevanti ?? 0;

    private static OneDriveMonitorContinuo? _monitor;
    private static string? _monitorRadice;
    private static bool _bloccatoDalMonitor;
    private static bool _caricamentoFermoTracciato;
    private static readonly object _gateMonitor = new();

    /// <summary>
    /// Controllo continuo durante la sessione: se OneDrive non e' in esecuzione o non sta caricando, il workspace passa in sola
    /// lettura (stesso blocco, banner e "Riprova" della verifica di avvio); quando torna a sincronizzare, il blocco messo da questo
    /// controllo viene sciolto. Un blocco dell'avvio non viene mai sciolto da qui. Vero se lo stato del blocco e' cambiato.
    /// Tocca il disco: fuori dal thread UI. Non lancia eccezioni.
    /// </summary>
    public static bool ControlloContinuo(string radice)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(radice) || !Servizio.Applicabile(radice)) return false;
            var daRiprovare = false;
            lock (_gateMonitor)
            {
                var completa = Path.GetFullPath(radice);
                if (_monitor == null || !string.Equals(_monitorRadice, completa, StringComparison.OrdinalIgnoreCase))
                {
                    _monitor = new OneDriveMonitorContinuo(Servizio.Accesso);
                    _monitorRadice = completa;
                    _bloccatoDalMonitor = false;
                }
                var risultato = _monitor.Controlla(radice);
                AggiornaInformativo(completa, risultato);
                // Coda di OneDrive vuota: il promemoria dei file registrati all'avvio non deve restare a "Sync in sospeso" fino alla chiusura.
                if (risultato.FileInCoda == 0 && risultato.Esito == EsitoMonitorOneDrive.Ok && DateTime.UtcNow - _ultimaRiconciliazioneUtc >= TimeSpan.FromMinutes(1))
                {
                    _ultimaRiconciliazioneUtc = DateTime.UtcNow;
                    Servizio.RiconciliaPendenteRegistrato(radice);
                }
                var attivo = OneDriveSyncGate.Attivo(radice);
                if (attivo && !_bloccatoDalMonitor)
                {
                    // Blocco dell'AVVIO (Timeout/ClientNonAttivo/Offline): non serve il pulsante "Riprova". Si rivaluta da soli con
                    // backoff esponenziale e il blocco cade appena le condizioni rientrano.
                    if (!RiproveDovuta(completa)) return false;
                    daRiprovare = true;
                }
                else
                {
                    // Caricamenti lenti/bloccati non rendono i dati letti obsoleti: non sono mai un blocco (al piu' un avviso).
                    var sicuroOCoda = risultato.Sicuro || risultato.Esito == EsitoMonitorOneDrive.CaricamentoFermo;
                    if (!sicuroOCoda)
                    {
                        if (attivo) return false; // gia' bloccato dal monitor: nulla da aggiungere
                        OneDriveSyncGate.Blocca(radice, MotivoMonitor(risultato));
                        _bloccatoDalMonitor = true;
                        return true;
                    }
                    if (_bloccatoDalMonitor && attivo)
                    {
                        OneDriveSyncGate.Sblocca(radice);
                        _bloccatoDalMonitor = false;
                        return true;
                    }
                    if (!attivo) _bloccatoDalMonitor = false;
                    return false;
                }
            }
            return daRiprovare && RiprovaAutomatica(radice);
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Controllo continuo OneDrive", ex);
            return false;
        }
    }

    // ------------------------------------------------------------------ rivalutazione automatica del blocco di avvio

    /// <summary>Attese tra i tentativi automatici dopo un blocco di avvio; l'ultima si ripete (tetto).</summary>
    internal static TimeSpan[] ProgrammaRiprova = { TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5) };
    /// <summary>Orologio dei tentativi automatici (sostituibile dai test).</summary>
    internal static Func<DateTime> OraUtcRiprova = () => DateTime.UtcNow;
    private static string? _riprovaRadice;
    private static int _riprovaTentativi;
    private static DateTime _riprovaProssimo;
    private static int _verificaInCorso;

    /// <summary>Numero di tentativi automatici falliti dall'ultimo blocco (diagnostica/test).</summary>
    internal static int TentativiAutomatici => _riprovaTentativi;

    private static bool RiproveDovuta(string completa)
    {
        var ora = OraUtcRiprova();
        if (!string.Equals(_riprovaRadice, completa, StringComparison.OrdinalIgnoreCase))
        {
            _riprovaRadice = completa;
            _riprovaTentativi = 0;
            _riprovaProssimo = ora + ProgrammaRiprova[0];
            return false;
        }
        return ora >= _riprovaProssimo;
    }

    private static bool RiprovaAutomatica(string radice)
    {
        if (Volatile.Read(ref _verificaInCorso) != 0) return false; // "Riprova" manuale o altro tentativo in corso
        DiagnosticTraceService.Registra("OneDrive.Avvio", $"riprova automatica #{_riprovaTentativi + 1}");
        Task.Run(() => VerificaEApplicaAsync(radice, null)).GetAwaiter().GetResult();
        var sbloccato = !OneDriveSyncGate.Attivo(radice);
        lock (_gateMonitor)
        {
            if (sbloccato) _riprovaRadice = null;
            else
            {
                _riprovaTentativi++;
                _riprovaProssimo = OraUtcRiprova() + ProgrammaRiprova[Math.Min(_riprovaTentativi, ProgrammaRiprova.Length - 1)];
            }
        }
        if (sbloccato) DiagnosticTraceService.Registra("OneDrive.Avvio", "riprova automatica riuscita: blocco sciolto");
        return sbloccato;
    }

    // ------------------------------------------------------------------ stato informativo (mai bloccante)

    private static int _codaCaricamento;
    private static DateTime _ultimaRiconciliazioneUtc = DateTime.MinValue;
    private static int _codaOltreAvviso;
    private static bool _offlineInformativo;
    private static string? _informativoRadice;

    private static void AggiornaInformativo(string completa, RisultatoMonitorOneDrive r)
    {
        _informativoRadice = completa;
        if (r.OfflineInformativo && !_offlineInformativo)
            DiagnosticTraceService.Registra("OneDrive.Monitor", "sonda Internet negativa ma client attivo e radice scrivibile: stato degradato informativo (nessun blocco)");
        _offlineInformativo = r.OfflineInformativo;
        _codaCaricamento = r.FileInCoda;
        if (r.FileFermiOltreAvviso > 0 && _codaOltreAvviso == 0)
            DiagnosticTraceService.Registra("OneDrive.Monitor", $"AVVISO: coda di caricamento ferma da oltre 30 minuti ({r.FileFermiOltreAvviso} file); nessun blocco");
        _codaOltreAvviso = r.FileFermiOltreAvviso;
        if (r.FileInCoda > 0 && r.Esito == EsitoMonitorOneDrive.CaricamentoFermo && !_caricamentoFermoTracciato)
            DiagnosticTraceService.Registra("OneDrive.Monitor", $"caricamenti fermi: {r.FileFermi} file (nessun blocco)");
        _caricamentoFermoTracciato = r.Esito == EsitoMonitorOneDrive.CaricamentoFermo;
    }

    /// <summary>Vero se almeno un giro del monitor continuo ha misurato la coda di caricamento: senza, <see cref="ModificheInCoda"/> e' solo 0 per default, non una prova.</summary>
    public static bool CodaMisurata => _monitor != null;

    /// <summary>Vero se la coda e' stata misurata dal monitor PROPRIO per questa radice: un valore rimasto da un'altra cartella o da un
    /// monitor sostituito non e' una prova (non deve bloccare il bootstrap).</summary>
    public static bool CodaMisurataPer(string? radice)
    {
        if (string.IsNullOrWhiteSpace(radice) || !CodaMisurata) return false;
        try { return string.Equals(_informativoRadice, Path.GetFullPath(radice), StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return false; }
    }

    /// <summary>Vero se la sonda Internet e' negativa ma il client e' attivo (rete degradata, solo informativo). Usato come prova negativa di "stato sano".</summary>
    internal static bool OfflineInformativoAttivo => _offlineInformativo;

    /// <summary>Modifiche locali in coda di caricamento (solo diagnostico: non blocca mai nulla).</summary>
    public static int ModificheInCoda => _codaCaricamento;

    /// <summary>Vero se la coda di caricamento e' ferma da oltre 30 minuti: avviso, non errore.</summary>
    public static bool AvvisoCodaFerma => _codaOltreAvviso > 0;

    /// <summary>
    /// Testo NON bloccante dello stato di sincronizzazione ("sincronizzazione in corso", "N modifiche in coda di caricamento", avviso
    /// coda ferma, rete degradata). Vuoto se non c'e' nulla da dire. Non influisce su <see cref="OneDriveSyncGate"/> ne' sulla scrittura.
    /// </summary>
    public static string TestoStatoInformativo(string? radice)
    {
        if (string.IsNullOrWhiteSpace(radice)) return "";
        var parti = new List<string>();
        var bulk = Servizio.BulkRimanenti(radice);
        if (bulk > 0) parti.Add(string.Format(T("OneDriveSincronizzazioneInCorsoFmt"), bulk));
        if (_codaCaricamento > 0) parti.Add(string.Format(T("OneDriveCodaCaricamentoFmt"), _codaCaricamento));
        if (AvvisoCodaFerma) parti.Add(T("OneDriveAvvisoCodaFermaTesto"));
        if (_offlineInformativo) parti.Add(T("OneDriveReteDegradataTesto"));
        return string.Join(" ", parti);
    }

    public static string MotivoMonitor(RisultatoMonitorOneDrive r) => r.Esito == EsitoMonitorOneDrive.ClientNonAttivo
        ? T("OneDriveSolaLetturaClientTesto")
        : r.Esito == EsitoMonitorOneDrive.Offline ? T("OneDriveSolaLetturaOfflineTesto")
        : string.Format(T("OneDriveSolaLetturaCaricamentoFermoFmt"), r.FileFermi);

    /// <summary>Solo test: imposta una coda "misurata" per la radice indicata.</summary>
    internal static void ImpostaCodaPerTest(string? radiceMisurata, int fileInCoda)
    {
        lock (_gateMonitor)
        {
            _informativoRadice = radiceMisurata == null ? null : Path.GetFullPath(radiceMisurata);
            _codaCaricamento = fileInCoda;
        }
    }

    /// <summary>Solo test: sostituisce (o azzera) il monitor, per usare orologio e soglie controllati.</summary>
    internal static void ImpostaMonitorPerTest(OneDriveMonitorContinuo? monitor, string? radice)
    {
        lock (_gateMonitor)
        {
            _monitor = monitor;
            _monitorRadice = radice == null ? null : Path.GetFullPath(radice);
            _bloccatoDalMonitor = false;
            _riprovaRadice = null;
            _riprovaTentativi = 0;
            _codaCaricamento = 0;
            _codaOltreAvviso = 0;
            _offlineInformativo = false;
            _caricamentoFermoTracciato = false;
        }
    }

    public static async Task<RisultatoSyncOneDrive> VerificaEApplicaAsync(string radice, IProgress<AvanzamentoSyncOneDrive>? progress, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _verificaInCorso);
        try { return await VerificaEApplicaCoreAsync(radice, progress, ct).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _verificaInCorso); }
    }

    private static async Task<RisultatoSyncOneDrive> VerificaEApplicaCoreAsync(string radice, IProgress<AvanzamentoSyncOneDrive>? progress, CancellationToken ct)
    {
        await Task.Run(() => AttivaRegistroScritture(radice), CancellationToken.None).ConfigureAwait(false);
        var pendente = await Task.Run(() => Servizio.PendenteRegistrato(radice), CancellationToken.None).ConfigureAwait(false);
        var risultato = await Servizio.VerificaEForzaAvvioAsync(radice, progress, ct).ConfigureAwait(false);
        switch (risultato.Esito)
        {
            case EsitoSyncOneDrive.Timeout:
            case EsitoSyncOneDrive.ClientNonAttivo:
            case EsitoSyncOneDrive.Offline:
                OneDriveSyncGate.Blocca(radice, MotivoSolaLettura(risultato));
                break;
            case EsitoSyncOneDrive.Completata:
            case EsitoSyncOneDrive.CaricamentoInCorso:
            case EsitoSyncOneDrive.SincronizzazioneInCorso:
            case EsitoSyncOneDrive.NonApplicabile:
                OneDriveSyncGate.Sblocca(radice);
                break;
            default:
                if (pendente != null) DiagnosticTraceService.Registra("OneDrive.Avvio", $"esito={risultato.Esito}; pendente precedente={pendente.NumeroFile}");
                break;
        }
        if (risultato.Esito is EsitoSyncOneDrive.CaricamentoInCorso or EsitoSyncOneDrive.SincronizzazioneInCorso)
            _codaCaricamento = risultato.DaCaricare;
        // Prova a due vie con le altre postazioni: solo se la cartella e' davvero sotto OneDrive e la verifica e' andata a buon fine.
        if (risultato.Esito == EsitoSyncOneDrive.Completata)
            SyncHandshake.Avvia(radice, Environment.MachineName, () => WorkspaceWritePolicy.CanWrite(new DataPaths(radice)));
        return risultato;
    }

    // ------------------------------------------------------------------ testi localizzati

    private static string T(string chiave) => LocalizationService.Instance.Traduci(chiave);

    public static string TestoAvanzamento(AvanzamentoSyncOneDrive a) => a.Fase switch
    {
        FaseSyncOneDrive.AvvioClient => T("OneDriveAvvioClientTesto"),
        FaseSyncOneDrive.Scaricamento => string.Format(T("OneDriveScaricamentoFmt"), a.DaScaricare, a.DaCaricare),
        FaseSyncOneDrive.AttesaCaricamento when a.DaCaricare > 0 => string.Format(T("OneDriveAttesaCaricamentoFmt"), a.DaCaricare),
        _ => T("OneDriveVerificaTesto"),
    };

    /// <summary>Testo del banner di sola lettura dopo un avvio non riuscito.</summary>
    public static string MotivoSolaLettura(RisultatoSyncOneDrive r) => r.Esito == EsitoSyncOneDrive.ClientNonAttivo
        ? T("OneDriveSolaLetturaClientTesto")
        : r.Esito == EsitoSyncOneDrive.Offline ? T("OneDriveSolaLetturaOfflineTesto")
        : string.Format(T("OneDriveSolaLetturaTimeoutFmt"), r.DaScaricare, r.DaCaricare);

    /// <summary>Avviso finale di chiusura quando restano file da caricare.</summary>
    public static string AvvisoChiusura(RisultatoSyncOneDrive r) =>
        string.Format(T(r.Esito == EsitoSyncOneDrive.Offline ? "OneDriveUscitaOfflineFmt" : "OneDriveUscitaAvvisoFmt"), r.DaCaricare);
}
