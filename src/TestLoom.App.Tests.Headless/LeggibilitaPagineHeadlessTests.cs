using Avalonia.Controls;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Difetti di leggibilita' visti nel giro completo delle pagine (7.13.0): testo della voce attiva, colonne con data,
/// tabella WU a meta' larghezza, nomi interni nei menu, singolari.</summary>
[Collection("LayoutHeadless")]
public class LeggibilitaPagineHeadlessTests
{
    [Fact]
    public void ConteggioDoppioni_UsaIlSingolarePerUno()
    {
        var loc = LocalizationService.Instance;
        var prima = loc.Lingua;
        try
        {
            loc.Lingua = "it";
            string Testo(int n) => (string)LocalizedCountConverter.Instance.Convert(new object?[] { n }, typeof(string), "WuPossibiliDoppioniFmt",
                System.Globalization.CultureInfo.InvariantCulture)!;
            Assert.Equal("1 possibile doppione", Testo(1));
            Assert.Equal("2 possibili doppioni", Testo(2));
        }
        finally { loc.Lingua = prima; }
    }

    [Fact]
    public void BrowserPolarion_MostraIlNomeNonIlTipoInterno() =>
        Assert.Equal("Microsoft Edge", new ImpostazioniViewModel.OpzioneBrowser("edge", "Microsoft Edge").ToString());

    [Theory]
    [InlineData(CampiSistema.Matricola)]
    [InlineData(CampiSistema.BaselineSw)]
    [InlineData(CampiSistema.BaselineHw)]
    public void TipoTest_NonFinisceSottoIlCampoMessoPerPrimoNelTemplate(string primo) => LayoutHeadlessSessione.Esegui(() =>
    {
        using var fixture = LayoutHeadlessMisure.CreaFixtureEditor();
        var vm = new TestCaseEditorViewModel(fixture.State, LayoutHeadlessMisure.IdTestLayout, () => { }, _ => { });
        var ricalcola = typeof(TestCaseEditorViewModel).GetMethod("RicalcolaOrdineCampiClassici",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var chiavi = new[] { CampiSistema.Veicolo, CampiSistema.Componente, CampiSistema.Matricola, CampiSistema.BaselineSw, CampiSistema.BaselineHw };
        var template = vm.TemplateCorrente!;
        template.CampiClassiciDettagliRiordinati = true;
        // Tutti i campi nella stessa sezione, quello in prova per primo.
        template.CampiPianificazione = chiavi.OrderBy(c => c == primo ? 0 : 1)
            .Select((c, i) => new CampoTemplate { Tipo = TipoCampoTemplate.CampoSistema, CampoSistemaChiave = c, Ordine = i }).ToList();
        ricalcola.Invoke(vm, null);

        var celle = new[]
        {
            (vm.RigaTipoTest, vm.ColonnaTipoTest), (vm.RigaVin, vm.ColonnaVin),
            (vm.RigaBaselineSw, vm.ColonnaBaselineSw), (vm.RigaBaselineHw, vm.ColonnaBaselineHw),
        };
        Assert.Equal((0, 0), celle[0]);
        Assert.Equal((0, 1), primo == CampiSistema.Matricola ? celle[1] : primo == CampiSistema.BaselineSw ? celle[2] : celle[3]);
        Assert.Equal(celle.Length, celle.Distinct().Count());
    });
}
