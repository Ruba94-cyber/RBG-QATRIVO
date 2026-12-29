using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestLoom.App.Services;

namespace TestLoom.App.ViewModels;

/// <summary>Una voce di catalogo master con piu' versioni concorrenti (card "Conflitti nei cataloghi master").</summary>
public sealed class MasterConflittoRiga
{
    public MasterConflittoRiga(PhaseDMasterConflitto conflitto)
    {
        Conflitto = conflitto;
        Versioni = conflitto.Versioni.Select(v => new MasterConflittoVersioneRiga(conflitto, v)).ToList();
    }

    public PhaseDMasterConflitto Conflitto { get; }
    public IReadOnlyList<MasterConflittoVersioneRiga> Versioni { get; }

    public string Titolo => $"{Conflitto.Catalogo} · " + (string.IsNullOrWhiteSpace(Conflitto.BusinessKey)
        ? LocalizationService.Instance.Scegli("voce ", "entry ", "entrée ") + Conflitto.EntityUid.ToString("N")[..8]
        : Conflitto.BusinessKey);

    public string Riepilogo => string.Format(LocalizationService.Instance.Scegli(
        "{0} versioni diverse della stessa voce. Finché un Master non sceglie vale la più recente; le altre voci del catalogo funzionano normalmente.",
        "{0} different versions of the same entry. Until a Master chooses, the most recent one applies; the other catalog entries work normally.",
        "{0} versions différentes de la même entrée. Tant qu'un Master ne choisit pas, la plus récente s'applique ; les autres entrées du catalogue fonctionnent normalement."),
        Conflitto.Versioni.Count);
}

/// <summary>Una versione concorrente di una voce: data, campi diversi e pulsante "Usa questa versione".</summary>
public sealed class MasterConflittoVersioneRiga
{
    public MasterConflittoVersioneRiga(PhaseDMasterConflitto conflitto, PhaseDMasterConflittoVersione versione)
    {
        Conflitto = conflitto;
        Versione = versione;
    }

    public PhaseDMasterConflitto Conflitto { get; }
    public PhaseDMasterConflittoVersione Versione { get; }

    public string Sha8 => Versione.VersionId.Length >= 8 ? Versione.VersionId[..8] : Versione.VersionId;
    public string AutomationId => $"MasterConflict_Usa_{Sha8}_Button";

    public bool Elimina => Versione.Operazione == PhaseDMasterMutationOperation.Delete;
    public string PulsanteTesto => LocalizationService.Instance.Traduci(Elimina ? "MasterConflittoEliminaVoceBtn" : "ImpUsaQuestaVersione");
    public string Titolo => Versione.Operazione == PhaseDMasterMutationOperation.Delete ? LocalizationService.Instance.Traduci("MasterConflittoEliminazioneTitolo") : LocalizationService.Instance.Traduci("MasterConflittoModificaTitolo");

    public string Dettaglio
    {
        get
        {
            var parti = new List<string> { Versione.TimestampUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss") };
            if (Versione.CampiDiversi.Count > 0) parti.Add(LocalizationService.Instance.Traduci("MasterConflittoCampiDiversiPrefisso") + string.Join(", ", Versione.CampiDiversi));
            if (Versione.Visualizzata) parti.Add(LocalizationService.Instance.Traduci("MasterConflittoMostrataOraTesto"));
            return string.Join(" · ", parti);
        }
    }
}

public partial class ImpostazioniViewModel
{
    [ObservableProperty] private IReadOnlyList<MasterConflittoRiga> conflittiMaster = Array.Empty<MasterConflittoRiga>();
    [ObservableProperty] private bool risoluzioneConflittoMasterInCorso;

    public bool HaConflittiMaster => ConflittiMaster.Count > 0;
    public bool PuoRisolvereConflittoMaster => _state.EMaster && _state.PuoScrivere && !RisoluzioneConflittoMasterInCorso;

    partial void OnConflittiMasterChanged(IReadOnlyList<MasterConflittoRiga> value) => OnPropertyChanged(nameof(HaConflittiMaster));

    partial void OnRisoluzioneConflittoMasterInCorsoChanged(bool value) => OnPropertyChanged(nameof(PuoRisolvereConflittoMaster));

    [RelayCommand]
    private async Task AggiornaConflittiMaster() => await CaricaConflittiMasterAsync();

    /// <summary>Legge l'elenco dei conflitti fuori dal thread UI. Non lancia: l'errore va in MessaggioErrore.</summary>
    private async Task CaricaConflittiMasterAsync()
    {
        if (!_state.CartellaValida)
        {
            ConflittiMaster = Array.Empty<MasterConflittoRiga>();
            VerificaMaster = StatoVerificaConflitti.Completata;
            return;
        }
        var radice = _state.Paths.Root;
        try
        {
            var elenco = await Task.Run(() => PhaseDMasterConflictResolver.Elenca(radice));
            ConflittiMaster = elenco.Select(c => new MasterConflittoRiga(c)).ToList();
            VerificaMaster = StatoVerificaConflitti.Completata;
        }
        catch (Exception ex)
        {
            VerificaMaster = StatoVerificaConflitti.Fallita;
            CrashLogService.Registra("Aggiornamento conflitti cataloghi master", ex);
            MessaggioErrore = string.Format(LocalizationService.Instance.Traduci("MasterConflittoAggiornamentoFallitoFmt"), ex.Message);
        }
    }

