using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.ViewModels;

/// <summary>Tipo di una voce del selettore delle viste della Matrice Report.</summary>
public enum TipoVistaReport { Personale, Team }

/// <summary>Voce del selettore viste: una vista personale (AppConfig.VisteSalvate) o del team (file condiviso).</summary>
public sealed class VoceVistaReport
{
    public TipoVistaReport Tipo { get; init; }
    public string Nome { get; init; } = "";
    public IReadOnlyDictionary<string, string?> Valori { get; init; } = new Dictionary<string, string?>();

    /// <summary>Solo per le viste del team.</summary>
    public VistaReportCondivisa? Condivisa { get; init; }

    public bool DelTeam => Tipo == TipoVistaReport.Team;

    /// <summary>Identificativo stabile della preferenza "vista predefinita": "personale:Nome" o "team:Guid".</summary>
    public string Chiave => DelTeam ? "team:" + Condivisa!.Id.ToString("N") : "personale:" + Nome;

    public string Etichetta => DelTeam
        ? string.Format(LocalizationService.Instance.Traduci("VisteReportVoceTeamFmt"), Nome, Condivisa!.Autore)
        : string.Format(LocalizationService.Instance.Traduci("VisteReportVocePersonaleFmt"), Nome);

    public string Dettaglio => DelTeam
        ? string.Format(LocalizationService.Instance.Traduci("VisteReportDettaglioTeamFmt"), Condivisa!.Autore,
            Condivisa.CreataIl.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
            Condivisa.ModificataIl.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture))
        : "";

    public override string ToString() => Etichetta;
}

/// <summary>Viste salvate della Matrice Report (feedback utente 2026-11-27, punto 1). Una vista e' un'istantanea esplicita, con
/// nome, di filtri, assi/campi, ordine degli assi, modalita' di visualizzazione e layout (larghezze/altezze). Due livelli:
/// personali (AppConfig.VisteSalvate["report-matrice"], come Test/Anomalie/WU) e del team (<see cref="VisteReportCondiviseService"/>).
/// La vista predefinita e' una preferenza locale per operatore, applicata all'apertura; se non esiste piu' resta l'ultima
/// selezione automatica (ViewStateService), senza messaggi. Applicare una vista con campi o valori non piu' esistenti la
/// applica in parte e lo segnala in <see cref="AvvisoVistaReport"/>, senza eccezioni.</summary>
public partial class ReportViewModel
{
    public const string ChiaveVisteSalvateReport = "report-matrice";
    private const string ChiaveVistaPredefinitaReport = "Report.VistaPredefinita";
    private const int VersioneVistaReport = 1;

    // Chiavi dei valori di una vista. Stringhe stabili: finiscono in config.json e nel file condiviso.
    private const string KVersione = "Versione";
    private const string KEcu = "Componente";
    private const string KVeicolo = "Veicolo";
    private const string KDataDa = "DataDa";
    private const string KDataA = "DataA";
    private const string KTemplate = "Template";
    private const string KPrefissoCustom = "Custom.";
    private const string KPrefissoFiltroMatrice = "FiltroMatrice.";
    private const string KPrefissoOrdine = "Ordine.";
    private const string KStatiMatrice = "StatiMatrice";
    private const string KStatiNascosti = "StatiNascosti";
    private const string KSoloDaDecidere = "SoloDaDecidere";
    private const string KTempoOperazione = "TempoOperazione";
    private const string KTempoOperazioneOperatore = "TempoOperazione.Operatore";
    private const string KTempoTotale = "TempoTotaleTest";
    private const string KTempoTotaleOperatore = "TempoTotaleTest.Operatore";
    private const string KCampiX = "CampiX";
    private const string KCampiY = "CampiY";
    private const string KModalita = "Modalita";
    // Riassunto % per riga/colonna (feedback 2026-11-30): chiavi assenti nelle viste salvate prima della 7.7.0 = spenti.
    private const string KPercentualeRighe = "PercentualeRighe";
    private const string KPercentualeColonne = "PercentualeColonne";
    private const string KBaseTempo = "BaseTempo";
    private const string KGruppi = "GruppiCompressi";
    private const string KLayout = "Layout";

    public ObservableCollection<VoceVistaReport> VisteReport { get; } = new();

    [ObservableProperty] private VoceVistaReport? vistaReportSelezionata;

    /// <summary>Avviso non bloccante dopo l'applicazione parziale di una vista.</summary>
    [ObservableProperty] private string? avvisoVistaReport;

    /// <summary>Errore non bloccante sulle viste del team (file assente non e' un errore; corrotto, sola lettura, rete).</summary>
    [ObservableProperty] private string? erroreVisteTeam;

    public bool HaAvvisoVistaReport => !string.IsNullOrEmpty(AvvisoVistaReport);
    public bool HaErroreVisteTeam => !string.IsNullOrEmpty(ErroreVisteTeam);

    partial void OnAvvisoVistaReportChanged(string? value) => OnPropertyChanged(nameof(HaAvvisoVistaReport));
    partial void OnErroreVisteTeamChanged(string? value) => OnPropertyChanged(nameof(HaErroreVisteTeam));

    // Vero mentre il selettore viene riallineato da codice (ricarica elenco, vista appena salvata): nessuna applicazione.
    private bool _sospendiApplicaVistaReport;

