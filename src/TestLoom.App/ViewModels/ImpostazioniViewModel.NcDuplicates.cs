using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestLoom.App.Services;

namespace TestLoom.App.ViewModels;

public partial class ImpostazioniViewModel
{
    [ObservableProperty] private bool rinumerazioneNcInCorso;

    public bool PuoRinumerareNcDuplicate =>
        _state.CartellaValida && _state.EMaster && _state.PuoScrivere && !RinumerazioneNcInCorso;

    partial void OnRinumerazioneNcInCorsoChanged(bool value) => OnPropertyChanged(nameof(PuoRinumerareNcDuplicate));

    [RelayCommand]
    private Task RinumeraNcDuplicate() =>
        ComandoAsincrono.EseguiAsync(RinumeraNcDuplicateCoreAsync, "Rinumerazione anomalie con ID duplicato", m => MessaggioErrore = m);

    private async Task RinumeraNcDuplicateCoreAsync()
    {
        if (!PuoRinumerareNcDuplicate) return;
        RinumerazioneNcInCorso = true;
        Messaggio = null;
        MessaggioErrore = null;
        var loc = LocalizationService.Instance;
        try
        {
            var paths = _state.Paths;
            var piano = await Task.Run(() => NcDuplicateIdService.Analyze(paths));
            if (piano.Items.Count == 0)
            {
                Messaggio = string.Format(loc.Traduci("NcDuplicateNessunaFmt"), piano.Skipped);
                return;
            }
            var elenco = string.Join("\n", piano.Items.Select(i => $"- {i.OldId} ({string.Join(", ", i.Files.Select(Path.GetFileName))})"));
            var backup = PolarionLocalArchive.NewDirectory(WorkspaceLocalPaths.GetWorkspaceDirectory(paths.Root));
            if (!await ConfirmService.Chiedi(loc.Traduci("NcDuplicateTitolo"),
                    string.Format(loc.Traduci("NcDuplicateConfermaFmt"), piano.Items.Count, elenco, piano.Skipped, backup),
                    loc.Traduci("ConfermaSemplice"), loc.Traduci("Annulla")))
                return;
            var esito = await Task.Run(() => NcDuplicateIdService.Apply(_state, piano, backup));
            _state.RicaricaTutto();
            _state.NotificaDatiRicaricati();
            Messaggio = string.Format(loc.Traduci("NcDuplicateFatteFmt"),
                string.Join(", ", esito.Renumbered.Select(r => $"{r.OldId} -> {r.NewId}")), esito.Errors);
            _onCambiato();
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Rinumerazione anomalie con ID duplicato", ex);
            MessaggioErrore = string.Format(loc.Traduci("StorageManutenzioneFallitaFmt"), ex.Message);
        }
        finally { RinumerazioneNcInCorso = false; }
    }
}
