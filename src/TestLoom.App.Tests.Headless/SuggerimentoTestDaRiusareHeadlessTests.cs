using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Feedback utente 2026-12-22: creando un Test nuovo compare solo quello davvero riutilizzabile, e un pulsante lo apre in modifica.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public class SuggerimentoTestDaRiusareHeadlessTests
{
    [Fact]
    public void TestNuovo_ProponeQuelloDaCompletare_ELoApreInModifica() => LayoutHeadlessSessione.Esegui(() =>
    {
        LocalizationService.Instance.Lingua = "it";
        using var fixture = LayoutHeadlessMisure.CreaFixtureEditor();
        var state = fixture.State;
        state.Master.Veicoli.Save(new List<Veicolo> { new() { Nome = "V1" }, new() { Nome = "V2" } });
        state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM" } });
        state.Master.Funzionalita.Save(new List<Funzionalita> { new() { Nome = "Lettura" } });
        var esistente = state.TestCases.GetById(LayoutHeadlessMisure.IdTestLayout)!;
        esistente.Funzionalita = new List<string> { "Diagnosi", "Lettura" };
        esistente.Esecuzioni[^1].Condizioni[1].Esito = Esito.NonApplicabile;
        state.TestCases.Save(esistente, isNew: false);
        state.RicaricaTutto();

        string? aperto = null;
        var vm = new TestCaseEditorViewModel(state, null, () => { }, _ => { }, navigaATestInModifica: id => aperto = id) { ModoEditorRapido = false };
        vm.SceglieTemplateCommand.Execute(vm.TemplatesDisponibili.Single(t => t.Uid == esistente.TestTemplateUid));
        if (vm.MostraSchedeCreazione) vm.SchedaCorrente = 1;
        var editor = new TestCaseEditorView { DataContext = vm };
        var finestra = LayoutHeadlessMisure.MostraInSidebar(editor, 1280, 900);
        try
        {
            vm.VeicoloSelezionato = "V2";
            vm.AggiungiEcuCommand.Execute("BCM");
            vm.NuovaFunzionalita = "Lettura";
            vm.AggiungiFunzionalitaCommand.Execute(null);
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.False(vm.HaCandidatiIterazione); // altro veicolo: nessun suggerimento

            vm.VeicoloSelezionato = "V1";
            vm.RimuoviVeicoloCommand.Execute("V2");
            LayoutHeadlessSessione.Assesta(finestra);
            var c = Assert.Single(vm.CandidatiIterazione);
            Assert.Equal((LayoutHeadlessMisure.IdTestLayout, 0, 1), (c.TestCase.Id, c.DaEseguire, c.NonApplicabili));

            var pulsante = editor.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "Editor_TestDaRiusare_Continua_Button");
            Assert.True(pulsante.IsEffectivelyVisible && pulsante.IsEffectivelyEnabled);
            var testi = editor.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.Contains("C'è già un Test che puoi continuare", testi);
            Assert.Contains("Operazioni N/A: 1. Da completare: Lettura.", testi);
            pulsante.BringIntoView();
            LayoutHeadlessSessione.Assesta(finestra);
            pulsante.Command!.Execute(pulsante.CommandParameter);
            Assert.Equal(LayoutHeadlessMisure.IdTestLayout, aperto);
        }
        finally { finestra.Close(); vm.Dispose(); }
    });
}
