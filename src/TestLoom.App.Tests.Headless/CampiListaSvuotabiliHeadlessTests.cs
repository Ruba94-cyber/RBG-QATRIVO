using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;
using static TestLoom.App.Tests.LayoutHeadlessMisure;

namespace TestLoom.App.Tests;

/// <summary>Segnalazione utente 2026-11-27: "se seleziono un campo personalizzato ad esempio Panasonic FG-Z3 da un elenco non mi
/// e' piu' possibile toglierlo". Ogni campo Lista (ComboBox fino a 10 opzioni, picker oltre) ha in modifica un "✕" che lo svuota
/// (valore assente, non "—"); in sola lettura il "✕" non e' attivo.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public sealed class CampiListaSvuotabiliHeadlessTests
{
    private const string Strumento = "CaptureTool";

    private static List<T> PerId<T>(Avalonia.Visual radice, string id) where T : Control =>
        radice.GetVisualDescendants().OfType<T>().Where(c => AutomationProperties.GetAutomationId(c) == id).ToList();

    private static void Configura(FixtureEditor fixture)
    {
        var strumenti = fixture.State.Master.Strumenti.Load();
        var s = strumenti.SingleOrDefault(x => x.Nome == Strumento);
        if (s == null) { s = new StrumentoDiagnostico { Nome = Strumento }; strumenti.Add(s); }
        s.Campi =
        [
            new DefinizioneCampoStrumento { Nome = "Tablet", Tipo = TipoCampoStrumento.Lista, OpzioniLista = ["Panasonic FG-Z3", "Getac F110"], Ambito = TipoAmbitoCampo.PerOperazione, Ordine = 1 },
            new DefinizioneCampoStrumento { Nome = "Modello", Tipo = TipoCampoStrumento.Lista, OpzioniLista = Enumerable.Range(1, 12).Select(i => $"M{i:00}").ToList(), Ambito = TipoAmbitoCampo.PerOperazione, Ordine = 2 },
        ];
        fixture.State.Master.Strumenti.Save(strumenti);
        var test = fixture.State.TestCases.GetById(IdTestLayout)!;
        test.StrumentiUsati.Add(Strumento);
        test.Esecuzioni[^1].Dettagli = new DettagliTestSnapshot { StrumentiUsati = [Strumento] };
        var prima = test.Esecuzioni[^1].Condizioni.Single(c => c.Uid == fixture.Prima);
        prima.ValoriStrumenti[$"{Strumento}::Tablet"] = "Panasonic FG-Z3";
        prima.ValoriStrumenti[$"{Strumento}::Modello"] = "M11";
        fixture.State.TestCases.Save(test, isNew: false);
    }

    [Fact]
    public void CampoLista_InModifica_SiSvuotaConLaX_InSolaLetturaNo() => LayoutHeadlessSessione.Esegui(() =>
    {
        LocalizationService.Instance.Lingua = "it";
        using var fixture = CreaFixtureEditor();
        Configura(fixture);
        var vm = new TestCaseEditorViewModel(fixture.State, IdTestLayout, () => { }, _ => { }) { ModoEditorRapido = false };
        var pagina = new TestCaseEditorView { DataContext = vm };
        var finestra = MostraInSidebar(pagina, 1280, 900);
        try
        {
            LayoutHeadlessSessione.Assesta(finestra);
            // Sola lettura: il riquadro della prima operazione e' aperto (compilato), la X c'e' ma non e' attiva.
            var xLettura = PerId<Button>(pagina, "Editor_Campo_Tablet_Cancella");
            Assert.NotEmpty(xLettura);
            Assert.All(xLettura, b => Assert.False(b.IsEffectivelyEnabled));

            LayoutHeadlessSessione.AttendiComando(vm.IniziaModificaCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            var condizione = vm.RevisioneCorrente!.Condizioni.Single(c => c.Uid == fixture.Prima);
            condizione.ParametriAperti = true;
            LayoutHeadlessSessione.Assesta(finestra);
            vm.ModificheNonSalvate = false;

            // ComboBox (<= 10 opzioni)
            var combo = Assert.Single(PerId<ComboBox>(pagina, "Editor_Campo_Tablet"));
            Assert.Equal("Panasonic FG-Z3", combo.SelectedItem);
            var x = Assert.Single(PerId<Button>(pagina, "Editor_Campo_Tablet_Cancella"));
            Assert.True(x.IsEffectivelyEnabled && x.IsEffectivelyVisible);
            x.Command!.Execute(x.CommandParameter);
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.False(condizione.ValoriStrumenti.ContainsKey($"{Strumento}::Tablet"));   // assente, non "—" ne' stringa vuota
            Assert.Null(combo.SelectedItem);
            Assert.True(vm.ModificheNonSalvate);
            Assert.False(x.IsEffectivelyVisible);                                           // niente da svuotare

            // Picker (> 10 opzioni)
            var xPicker = Assert.Single(PerId<Button>(pagina, "Editor_Campo_Modello_Cancella"));
            Assert.True(xPicker.IsEffectivelyEnabled && xPicker.IsEffectivelyVisible);
            xPicker.Command!.Execute(xPicker.CommandParameter);
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.False(condizione.ValoriStrumenti.ContainsKey($"{Strumento}::Modello"));

            // Il valore si puo' poi riscegliere normalmente.
            combo.SelectedItem = "Getac F110";
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.Equal("Getac F110", condizione.ValoriStrumenti[$"{Strumento}::Tablet"]);
        }
        finally
        {
            finestra.Hide();
            vm.Dispose();
        }
    });
}
