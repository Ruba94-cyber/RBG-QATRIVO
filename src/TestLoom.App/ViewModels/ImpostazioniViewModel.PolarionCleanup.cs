using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestLoom.App.Services;

namespace TestLoom.App.ViewModels;

public partial class ImpostazioniViewModel
{
    [ObservableProperty] private bool puliziaCopiePolarionInCorso;

    public bool PuoPulireCopiePolarion => _state.CartellaValida && _state.PuoScrivere && !PuliziaCopiePolarionInCorso;

    partial void OnPuliziaCopiePolarionInCorsoChanged(bool value) => OnPropertyChanged(nameof(PuoPulireCopiePolarion));

    [RelayCommand]
    private Task PulisciCopiePolarion() =>
        ComandoAsincrono.EseguiAsync(PulisciCopiePolarionCoreAsync, "Pulizia copie di conflitto Ticketing", m => MessaggioErrore = m);

    /// <summary>Preview with count, explicit confirmation, then move to a local backup.</summary>
    private async Task PulisciCopiePolarionCoreAsync()
    {
        if (!PuoPulireCopiePolarion) return;
        PuliziaCopiePolarionInCorso = true;
        Messaggio = null;
        MessaggioErrore = null;
        var loc = LocalizationService.Instance;
        try
        {
            var paths = _state.Paths;
            var piano = await Task.Run(() => PolarionConflictCleanupService.Analyze(paths));
            if (piano.Files.Count == 0)
            {
                Messaggio = string.Format(loc.Traduci("PolarionCopieNessunaFmt"), piano.Skipped);
                return;
            }
            var backup = PolarionLocalArchive.NewDirectory(WorkspaceLocalPaths.GetWorkspaceDirectory(paths.Root));
            if (!await ConfirmService.Chiedi(loc.Traduci("PolarionCopieTitolo"),
                    string.Format(loc.Traduci("PolarionCopieConfermaFmt"), piano.Files.Count, piano.Skipped, backup),
                    loc.Traduci("ConfermaSemplice"), loc.Traduci("Annulla")))
                return;
            var esito = await Task.Run(() => PolarionConflictCleanupService.Apply(paths, piano, backup));
            Messaggio = string.Format(loc.Traduci("PolarionCopieSpostateFmt"), esito.Moved, esito.Errors, backup);
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Pulizia copie di conflitto Ticketing", ex);
            MessaggioErrore = string.Format(loc.Traduci("StorageManutenzioneFallitaFmt"), ex.Message);
        }
        finally { PuliziaCopiePolarionInCorso = false; }
    }
}
