using CommunityToolkit.Mvvm.Input;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.ViewModels;

/// <summary>Riga di un Test con revisioni concorrenti ancora da unire.</summary>
public sealed record RevisioniConcorrentiRiga(TestCase Test)
{
    public string TestId => Test.Id;
    public string Riepilogo => RevisioniConcorrenti.Avviso(Test) ?? "";
}

public partial class ImpostazioniViewModel
{
    public IReadOnlyList<RevisioniConcorrentiRiga> TestConRevisioniConcorrenti => _state.CartellaValida
        ? _state.TestCases.GetAllOrdinatiPerId().Where(t => RevisioniConcorrenti.Aperte(t).Count > 0)
            .Select(t => new RevisioniConcorrentiRiga(t)).ToList()
        : Array.Empty<RevisioniConcorrentiRiga>();
    public bool HaRevisioniConcorrenti => TestConRevisioniConcorrenti.Count > 0;

    [RelayCommand]
    private Task UnisciRevisioni(RevisioniConcorrentiRiga? riga) => ComandoAsincrono.EseguiAsync(async () =>
    {
        if (riga == null || !_state.PuoScrivere) return;
        try
        {
            var salvato = await RevisioniConcorrenti.ProponiAsync(_state.TestCases, _state.Locks, riga.Test, _state.Config.OperatoreAttivo);
            if (salvato == null) return;
            _state.RegistraAudit("UnioneRevisioniConcorrenti", salvato.Id, $"rev={salvato.Esecuzioni.Count}; uid={salvato.Uid:N}");
            _state.NotificaDatiRicaricati();
            _onCambiato();
            Messaggio = string.Format(LocalizationService.Instance.Traduci("RevConcorrentiUniteFmt"), salvato.Id, salvato.Esecuzioni.Count);
        }
        catch (TestInModificaException ex)
        {
            MessaggioErrore = string.Format(LocalizationService.Instance.Traduci("RevConcorrentiBloccatoFmt"), ex.TestId, ex.Operatore);
        }
        catch (ConflittoRevisioneException)
        {
            MessaggioErrore = LocalizationService.Instance.Traduci("RevConcorrentiCambiato");
        }
        finally { NotificaRevisioniConcorrentiProperties(); }
    }, "Unione revisioni concorrenti", m => MessaggioErrore = m);

    private void NotificaRevisioniConcorrentiProperties()
    {
        OnPropertyChanged(nameof(TestConRevisioniConcorrenti));
        OnPropertyChanged(nameof(HaRevisioniConcorrenti));
    }
}
