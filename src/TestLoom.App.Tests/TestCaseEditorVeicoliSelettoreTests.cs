using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Bug feedback utente 2026-11-27, punto 5: editor test → gamma intera → rimozione manuale di alcuni veicoli → un
/// veicolo (es. "Defensive") restava o riappariva. Decisione utente: il selettore Veicolo serve solo ad aggiungere e torna
/// sempre vuoto; il principale/contesto si legge dai chip; rimuovere non riaggiunge mai; TestCase.Veicolo e
/// ContestoPredefinito.Veicolo restano coerenti con l'elenco.</summary>
[Collection("Localization")]
public sealed class TestCaseEditorVeicoliSelettoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_VeicoliSelettore_" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private AppState? _state;

    private TestCaseEditorViewModel CreaEditor()
    {
        var state = _state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        state.Master.Veicoli.Save(new List<Veicolo>
        {
            new() { Nome = "Defensive", GammaNome = "GammaProva" },
            new() { Nome = "Alfa", GammaNome = "GammaProva" },
            new() { Nome = "Beta", GammaNome = "GammaProva" },
            new() { Nome = "Fuori", GammaNome = "AltraGamma" },
        });
        state.RicaricaTutto();
        var vm = new TestCaseEditorViewModel(state, testCaseId: null, tornaAllaLista: () => { }, navigaATest: _ => { });
        vm.SceglieTemplateCommand.Execute(vm.TemplatesDisponibili[0]);
        return vm;
    }

    [Fact]
    public void Gamma_PoiRimozioneDiTuttiIVeicoli_NessunVeicoloRestaORiappare()
    {
        var vm = CreaEditor();
        vm.SelezionaGammaCommand.Execute("GammaProva");
        // Catalogo in ordine alfabetico: "Defensive" e' l'ultimo della gamma, quindi diventa il principale per ultimo.
        Assert.Equal(new[] { "Alfa", "Beta", "Defensive" }, vm.TestCase.Veicoli);

        vm.RimuoviVeicoloCommand.Execute("Alfa");
        vm.RimuoviVeicoloCommand.Execute("Beta");
        Assert.Equal("Defensive", vm.TestCase.Veicolo);
        vm.RimuoviVeicoloCommand.Execute("Defensive");

        Assert.Empty(vm.TestCase.Veicoli);
        Assert.Empty(vm.TestCase.VeicoliEffettivi);
        Assert.Equal("", vm.TestCase.Veicolo);
        Assert.Empty(vm.VeicoliSelezionatiVisual);
        Assert.Equal("", vm.VeicoloSelezionato);
        Assert.Equal("", vm.TestCase.ContestoPredefinito.Veicolo);

        // Il veicolo rimosso per ultimo non deve tornare con la prossima aggiunta.
        vm.VeicoloSelezionato = "Fuori";
        Assert.Equal(new[] { "Fuori" }, vm.TestCase.Veicoli);
    }

    [Fact]
    public void SceltaDalSelettore_AggiungeETornaVuoto()
    {
        var vm = CreaEditor();
        vm.VeicoloSelezionato = "Defensive";

        Assert.Equal(new[] { "Defensive" }, vm.TestCase.Veicoli);
        Assert.Equal("Defensive", vm.TestCase.Veicolo);
        Assert.Equal("Defensive", vm.TestCase.ContestoPredefinito.Veicolo);
        Assert.Equal(new[] { "Defensive" }, vm.VeicoliSelezionatiVisual);
        Assert.Equal("", vm.VeicoloSelezionato);
    }

    [Fact]
    public void RimozioneDelPrincipale_DopoGamma_NonLoRiaggiungeEAllineaPrincipaleEContesto()
    {
        var vm = CreaEditor();
        vm.VeicoloSelezionato = "Defensive";
        vm.SelezionaGammaCommand.Execute("GammaProva");

        vm.RimuoviVeicoloCommand.Execute("Defensive");
        // Write-back transitori della ComboBox (null / stringa vuota / valore precedente gia' scelto): mai un dato.
        vm.VeicoloSelezionato = "";
        vm.VeicoloSelezionato = null!;

        Assert.Equal(new[] { "Alfa", "Beta" }, vm.TestCase.Veicoli);
        Assert.DoesNotContain("Defensive", vm.VeicoliSelezionatiVisual);
        Assert.Equal("Alfa", vm.TestCase.Veicolo);
        Assert.Equal("Alfa", vm.TestCase.ContestoPredefinito.Veicolo);
        Assert.Equal("", vm.VeicoloSelezionato);
    }

    [Fact]
    public void RimozioneDiUnSecondario_NonCambiaPrincipaleNeContesto()
    {
        var vm = CreaEditor();
        vm.SelezionaGammaCommand.Execute("GammaProva");
        Assert.Equal("Alfa", vm.TestCase.ContestoPredefinito.Veicolo);

        vm.RimuoviVeicoloCommand.Execute("Beta");

        Assert.Equal(new[] { "Alfa", "Defensive" }, vm.TestCase.Veicoli);
        Assert.Equal("Alfa", vm.TestCase.Veicolo);
        Assert.Equal("Alfa", vm.TestCase.ContestoPredefinito.Veicolo);
        Assert.Equal("", vm.VeicoloSelezionato);
    }

    [Fact]
    public void RicaricaPeriodica_LasciaIlSelettoreVuotoSenzaToccareIVeicoli()
    {
        var vm = CreaEditor();
        vm.SelezionaGammaCommand.Execute("GammaProva");
        vm.RimuoviVeicoloCommand.Execute("Defensive");
        vm.ModificheNonSalvate = false;

        _state!.RicaricaTutto();

        Assert.Equal(new[] { "Alfa", "Beta" }, vm.TestCase.Veicoli);
        Assert.False(vm.ModificheNonSalvate);
        Assert.Equal("", vm.VeicoloSelezionato);
    }
}