    /// <summary>La vista selezionata e' del team e l'operatore non puo' modificarla: i comandi lo rispecchiano e il servizio lo verifica.</summary>
    public bool PuoModificareVistaReportSelezionata => VistaReportSelezionata switch
    {
        null => false,
        { DelTeam: false } => true,
        { Condivisa: { } condivisa } => VisteReportCondiviseService.PuoModificare(_state, condivisa),
        _ => false,
    };

    public bool PuoPubblicareVisteReport => _state.OperatoreCorrente != null && !_state.EViewer;

    public bool VistaReportSelezionataEPredefinita =>
        VistaReportSelezionata != null && string.Equals(LeggiChiavePredefinita(), VistaReportSelezionata.Chiave, StringComparison.Ordinal);

    public bool VistaReportSelezionataDelTeam => VistaReportSelezionata?.DelTeam == true;

    public string TestoVistaReportPredefinita => LocalizationService.Instance.Traduci(
        VistaReportSelezionataEPredefinita ? "VisteReportPredefinitaAttivaBtn" : "VisteReportPredefinitaBtn");

    public string DettaglioVistaReportSelezionata => VistaReportSelezionata?.Dettaglio ?? "";

    partial void OnVistaReportSelezionataChanged(VoceVistaReport? value)
    {
        NotificaStatoComandiVista();
        if (value != null && !_sospendiApplicaVistaReport) ApplicaVistaReport(value);
    }

    private void NotificaStatoComandiVista()
    {
        OnPropertyChanged(nameof(PuoModificareVistaReportSelezionata));
        OnPropertyChanged(nameof(VistaReportSelezionataEPredefinita));
        OnPropertyChanged(nameof(TestoVistaReportPredefinita));
        OnPropertyChanged(nameof(VistaReportSelezionataDelTeam));
        OnPropertyChanged(nameof(DettaglioVistaReportSelezionata));
        EliminaVistaReportCommand.NotifyCanExecuteChanged();
        AggiornaVistaReportTeamCommand.NotifyCanExecuteChanged();
        PubblicaVistaReportCommand.NotifyCanExecuteChanged();
        AlternaVistaReportPredefinitaCommand.NotifyCanExecuteChanged();
    }

    // ------------------------------------------------------------------ elenco

    /// <summary>Ricarica personali (config locale) e del team (file condiviso). Un errore sul file condiviso non tocca le personali.
    /// La selezione corrente resta, se la vista esiste ancora, senza riapplicarla.</summary>
    public void CaricaVisteReport()
    {
        _generazioneViste++;
        ApplicaElencoViste(LeggiVisteTeam());
    }

    // Ultima lettura del file del team applicata all'elenco: un cambio delle sole personali ricompone l'elenco senza I/O condiviso.
    private LetturaVisteTeam _ultimaLetturaTeam = LetturaVisteTeam.NessunFile;

    // Generazione delle letture del file del team: un risultato in background superato da una lettura/operazione piu' recente
    // viene scartato (stesso criterio di _generazioneGiro).
    private int _generazioneViste;

    /// <summary>Lettura del file del team (I/O, nessuno stato della pagina): sicura su un thread di pool.</summary>
    private LetturaVisteTeam LeggiVisteTeam() => VisteReportCondiviseService.Leggi(_state.CartellaValida ? _state.Paths : null);

    /// <summary>I/O del file condiviso: su thread di pool quando la pagina lavora in background, in linea altrimenti (test e
    /// percorsi sincroni). La continuazione torna sul contesto del chiamante (thread UI per i comandi).</summary>
    private async Task<T> EseguiIoVisteAsync<T>(Func<T> io) => _aggiornaInBackground ? await Task.Run(io) : io();

    /// <summary>Ricarica dal file del team fuori dal thread UI (modalita' background) e applica sul thread UI, se nel frattempo
    /// nessuna lettura/operazione piu' recente e' partita. <paramref name="dopo"/> gira solo se il risultato e' stato applicato.</summary>
    private void RichiediCaricamentoViste(Action? dopo = null)
    {
        if (!_aggiornaInBackground)
        {
            CaricaVisteReport();
            dopo?.Invoke();
            return;
        }
        var generazione = ++_generazioneViste;
        var lavoro = CaricaVisteInBackgroundAsync(generazione, dopo);
        lock (_giri)
        {
            _giri.RemoveAll(t => t.IsCompleted);
            _giri.Add(lavoro);
        }
    }