    /// <summary>Per ogni versione scartata, i campi con il valore che resta e quello che si perde.</summary>
    internal static string DescriviPerditaMaster(string radice, PhaseDMasterConflitto conflitto, string versionId)
    {
        var versioni = PhaseDMasterConflictResolver.CaricaVersioni(radice, conflitto.Catalogo, conflitto.EntityUid);
        var tenuta = versioni.FirstOrDefault(v => v.VersionId == versionId);
        if (tenuta == null) return GuidaDecisioni.NonConfrontabile;
        return string.Join("\n", versioni.Where(v => v.VersionId != versionId).Select(v =>
            string.Format(Tx("Versione del {0:dd/MM/yyyy HH:mm}:", "Version of {0:dd/MM/yyyy HH:mm}:", "Version du {0:dd/MM/yyyy HH:mm} :"), v.TimestampUtc.ToLocalTime()) + "\n" +
            (v.Operazione == PhaseDMasterMutationOperation.Delete
                ? Tx("• L'eliminazione richiesta non viene eseguita: la voce resta.", "• The requested deletion is not carried out: the entry stays.", "• La suppression demandée n'est pas effectuée : l'entrée reste.")
                : GuidaDecisioni.CampiPersi(RecordMergeKind.Generico, tenuta.PayloadUtf8, v.PayloadUtf8))));
    }

    [RelayCommand]
    private Task UsaVersioneConflittoMaster(MasterConflittoVersioneRiga? riga) =>
        ComandoAsincrono.EseguiAsync(() => UsaVersioneConflittoMasterCoreAsync(riga), "Uso della versione in conflitto dell'anagrafica", m => MessaggioErrore = m);

    private async Task UsaVersioneConflittoMasterCoreAsync(MasterConflittoVersioneRiga? riga)
    {
        if (riga == null || !PuoRisolvereConflittoMaster) return;
        var conflitto = riga.Conflitto;
        var versione = riga.Versione;
        var nome = new MasterConflittoRiga(conflitto).Titolo;
        var radice = _state.Paths.Root;
        var perdita = riga.Elimina
            ? LocalizationService.Instance.Traduci("MasterConflittoEliminaPerditaMsg")
            : await Task.Run(() => DescriviPerditaMaster(radice, conflitto, versione.VersionId));
        if (!await ConfirmService.Chiedi(riga.PulsanteTesto,
                GuidaDecisioni.Componi(string.Format(LocalizationService.Instance.Traduci(riga.Elimina ? "MasterConflittoAzioneEliminaTesto" : "MasterConflittoAzioneUsaTesto"),
                        nome, versione.TimestampUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm")),
                    perdita, GuidaDecisioni.IndietroVersioneScartata, riga.Elimina ? null : GuidaDecisioni.ConsiglioConfronta),
                riga.PulsanteTesto, LocalizationService.Instance.Traduci("Annulla")))
            return;

        RisoluzioneConflittoMasterInCorso = true;
        Messaggio = null;
        MessaggioErrore = null;
        try
        {
            var paths = _state.Paths;
            var operatore = _state.Config.OperatoreAttivo;
            var isMaster = _state.EMaster;
            var esito = await Task.Run(() =>
            {
                var risoluzione = PhaseDMasterConflictResolver.Risolvi(
                    paths, conflitto.Catalogo, conflitto.EntityUid, versione.VersionId, operatore, isMaster);
                _state.RegistraAudit("RisoluzioneConflittoMaster", $"{conflitto.Catalogo}/{conflitto.BusinessKey}",
                    $"uid={conflitto.EntityUid:N}; scelta={riga.Sha8}; operazione={risoluzione.Operazione}; mutation={risoluzione.MutationId:N}");
                return risoluzione;
            });
            _state.RicaricaTutto();
            _state.NotificaDatiRicaricati();
            Messaggio = esito.Operazione == PhaseDMasterMutationOperation.Delete
                ? LocalizationService.Instance.Traduci("MasterConflittoSceltaEliminataMsg")
                : LocalizationService.Instance.Traduci("MasterConflittoSceltaVersioneMsg");
            await CaricaConflittiMasterAsync();
            _onCambiato();
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Risoluzione conflitto cataloghi master", ex);
            MessaggioErrore = string.Format(LocalizationService.Instance.Traduci("RisoluzioneNonEseguitaFmt"), ex.Message);
        }
        finally
        {
            RisoluzioneConflittoMasterInCorso = false;
            OnPropertyChanged(nameof(PuoRisolvereConflittoMaster));
        }
    }
}
