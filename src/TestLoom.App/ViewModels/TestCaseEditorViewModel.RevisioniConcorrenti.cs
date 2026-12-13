using CommunityToolkit.Mvvm.Input;
using TestLoom.App.Services;

namespace TestLoom.App.ViewModels;

/// <summary>Avviso e unione delle revisioni aggiunte in parallelo da due postazioni (vedi <see cref="RevisioniConcorrenti"/>).</summary>
public partial class TestCaseEditorViewModel
{
    public string AvvisoRevisioniConcorrenti => IsNew ? "" : RevisioniConcorrenti.Avviso(TestCase) ?? "";
    public bool MostraAvvisoRevisioniConcorrenti => AvvisoRevisioniConcorrenti.Length > 0;

    [RelayCommand]
    private Task UnisciRevisioniConcorrenti() => ComandoAsincrono.EseguiAsync(async () =>
    {
        if (_disposto || !PuoModificare || SalvataggioInCorso) return;
        if (ModificheNonSalvate)
        {
            ErroriValidazione = new List<string> { LocalizationService.Instance.Traduci("RevConcorrentiSalvaPrima") };
            return;
        }
        try
        {
            var salvato = await RevisioniConcorrenti.ProponiAsync(_state.TestCases, _state.Locks, TestCase, _state.Config.OperatoreAttivo,
                lockGiaPosseduto: InModifica);
            if (salvato == null || _disposto) return;
            _state.RegistraAudit("UnioneRevisioniConcorrenti", salvato.Id, $"rev={salvato.Esecuzioni.Count}; uid={salvato.Uid:N}");
            ApplicaMergeNelForm(salvato, salvato);
            CaricaPannelloAnomalie();
            ModificheNonSalvate = false;
        }
        catch (TestInModificaException ex)
        {
            ErroriValidazione = new List<string> { string.Format(LocalizationService.Instance.Traduci("RevConcorrentiBloccatoFmt"), ex.TestId, ex.Operatore) };
        }
        catch (ConflittoRevisioneException)
        {
            ErroriValidazione = new List<string> { LocalizationService.Instance.Traduci("RevConcorrentiCambiato") };
        }
        OnPropertyChanged(nameof(AvvisoRevisioniConcorrenti));
        OnPropertyChanged(nameof(MostraAvvisoRevisioniConcorrenti));
    }, "Unione revisioni concorrenti", m => ErroriValidazione = new List<string> { m });
}