    private async Task CaricaVisteInBackgroundAsync(int generazione, Action? dopo)
    {
        try
        {
            var lettura = await Task.Run(LeggiVisteTeam);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || generazione != _generazioneViste) return;
                ApplicaElencoViste(lettura);
                dopo?.Invoke();
            }).GetTask();
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Report: lettura viste del team", ex);
        }
    }

    /// <summary>Ricompone l'elenco (personali dalla config locale + team dalla lettura data). Sul thread UI.</summary>
    private void ApplicaElencoViste(LetturaVisteTeam lettura)
    {
        _ultimaLetturaTeam = lettura;
        var chiaveSelezionata = VistaReportSelezionata?.Chiave;
        var voci = new List<VoceVistaReport>();
        foreach (var v in VistePersonali())
            voci.Add(new VoceVistaReport { Tipo = TipoVistaReport.Personale, Nome = v.Nome, Valori = v.Valori ?? new Dictionary<string, string?>() });

        ErroreVisteTeam = lettura.Stato == StatoVisteTeam.NonLeggibile && _state.CartellaValida
            ? string.Format(LocalizationService.Instance.Traduci("VisteReportTeamNonLeggibiliFmt"), lettura.Errore)
            : null;
        foreach (var v in lettura.Viste.OrderBy(v => v.Nome, StringComparer.CurrentCultureIgnoreCase))
            voci.Add(new VoceVistaReport { Tipo = TipoVistaReport.Team, Nome = v.Nome, Valori = v.Valori ?? new Dictionary<string, string?>(), Condivisa = v });

        _sospendiApplicaVistaReport = true;
        try
        {
            VisteReport.Clear();
            foreach (var voce in voci) VisteReport.Add(voce);
            VistaReportSelezionata = chiaveSelezionata == null ? null : VisteReport.FirstOrDefault(v => v.Chiave == chiaveSelezionata);
        }
        finally { _sospendiApplicaVistaReport = false; }
        NotificaStatoComandiVista();
    }

    private List<VistaSalvataFiltri> VistePersonali()
    {
        lock (AppConfigService.ConfigSync)
            return (_state.Config.VisteSalvate.GetValueOrDefault(ChiaveVisteSalvateReport) ?? new List<VistaSalvataFiltri>()).ToList();
    }

    // ------------------------------------------------------------------ operazioni (sincrone, usate anche dai test)

    /// <summary>Salva lo stato corrente come vista personale (stesso nome = sostituita) e la seleziona senza riapplicarla.</summary>
    public void SalvaVistaReportPersonale(string nome)
    {
        if (string.IsNullOrWhiteSpace(nome)) return;
        nome = nome.Trim();
        var valori = CatturaVistaReport();
        lock (AppConfigService.ConfigSync)
        {
            if (!_state.Config.VisteSalvate.TryGetValue(ChiaveVisteSalvateReport, out var lista))
            {
                lista = new List<VistaSalvataFiltri>();
                _state.Config.VisteSalvate[ChiaveVisteSalvateReport] = lista;
            }
            lista.RemoveAll(v => v.Nome.Equals(nome, StringComparison.OrdinalIgnoreCase));
            lista.Add(new VistaSalvataFiltri { Nome = nome, Valori = valori });
            _state.ConfigService.Save(_state.Config);
        }
        ApplicaElencoViste(_ultimaLetturaTeam);
        SelezionaSenzaApplicare("personale:" + nome);
    }

    /// <summary>Pubblica nel team: la vista personale selezionata (copia, la personale resta) oppure, senza selezione personale,
    /// lo stato corrente con il nome indicato. Ritorna la vista pubblicata, o null con <see cref="ErroreVisteTeam"/> valorizzato.</summary>
    /// <remarks>Le varianti sincrone eseguono l'I/O in linea solo quando la pagina non lavora in background (test, percorsi
    /// sincroni); i comandi della UI usano le varianti asincrone, con lock e file condiviso su un thread di pool.</remarks>
    public VistaReportCondivisa? PubblicaVistaNelTeam(string nome) => Sincrono(PubblicaVistaNelTeamAsync(nome));

    public bool AggiornaVistaReportTeamSelezionata() => Sincrono(AggiornaVistaReportTeamSelezionataAsync());

    public bool EliminaVista(VoceVistaReport voce) => Sincrono(EliminaVistaAsync(voce));

    private T Sincrono<T>(Task<T> operazione)
    {
        if (_aggiornaInBackground && !operazione.IsCompleted)
            throw new InvalidOperationException("Con aggiornamento in background usare la variante asincrona.");
        return operazione.GetAwaiter().GetResult();
    }

    /// <summary>Esito di un'operazione sul file del team con la rilettura fatta nello stesso lavoro di I/O.</summary>
    private sealed record EsitoOperazioneTeam<T>(T Risultato, LetturaVisteTeam Lettura);

    /// <summary>Applica la rilettura successiva a un'operazione, se nessuna lettura piu' recente e' partita nel frattempo.</summary>
    private bool ApplicaSeAttuale(int generazione, LetturaVisteTeam lettura)
    {
        if (_disposed || generazione != _generazioneViste) return false;
        ApplicaElencoViste(lettura);
        return true;
    }

    /// <summary>Pubblica nel team: la vista personale selezionata (copia, la personale resta) oppure, senza selezione personale,
    /// lo stato corrente con il nome indicato. Valori catturati sul thread UI, scrittura e rilettura fuori. Ritorna la vista
    /// pubblicata, o null con <see cref="ErroreVisteTeam"/> valorizzato.</summary>
    public async Task<VistaReportCondivisa?> PubblicaVistaNelTeamAsync(string nome)
    {
        var personale = VistaReportSelezionata is { DelTeam: false } sel ? sel : null;
        var valori = personale != null ? new Dictionary<string, string?>(personale.Valori) : CatturaVistaReport();
        var generazione = ++_generazioneViste;
        try
        {
            var esito = await EseguiIoVisteAsync(() =>
                new EsitoOperazioneTeam<VistaReportCondivisa>(VisteReportCondiviseService.Pubblica(_state, nome, valori), LeggiVisteTeam()));
            if (ApplicaSeAttuale(generazione, esito.Lettura))
                SelezionaSenzaApplicare("team:" + esito.Risultato.Id.ToString("N"));
            return esito.Risultato;
        }
        catch (Exception ex) when (ErroreGestibileVisteTeam(ex))
        {
            ErroreVisteTeam = string.Format(LocalizationService.Instance.Traduci("VisteReportErrorePubblicaFmt"), ex.Message);
            return null;
        }
    }

    /// <summary>Sostituisce i valori della vista del team selezionata con lo stato corrente (solo autore o Master).</summary>
    public async Task<bool> AggiornaVistaReportTeamSelezionataAsync()
    {
        if (VistaReportSelezionata is not { DelTeam: true, Condivisa: { } condivisa }) return false;
        var valori = CatturaVistaReport();
        var generazione = ++_generazioneViste;
        try
        {
            var esito = await EseguiIoVisteAsync(() =>
                new EsitoOperazioneTeam<VistaReportCondivisa>(VisteReportCondiviseService.Aggiorna(_state, condivisa.Id, valori), LeggiVisteTeam()));
            ApplicaSeAttuale(generazione, esito.Lettura);
            return true;
        }
        catch (Exception ex) when (ErroreGestibileVisteTeam(ex))
        {
            ErroreVisteTeam = string.Format(LocalizationService.Instance.Traduci("VisteReportErroreModificaFmt"), ex.Message);
            return false;
        }
    }

    /// <summary>Elimina la vista (personale: dalla config locale; del team: dal file condiviso, solo autore o Master).</summary>
    public async Task<bool> EliminaVistaAsync(VoceVistaReport voce)
    {
        if (voce.DelTeam)
        {
            var id = voce.Condivisa!.Id;
            var generazione = ++_generazioneViste;
            try
            {
                var esito = await EseguiIoVisteAsync(() =>
                {
                    VisteReportCondiviseService.Elimina(_state, id);
                    return new EsitoOperazioneTeam<bool>(true, LeggiVisteTeam());
                });
                ApplicaSeAttuale(generazione, esito.Lettura);
            }
            catch (Exception ex) when (ErroreGestibileVisteTeam(ex))
            {
                ErroreVisteTeam = string.Format(LocalizationService.Instance.Traduci("VisteReportErroreModificaFmt"), ex.Message);
                return false;
            }
        }
        else
        {
            lock (AppConfigService.ConfigSync)
            {
                if (_state.Config.VisteSalvate.TryGetValue(ChiaveVisteSalvateReport, out var lista))
                    lista.RemoveAll(v => v.Nome.Equals(voce.Nome, StringComparison.OrdinalIgnoreCase));
                _state.ConfigService.Save(_state.Config);
            }
            ApplicaElencoViste(_ultimaLetturaTeam);
        }
        if (string.Equals(LeggiChiavePredefinita(), voce.Chiave, StringComparison.Ordinal)) ImpostaVistaReportPredefinita(null);
        if (VistaReportSelezionata?.Chiave == voce.Chiave) SelezionaSenzaApplicare(null);
        NotificaStatoComandiVista();
        return true;
    }

    /// <summary>Imposta (o con null toglie) la vista predefinita dell'operatore attivo su questo PC.</summary>
    public void ImpostaVistaReportPredefinita(VoceVistaReport? voce)
    {
        ViewStateService.Scrivi(_state, ChiavePredefinitaOperatore(), voce?.Chiave);
        OnPropertyChanged(nameof(VistaReportSelezionataEPredefinita));
        OnPropertyChanged(nameof(TestoVistaReportPredefinita));
    }

    /// <summary>Chiave della vista predefinita dell'operatore attivo ("personale:Nome" / "team:Guid"), null se non impostata.</summary>
    public string? LeggiChiavePredefinita() => ViewStateService.Leggi(_state, ChiavePredefinitaOperatore());

    private string ChiavePredefinitaOperatore() => $"{ChiaveVistaPredefinitaReport}|{_state.Config.OperatoreAttivo}";

    /// <summary>All'apertura: applica la vista predefinita se esiste ancora. Se e' stata eliminata (es. vista del team rimossa da
    /// un collega) restano in silenzio l'ultima selezione automatica e la preferenza, che tornera' valida se la vista ricompare.</summary>
    /// <remarks>In background la lettura del file del team gira su un thread di pool: la predefinita si applica al suo arrivo
    /// (con un proprio giro), solo se nel frattempo l'operatore non ha gia' scelto una vista.</remarks>
    private void ApplicaVistaReportPredefinitaAllApertura()
    {
        try
        {
            var inBackground = _aggiornaInBackground;
            RichiediCaricamentoViste(() =>
            {
                try
                {
                    if (VistaReportSelezionata != null) return;
                    var chiave = LeggiChiavePredefinita();
                    if (string.IsNullOrEmpty(chiave)) return;
                    var voce = VisteReport.FirstOrDefault(v => string.Equals(v.Chiave, chiave, StringComparison.Ordinal));
                    if (voce == null) return;
                    SelezionaSenzaApplicare(voce.Chiave);
                    ApplicaValoriVistaReport(voce.Valori, richiediGiro: inBackground);
                }
                catch (Exception ex) { CrashLogService.Registra("Applicazione vista Report predefinita", ex); }
            });
        }
        catch (Exception ex)
        {
            // Una preferenza di vista non deve mai impedire l'apertura del Report.
            CrashLogService.Registra("Applicazione vista Report predefinita", ex);
        }
    }

    private void SelezionaSenzaApplicare(string? chiave)
    {
        _sospendiApplicaVistaReport = true;
        try { VistaReportSelezionata = chiave == null ? null : VisteReport.FirstOrDefault(v => v.Chiave == chiave); }
        finally { _sospendiApplicaVistaReport = false; }
    }

    private static bool ErroreGestibileVisteTeam(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException or ArgumentException
            or InvalidOperationException;

    // ------------------------------------------------------------------ comandi UI

    private bool PuoEliminareVistaReport() => PuoModificareVistaReportSelezionata;

    [RelayCommand]
    private Task SalvaVistaReport() =>
        ComandoAsincrono.EseguiAsync(async () =>
        {
            var nome = await TextEditService.Modifica(LocalizationService.Instance.Traduci("SalvaVistaTitolo"),
                VistaReportSelezionata is { DelTeam: false } sel ? sel.Nome : "");
            if (!string.IsNullOrWhiteSpace(nome)) SalvaVistaReportPersonale(nome);
        }, "Salvataggio della vista del Report", m => MessaggioErrore = m);

    private bool PuoPubblicareVistaReport() => PuoPubblicareVisteReport;

    [RelayCommand(CanExecute = nameof(PuoPubblicareVistaReport))]
    private Task PubblicaVistaReport() =>
        ComandoAsincrono.EseguiAsync(async () =>
        {
            var proposto = VistaReportSelezionata is { DelTeam: false } sel ? sel.Nome : "";
            var nome = await TextEditService.Modifica(LocalizationService.Instance.Traduci("VisteReportPubblicaTitolo"), proposto);
            if (!string.IsNullOrWhiteSpace(nome)) await PubblicaVistaNelTeamAsync(nome);
        }, "Pubblicazione della vista del Report", m => MessaggioErrore = m);

    private bool PuoAggiornareVistaReportTeam() => VistaReportSelezionata?.DelTeam == true && PuoModificareVistaReportSelezionata;

    [RelayCommand(CanExecute = nameof(PuoAggiornareVistaReportTeam))]
    private Task AggiornaVistaReportTeam() =>
        ComandoAsincrono.EseguiAsync(async () =>
        {
            var voce = VistaReportSelezionata;
            if (voce == null) return;
            if (!await ConfirmService.Chiedi(LocalizationService.Instance.Traduci("VisteReportAggiornaTitoloConferma"),
                    string.Format(LocalizationService.Instance.Traduci("VisteReportAggiornaBodyFmt"), voce.Nome),
                    LocalizationService.Instance.Traduci("VisteReportAggiornaBtn"), LocalizationService.Instance.Traduci("Annulla"))) return;
            await AggiornaVistaReportTeamSelezionataAsync();
        }, "Aggiornamento della vista del Report del team", m => MessaggioErrore = m);

    [RelayCommand(CanExecute = nameof(PuoEliminareVistaReport))]
    private Task EliminaVistaReport() =>
        ComandoAsincrono.EseguiAsync(async () =>
        {
            var voce = VistaReportSelezionata;
            if (voce == null) return;
            if (!await ConfirmService.Chiedi(LocalizationService.Instance.Traduci("EliminaVistaTitoloConferma"),
                    string.Format(LocalizationService.Instance.Traduci("EliminaVistaBodyFmt"), voce.Nome),
                    LocalizationService.Instance.Traduci("Elimina"), LocalizationService.Instance.Traduci("Annulla"))) return;
            await EliminaVistaAsync(voce);
        }, "Eliminazione della vista del Report", m => MessaggioErrore = m);

    private bool PuoAlternarePredefinita() => VistaReportSelezionata != null;

    [RelayCommand(CanExecute = nameof(PuoAlternarePredefinita))]
    private void AlternaVistaReportPredefinita()
    {
        if (VistaReportSelezionata == null) return;
        ImpostaVistaReportPredefinita(VistaReportSelezionataEPredefinita ? null : VistaReportSelezionata);
    }

    [RelayCommand]
    private void RicaricaVisteReport() => RichiediCaricamentoViste();

    // ------------------------------------------------------------------ cattura e applicazione

    /// <summary>Istantanea dello stato corrente della matrice: filtri, assi, ordine degli assi, visualizzazione e layout.</summary>
    public Dictionary<string, string?> CatturaVistaReport()
    {
        var v = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [KVersione] = VersioneVistaReport.ToString(CultureInfo.InvariantCulture),
            [KEcu] = string.IsNullOrEmpty(FiltroEcu) ? null : FiltroEcu,
            [KVeicolo] = string.IsNullOrEmpty(FiltroVeicolo) ? null : FiltroVeicolo,
            [KDataDa] = DataDa?.ToString("O", CultureInfo.InvariantCulture),
            [KDataA] = DataA?.ToString("O", CultureInfo.InvariantCulture),
            [KTemplate] = FiltroMultiSelectSalvataggio.Serializza(FiltroTemplate),
            [KStatiMatrice] = FiltroMultiSelectSalvataggio.Serializza(FiltroStatiMatrice),
            [KStatiNascosti] = _statiNascostiPresentazione.Count == 0
                ? null
                : string.Join(FiltroMultiSelectSalvataggio.SeparatoreValori, _statiNascostiPresentazione.Select(s => s.ToString()).OrderBy(s => s, StringComparer.Ordinal)),
            [KSoloDaDecidere] = SoloCelleConDaDecidere ? "1" : "0",
            [KTempoOperazione] = string.IsNullOrEmpty(TestoFiltroTempoOperazione) ? null : TestoFiltroTempoOperazione,
            [KTempoOperazioneOperatore] = OperatoreFiltroTempoOperazione.ToString(CultureInfo.InvariantCulture),
            [KTempoTotale] = string.IsNullOrEmpty(TestoFiltroTempoTotaleTest) ? null : TestoFiltroTempoTotaleTest,
            [KTempoTotaleOperatore] = OperatoreFiltroTempoTotaleTest.ToString(CultureInfo.InvariantCulture),
            [KCampiX] = JsonSerializer.Serialize(IdCampi(CampiXMatrice)),
            [KCampiY] = JsonSerializer.Serialize(IdCampi(CampiYMatrice)),
            [KModalita] = ModalitaMatrice.ToString(),
            [KPercentualeRighe] = PercentualeRighe ? "1" : "0",
            [KPercentualeColonne] = PercentualeColonne ? "1" : "0",
            [KBaseTempo] = BaseTempo.ToString(),
            [KGruppi] = GruppiCompressiMatrice.Count == 0
                ? null
                : JsonSerializer.Serialize(GruppiCompressiMatrice.OrderBy(g => g, StringComparer.Ordinal).ToList()),
            [KLayout] = JsonSerializer.Serialize(new PreferenzaDimensioniMatrice(2, _larghezzaCellaMatrice, _altezzaRigaMatrice,
                _altezzaViewportPreferitaMatrice, new(_larghezzeColonneMatrice, StringComparer.Ordinal),
                new(_altezzeRigheMatrice, StringComparer.Ordinal))),
        };
        foreach (var custom in FiltriCampiCustomReport)
            if (FiltroMultiSelectSalvataggio.Serializza(custom.Filtro) is { } sel) v[KPrefissoCustom + custom.Chiave] = sel;
        foreach (var filtro in FiltriMatrice)
            if (FiltroMultiSelectSalvataggio.Serializza(filtro.Filtro) is { } sel) v[KPrefissoFiltroMatrice + filtro.Dimensione.Id] = sel;
        // Ordine personale degli assi in uso: e' parte della vista ("ordinamento"); assente = ordine alfabetico.
        foreach (var dimensione in IdCampi(CampiXMatrice).Concat(IdCampi(CampiYMatrice)))
            if (OrdineAssiReportService.Leggi(_state.Config, _state.RuoloAttivo, dimensione) is { Count: > 0 } ordine)
                v[KPrefissoOrdine + dimensione] = JsonSerializer.Serialize(ordine);
        return v;
    }

    /// <summary>Applica una vista scelta nel selettore. Gli elementi non piu' disponibili sono segnalati in <see cref="AvvisoVistaReport"/>.</summary>
    public IReadOnlyList<string> ApplicaVistaReport(VoceVistaReport voce) => ApplicaValoriVistaReport(voce.Valori, richiediGiro: true);

    /// <summary>Applica i valori di una vista in un solo raggruppamento di cambi (un solo giro alla fine, come ReimpostaFiltri).
    /// Valori mancanti = predefinito (vista completa). Campi, filtri e valori che non esistono piu' vengono saltati: ritorna la
    /// loro descrizione, mai un'eccezione per un dato della vista.</summary>
    private IReadOnlyList<string> ApplicaValoriVistaReport(IReadOnlyDictionary<string, string?> v, bool richiediGiro)
    {
        var mancanti = new List<string>();
        string? Val(string k) => v.TryGetValue(k, out var x) ? x : null;

        _refreshInCorso++;
        try
        {
            ApplicaAssiVista(Val(KCampiX), Val(KCampiY), mancanti);

            ModalitaMatrice = Enum.TryParse<ModalitaCellaMatrice>(Val(KModalita), out var modalita) ? modalita : ModalitaCellaMatrice.Percentuale;
            BaseTempo = Enum.TryParse<BaseTempoMatrice>(Val(KBaseTempo), out var baseTempo) ? baseTempo : BaseTempoMatrice.TutteLeEsecuzioni;
            PercentualeRighe = Val(KPercentualeRighe) == "1";
            PercentualeColonne = Val(KPercentualeColonne) == "1";
            var nascosti = FiltroMultiSelectSalvataggio.DeserializzaValori(Val(KStatiNascosti));
            NascondiOkMatrice = nascosti.Contains(nameof(StatoCellaMatrice.Conforme));
            NascondiNokMatrice = nascosti.Contains(nameof(StatoCellaMatrice.NonConforme));
            NascondiDeviazioniMatrice = nascosti.Contains(nameof(StatoCellaMatrice.ConformeConDeviazioni));
            NascondiDaEseguireMatrice = nascosti.Contains(nameof(StatoCellaMatrice.DaEseguire));
            NascondiNonTestatoMatrice = nascosti.Contains(nameof(StatoCellaMatrice.NonTestato));
            NascondiDaDecidereMatrice = nascosti.Contains(nameof(StatoCellaMatrice.DaDecidere));
            NascondiNonRilasciatoMatrice = nascosti.Contains(nameof(StatoCellaMatrice.NonRilasciato));
            SoloCelleConDaDecidere = Val(KSoloDaDecidere) == "1";

            TestoFiltroTempoOperazione = Val(KTempoOperazione) ?? "";
            OperatoreFiltroTempoOperazione = Intero(Val(KTempoOperazioneOperatore));
            TestoFiltroTempoTotaleTest = Val(KTempoTotale) ?? "";
            OperatoreFiltroTempoTotaleTest = Intero(Val(KTempoTotaleOperatore));

            FiltroEcu = ValoreSingolo(Val(KEcu), EcuDisponibili, "MatriceDimEcu", mancanti);
            FiltroVeicolo = ValoreSingolo(Val(KVeicolo), VeicoliDisponibili, "MatriceDimSottoveicolo", mancanti);
            ApplicaDataVista(Val(KDataDa), da: true);
            ApplicaDataVista(Val(KDataA), da: false);

            ApplicaSelezioneVista(FiltroTemplate, Val(KTemplate), LocalizationService.Instance.Traduci("MatriceDimTemplate"), mancanti);
            ApplicaSelezioneVista(FiltroStatiMatrice, Val(KStatiMatrice), "Stato", mancanti);
            foreach (var custom in FiltriCampiCustomReport)
                ApplicaSelezioneVista(custom.Filtro, Val(KPrefissoCustom + custom.Chiave), custom.Etichetta, mancanti);
            foreach (var chiave in v.Keys.Where(k => k.StartsWith(KPrefissoCustom, StringComparison.Ordinal) && !string.IsNullOrEmpty(v[k])))
                if (!FiltriCampiCustomReport.Any(c => string.Equals(KPrefissoCustom + c.Chiave, chiave, StringComparison.OrdinalIgnoreCase)))
                    mancanti.Add(chiave[KPrefissoCustom.Length..]);
            foreach (var filtro in FiltriMatrice)
                ApplicaSelezioneVista(filtro.Filtro, Val(KPrefissoFiltroMatrice + filtro.Dimensione.Id), filtro.Dimensione.Etichetta, mancanti);
            foreach (var chiave in v.Keys.Where(k => k.StartsWith(KPrefissoFiltroMatrice, StringComparison.Ordinal) && !string.IsNullOrEmpty(v[k])))
                if (!FiltriMatrice.Any(f => string.Equals(KPrefissoFiltroMatrice + f.Dimensione.Id, chiave, StringComparison.OrdinalIgnoreCase)))
                    mancanti.Add(chiave[KPrefissoFiltroMatrice.Length..]);

            ApplicaOrdiniVista(v);
            ApplicaGruppiVista(Val(KGruppi));
            ApplicaLayoutVista(Val(KLayout));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException)
        {
            // Difesa: un valore inatteso nella vista non deve interrompere la pagina. Quanto applicato finora resta.
            CrashLogService.Registra("Applicazione vista Report", ex);
            mancanti.Add(ex.Message);
        }
        finally { _refreshInCorso--; }

        _matricePreparata = null;
        _anteprimaDaRigenerare = true;
        _matriceDaRigenerare = true;
        ReimpostaPosizioneMatrice();
        NotificaFiltriAttiviCambiati();
        AvvisoVistaReport = mancanti.Count == 0
            ? null
            : string.Format(LocalizationService.Instance.Traduci("VisteReportApplicataInParteFmt"), string.Join("; ", mancanti.Distinct()));
        if (richiediGiro) RichiediGiro(immediato: true);
        return mancanti;
    }

    private void ApplicaAssiVista(string? grezzoX, string? grezzoY, List<string> mancanti)
    {
        var x = ListaJson(grezzoX);
        var y = ListaJson(grezzoY);
        if (x == null && y == null) return;
        var disponibili = OpzioniDimensioniMatrice.ToDictionary(o => o.Id, StringComparer.OrdinalIgnoreCase);
        var usati = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<DimensioneMatriceOpzione> Risolvi(IEnumerable<string>? ids)
        {
            var risultato = new List<DimensioneMatriceOpzione>();
            foreach (var id in ids ?? Enumerable.Empty<string>())
            {
                if (!usati.Add(id)) continue; // nessun limite di campi per asse (feedback 2026-11-30), solo niente duplicati
                if (disponibili.TryGetValue(id, out var opzione)) risultato.Add(opzione);
                else mancanti.Add(id.StartsWith(DimensioniMatrice.CampoCustomPrefix, StringComparison.OrdinalIgnoreCase)
                    ? id[DimensioniMatrice.CampoCustomPrefix.Length..] : id);
            }
            return risultato;
        }
        var campiX = Risolvi(x);
        var campiY = Risolvi(y);
        // Almeno un campo in tutta la matrice: se nessun campo della vista esiste piu', gli assi correnti restano.
        if (campiX.Count + campiY.Count == 0) return;

        _riallineamentoAssiMatrice = true;
        try
        {
            CampiXMatrice.Clear();
            CampiYMatrice.Clear();
            foreach (var d in campiX) AggiungiCampoMatriceInterno(false, d);
            foreach (var d in campiY) AggiungiCampoMatriceInterno(true, d);
        }
        finally { _riallineamentoAssiMatrice = false; }
        RinumeraCampiMatrice(false);
        RinumeraCampiMatrice(true);
        OnPropertyChanged(nameof(AsseXMatrice));
        OnPropertyChanged(nameof(AsseYMatrice));
        SalvaCampiMatrice();
        GeneraMatrice();
    }

    private void ApplicaOrdiniVista(IReadOnlyDictionary<string, string?> v)
    {
        var cambiato = false;
        foreach (var dimensione in IdCampi(CampiXMatrice).Concat(IdCampi(CampiYMatrice)))
        {
            var ordine = v.TryGetValue(KPrefissoOrdine + dimensione, out var grezzo) ? ListaJson(grezzo) : null;
            cambiato |= OrdineAssiReportService.Imposta(_state.Config, _state.RuoloAttivo, dimensione, ordine is { Count: > 0 } ? ordine : null);
        }
        if (!cambiato) return;
        try { _state.ConfigService.Save(_state.Config); }
        catch (Exception ex) { CrashLogService.Registra("Salvataggio ordine assi da vista report", ex); }
    }

    private void ApplicaGruppiVista(string? grezzo)
    {
        GruppiCompressiMatrice = new HashSet<string>(ListaJson(grezzo) ?? new List<string>(), StringComparer.Ordinal);
        ViewStateService.Scrivi(_state, ChiaveVistaGruppi, GruppiCompressiMatrice.Count == 0
            ? null : JsonSerializer.Serialize(GruppiCompressiMatrice.OrderBy(g => g, StringComparer.Ordinal).ToList()));
    }

    private void ApplicaLayoutVista(string? grezzo)
    {
        if (string.IsNullOrWhiteSpace(grezzo)) return;
        var preferenza = JsonSerializer.Deserialize<PreferenzaDimensioniMatrice>(grezzo);
        if (preferenza is not { Versione: 1 or 2 }) return;
        _larghezzaCellaMatrice = Limita(preferenza.LarghezzaColonna, LarghezzaCellaMatricePredefinita, LarghezzaCellaMatriceMinima, LarghezzaCellaMatriceMassima);
        _altezzaRigaMatrice = Limita(preferenza.AltezzaRiga, AltezzaRigaMatricePredefinita, AltezzaRigaMatriceMinima, AltezzaRigaMatriceMassima);
        _altezzaViewportPreferitaMatrice = Limita(preferenza.AltezzaViewport, AltezzaViewportMatricePredefinita, AltezzaViewportMatriceMinima, AltezzaViewportMatriceMassima);
        _larghezzeColonneMatrice.Clear();
        foreach (var (chiave, larghezza) in preferenza.LarghezzeColonne ?? [])
            if (!string.IsNullOrEmpty(chiave) && double.IsFinite(larghezza))
                _larghezzeColonneMatrice[chiave] = Math.Clamp(larghezza, LarghezzaCellaMatriceMinima, LarghezzaCellaMatriceMassima);
        _altezzeRigheMatrice.Clear();
        foreach (var (chiave, altezza) in preferenza.AltezzeRighe ?? [])
            if (!string.IsNullOrEmpty(chiave) && double.IsFinite(altezza))
                _altezzeRigheMatrice[chiave] = Math.Clamp(altezza, AltezzaRigaMatriceMinima, AltezzaRigaMatriceMassima);
        OnPropertyChanged(nameof(LarghezzaCellaMatrice));
        OnPropertyChanged(nameof(AltezzaRigaMatrice));
        OnPropertyChanged(nameof(AltezzaViewportMatrice));
        SegmentiColonneMatrice = CreaSegmenti(FasceColonneMatrice, righe: false);
        SegmentiRigheMatrice = CreaSegmenti(FasceRigheMatrice, righe: true);
        DimensioniMatriceVersione++;
        AggiornaDimensioniFinestraMatrice(aggiornaCoda: true);
        SalvaDimensioniMatrice();
    }

    private void ApplicaDataVista(string? grezzo, bool da)
    {
        DateTimeOffset? data = DateTimeOffset.TryParse(grezzo, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : null;
        var testo = data?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "";
        // Prima il campo testo (il suo handler riscrive la data con l'ora a mezzanotte), poi la data esatta salvata.
        if (da)
        {
            if (DataDaTesto != testo) DataDaTesto = testo;
            DataDa = data;
        }
        else
        {
            if (DataATesto != testo) DataATesto = testo;
            DataA = data;
        }
    }

    private static string? ValoreSingolo(string? valore, IReadOnlyCollection<string> disponibili, string chiaveEtichetta, List<string> mancanti)
    {
        if (string.IsNullOrEmpty(valore)) return null;
        if (disponibili.Count == 0 || disponibili.Contains(valore, StringComparer.OrdinalIgnoreCase)) return valore;
        mancanti.Add($"{LocalizationService.Instance.Traduci(chiaveEtichetta)}: {valore}");
        return null;
    }

    /// <summary>Riporta la selezione al valore della vista con il minimo di notifiche (ognuna persiste e chiede un giro, qui
    /// raggruppato). I valori non piu' fra le opzioni vengono saltati e segnalati.</summary>
    private static void ApplicaSelezioneVista(FiltroMultiSelect filtro, string? grezzo, string etichetta, List<string> mancanti)
    {
        var valori = FiltroMultiSelectSalvataggio.DeserializzaValori(grezzo);
        var noti = filtro.Opzioni.Select(o => o.Valore).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var assenti = valori.Where(x => !noti.Contains(x)).ToList();
        if (assenti.Count > 0) mancanti.Add($"{etichetta}: {string.Join(", ", assenti)}");

        var voluti = filtro.Opzioni.Where(o => valori.Contains(o.Valore)).Select(o => o.Valore).ToList();
        var attuali = filtro.Selezionati;
        if (attuali.Count == voluti.Count && attuali.All(voluti.Contains)) return;
        if (voluti.Count == 0) { filtro.DeselezionaTutto(); return; }
        if (voluti.Count == 1) { filtro.SelezionaSolo(voluti[0]); return; }
        if (voluti.Count == filtro.Opzioni.Count) { filtro.SelezionaTutto(); return; }
        var insieme = voluti.ToHashSet(StringComparer.Ordinal);
        foreach (var o in filtro.Opzioni.ToList())
        {
            var voluto = insieme.Contains(o.Valore);
            if (o.Selezionato != voluto) o.Selezionato = voluto;
        }
    }

    private static List<string>? ListaJson(string? grezzo)
    {
        if (string.IsNullOrWhiteSpace(grezzo)) return null;
        try { return JsonSerializer.Deserialize<List<string>>(grezzo)?.Where(s => !string.IsNullOrEmpty(s)).ToList(); }
        catch (JsonException) { return null; }
    }

    private static int Intero(string? grezzo) =>
        int.TryParse(grezzo, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
}
