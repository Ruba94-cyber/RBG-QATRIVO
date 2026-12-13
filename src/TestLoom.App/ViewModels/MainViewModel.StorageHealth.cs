using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TestLoom.App.Services;

namespace TestLoom.App.ViewModels;

/// <summary>
/// Chip di stato operativo nella sidebar. Legge solo l'ultima fotografia di <see cref="StorageHealthService"/> (memoria):
/// nessun I/O sul thread UI. Il servizio gira in background ogni 30 s e su eventi (errore I/O, ritorno della cartella).
/// </summary>
public partial class MainViewModel
{
    [ObservableProperty] private bool mostraChipSalute;
    [ObservableProperty] private string testoChipSalute = "";
    [ObservableProperty] private string tooltipChipSalute = "";
    [ObservableProperty] private IBrush sfondoChipSalute = Brushes.Gray;

    [ObservableProperty] private bool mostraAvvisoInterrotto;
    [ObservableProperty] private string testoAvvisoInterrotto = "";
    [ObservableProperty] private bool mostraGuidaIncidente;

    private StorageHealthService? _salute;
    private string? _radiceSalute;

    /// <summary>Servizio dello stato operativo (per la finestra di diagnostica).</summary>
    public StorageHealthService? SaluteStorage => _salute;

    /// <summary>Stato applicativo per le azioni di diagnostica Master (backup/esportazione).</summary>
    internal AppState StatoApplicativo => _state;

    private void AvviaSaluteStorage()
    {
        _salute = new StorageHealthService(() =>
        {
            if (!_state.InizializzazioneWorkspaceCompletata || _state.Paths == null || string.IsNullOrWhiteSpace(_state.Paths.Root)) return null;
            return new StorageHealthSource(_state.Paths.Root, ElencaEntitaInConflitto, () => UltimoBackupNoto(),
                () => _state.CodaModificheLocali?.AttentionCount ?? 0);
        });
        _salute.Changed += s => Dispatcher.UIThread.Post(() => AggiornaChipSalute(s));
        StorageHealthService.Current = _salute;
        StorageHealthService.DiagnosticState = _state;
        WorkflowTransactionService.OperatorNameProvider = () => _state.OperatoreCorrente?.Nome;
        _salute.Start();
        AggiornaChipSalute(_salute.Latest);
    }

    private IReadOnlyList<string> ElencaEntitaInConflitto()
    {
        var elenco = new List<string>();
        try
        {
            foreach (var f in _state.TestCases.JournalForks) elenco.Add(f.EntityId);
            if (_state.RecordJournal != null)
                foreach (var f in _state.RecordJournal.OpenForks) elenco.Add(f.EntityId);
        }
        catch { /* snapshot in memoria in aggiornamento: nessun conflitto nuovo segnalato in questo giro */ }
        return elenco.Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private DateTime? UltimoBackupNoto()
    {
        var b = _state.BackupGiornalieroStato;
        return b.State == DailyBackupState.Completato ? b.AggiornatoUtc : null;
    }

    /// <summary>"Ho capito": chiude su questo PC l'avviso di un salvataggio altrui gia' sistemato (visibile solo se non resta nulla da attendere).</summary>
    public bool PuoSegnareAvvisoCapito => _puoSegnareAvvisoCapito;
    private bool _puoSegnareAvvisoCapito;
    public void SegnaAvvisoCapito() => _salute?.MarkResolvedNoticesRead();

    private void AggiornaChipSalute(StorageHealthSnapshot s)
    {
        var soloRisolti = s.Abandoned.Count > 0 && s.Abandoned.All(n => n.Resolved);
        if (_puoSegnareAvvisoCapito != soloRisolti) { _puoSegnareAvvisoCapito = soloRisolti; OnPropertyChanged(nameof(PuoSegnareAvvisoCapito)); }
        var verificato = s.CheckedUtc != default;
        MostraChipSalute = _state.InizializzazioneWorkspaceCompletata;
        TestoChipSalute = StorageHealthText.StateLabel(s.State.State, verificato) +
                          (s.State.State == OperationalState.ConflictDetected ? $" ({s.State.AffectedEntities.Count})" : "");
        TooltipChipSalute = StorageHealthText.Tooltip(s);
        SfondoChipSalute = Brush.Parse(StorageHealthText.ChipColorHex(s.State.State));
        TestoAvvisoInterrotto = StorageHealthText.AbandonedBanner(s);
        MostraAvvisoInterrotto = _state.InizializzazioneWorkspaceCompletata && TestoAvvisoInterrotto.Length > 0;
        MostraGuidaIncidente = _state.InizializzazioneWorkspaceCompletata && s.NeedsIncidentGuide;
    }

    /// <summary>Chiamato dal giro periodico del banner: se la radice e' cambiata (apertura o cambio workspace) lancia la verifica di avvio.</summary>
    private void SaluteStorageSuAggiornamento()
    {
        var radice = _state.InizializzazioneWorkspaceCompletata ? _state.Paths?.Root : null;
        if (radice == null || string.Equals(radice, _radiceSalute, StringComparison.OrdinalIgnoreCase)) return;
        _radiceSalute = radice;
        _ = _salute?.RunAsync("apertura-workspace");
    }

    private void DisponiSaluteStorage()
    {
        _salute?.Dispose();
        _salute = null;
    }
}
