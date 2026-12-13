using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Feedback utente 2026-11-27 nell'editor reale (headless): punto 5 — selettore Veicolo solo per aggiungere, gamma
/// intera e rimozioni dai chip non lasciano ne' fanno riapparire veicoli; punto 3a — in sola visualizzazione "Apri" del ticket
/// resta attivo mentre rimuovi/collega sono disabilitati.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public class TestCaseEditorVeicoliTicketHeadlessTests
{
    private static void Pulsa(Button pulsante)
    {
        Assert.NotNull(pulsante.Command);
        Assert.True(pulsante.IsEffectivelyEnabled, AutomationProperties.GetAutomationId(pulsante) + " deve essere attivo");
        Assert.True(pulsante.Command!.CanExecute(pulsante.CommandParameter));
        pulsante.Command.Execute(pulsante.CommandParameter);
    }

    private static List<T> PerId<T>(Avalonia.Visual radice, string id) where T : Control =>
        radice.GetVisualDescendants().OfType<T>().Where(c => AutomationProperties.GetAutomationId(c) == id).ToList();

    [Fact]
    public void Veicoli_GammaPoiRimozioniDaiChip_NessunVeicoloRestaORiappare() => LayoutHeadlessSessione.Esegui(() =>
    {
        LocalizationService.Instance.Lingua = "it";
        using var fixture = LayoutHeadlessMisure.CreaFixtureEditor();
        fixture.State.Master.Veicoli.Save(new List<Veicolo>
        {
            new() { Nome = "V1" },
            new() { Nome = "Alfa", GammaNome = "GammaProva" },
            new() { Nome = "Beta", GammaNome = "GammaProva" },
            new() { Nome = "Defensive", GammaNome = "GammaProva" },
        });
        fixture.State.RicaricaTutto();
        var vm = new TestCaseEditorViewModel(fixture.State, LayoutHeadlessMisure.IdTestLayout, () => { }, _ => { }) { ModoEditorRapido = false };
        LayoutHeadlessSessione.AttendiComando(vm.IniziaModificaCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
        Assert.True(vm.InModifica);
        var editor = new TestCaseEditorView { DataContext = vm };
        var finestra = LayoutHeadlessMisure.MostraInSidebar(editor, 1280, 900);
        try
        {
            LayoutHeadlessSessione.Assesta(finestra);
            var selettore = LayoutHeadlessMisure.Trova<ComboBox>(editor, "Editor_Veicolo_ComboBox");
            var gamma = LayoutHeadlessMisure.Trova<ComboBox>(editor, "Editor_Gamma_ComboBox");
            Assert.Null(selettore.SelectedItem);   // all'apertura il selettore e' vuoto: il principale e' nei chip

            gamma.SelectedItem = "GammaProva";
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.Equal(new[] { "V1", "Alfa", "Beta", "Defensive" }, vm.TestCase.Veicoli);

            foreach (var nome in new[] { "V1", "Alfa", "Beta" })
            {
                Pulsa(Assert.Single(PerId<Button>(editor, $"Editor_VeicoloChip_{nome}_Rimuovi_Button")));
                LayoutHeadlessSessione.Assesta(finestra);
                Assert.Null(selettore.SelectedItem);
            }
            Assert.Equal(new[] { "Defensive" }, vm.TestCase.Veicoli);
            Assert.Equal("Defensive", vm.TestCase.Veicolo);
            Assert.Equal("Defensive", vm.TestCase.ContestoPredefinito.Veicolo);

            Pulsa(Assert.Single(PerId<Button>(editor, "Editor_VeicoloChip_Defensive_Rimuovi_Button")));
            LayoutHeadlessSessione.Assesta(finestra);
            fixture.State.RicaricaTutto();   // refresh periodico dei cataloghi: sostituisce l'ItemsSource della ComboBox
            LayoutHeadlessSessione.Assesta(finestra);

            Assert.Empty(vm.TestCase.Veicoli);
            Assert.Equal("", vm.TestCase.Veicolo);
            Assert.Equal("", vm.TestCase.ContestoPredefinito.Veicolo);
            Assert.Empty(PerId<Button>(editor, "Editor_VeicoloChip_Defensive_Rimuovi_Button"));
            Assert.Null(selettore.SelectedItem);

            // Aggiunta dal selettore: entra solo il veicolo scelto e il selettore torna vuoto.
            selettore.SelectedItem = "Beta";
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.Equal(new[] { "Beta" }, vm.TestCase.Veicoli);
            Assert.Null(selettore.SelectedItem);
            Assert.Single(PerId<Button>(editor, "Editor_VeicoloChip_Beta_Rimuovi_Button"));
        }
        finally
        {
            finestra.Hide();
            vm.Dispose();
        }
    });

    [Fact]
    public void Ticket_InSolaVisualizzazione_ApriAttivoRimuoviECollegaDisabilitati() => LayoutHeadlessSessione.Esegui(() =>
    {
        LocalizationService.Instance.Lingua = "it";
        using var fixture = LayoutHeadlessMisure.CreaFixtureEditor();
        var tc = fixture.State.TestCases.GetById(LayoutHeadlessMisure.IdTestLayout)!;
        tc.TicketCollegati.Add(new TicketRif { Riferimento = "TICKET-12345", Url = "https://example.invalid/TICKET-12345" });
        fixture.State.TestCases.Save(tc, isNew: false);
        var vm = new TestCaseEditorViewModel(fixture.State, LayoutHeadlessMisure.IdTestLayout, () => { }, _ => { }) { ModoEditorRapido = false };
        var editor = new TestCaseEditorView { DataContext = vm };
        var finestra = LayoutHeadlessMisure.MostraInSidebar(editor, 1280, 900);
        try
        {
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.False(vm.InModifica);
            var apri = Assert.Single(PerId<Button>(editor, "Editor_Ticket_TICKET-12345_Apri_Button"));
            var rimuovi = Assert.Single(PerId<Button>(editor, "Editor_Ticket_TICKET-12345_Rimuovi_Button"));
            var collega = Assert.Single(PerId<Button>(editor, "Editor_TicketNuovo_Collega_Button"));

            Assert.True(apri.IsEffectivelyEnabled, "Apri deve restare attivo in sola visualizzazione");
            Assert.True(apri.Command!.CanExecute(apri.CommandParameter));
            Assert.False(rimuovi.IsEffectivelyEnabled);
            Assert.False(collega.IsEffectivelyEnabled);

            LayoutHeadlessSessione.AttendiComando(vm.IniziaModificaCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.True(apri.IsEffectivelyEnabled);
            Assert.True(rimuovi.IsEffectivelyEnabled);
            Assert.True(collega.IsEffectivelyEnabled);
        }
        finally
        {
            finestra.Hide();
            vm.Dispose();
        }
    });

    /// <summary>Punto 3b: in modifica il selettore del ticket collega un'operazione (chip con etichetta "REV n · ...") e torna
    /// vuoto; in sola visualizzazione il riepilogo resta, selettore e scollega no.</summary>
    [Fact]
    public void Ticket_CollegaOperazioneDalSelettore_RiepilogoVisibileAncheInSolaLettura() => LayoutHeadlessSessione.Esegui(() =>
    {
        LocalizationService.Instance.Lingua = "it";
        using var fixture = LayoutHeadlessMisure.CreaFixtureEditor();
        var tc = fixture.State.TestCases.GetById(LayoutHeadlessMisure.IdTestLayout)!;
        tc.TicketCollegati.Add(new TicketRif { Riferimento = "TICKET-12345", Url = "https://example.invalid/TICKET-12345" });
        fixture.State.TestCases.Save(tc, isNew: false);
        var vm = new TestCaseEditorViewModel(fixture.State, LayoutHeadlessMisure.IdTestLayout, () => { }, _ => { }) { ModoEditorRapido = false };
        LayoutHeadlessSessione.AttendiComando(vm.IniziaModificaCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
        var editor = new TestCaseEditorView { DataContext = vm };
        var finestra = LayoutHeadlessMisure.MostraInSidebar(editor, 1280, 900);
        try
        {
            LayoutHeadlessSessione.Assesta(finestra);
            var selettore = Assert.Single(PerId<ComboBox>(editor, "Editor_Ticket_TICKET-12345_CollegaOperazione_ComboBox"));
            Assert.True(selettore.IsEffectivelyVisible);
            Assert.Equal(2, selettore.ItemCount);

            selettore.SelectedItem = selettore.Items.OfType<OperazioneTicketVoce>().Single(o => o.Identita == fixture.Seconda);
            LayoutHeadlessSessione.Assesta(finestra);

            Assert.Equal(new[] { fixture.Seconda }, vm.TestCase.TicketCollegati.Single().OperazioniUid);
            var scollega = Assert.Single(PerId<Button>(editor, $"Editor_Ticket_TICKET-12345_Operazione_{fixture.Seconda}_Scollega_Button"));
            Assert.True(scollega.IsEffectivelyVisible);
            selettore = Assert.Single(PerId<ComboBox>(editor, "Editor_Ticket_TICKET-12345_CollegaOperazione_ComboBox"));
            Assert.Null(selettore.SelectedItem);
            Assert.Equal(1, selettore.ItemCount);   // l'operazione gia' collegata non e' piu' proposta
            var elenco = Assert.Single(PerId<ItemsControl>(editor, "Editor_Ticket_TICKET-12345_Operazioni_List"));
            Assert.Contains(elenco.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "REV 1 · Lettura");

            vm.InModifica = false;   // sola visualizzazione: riepilogo visibile, comandi nascosti
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.True(elenco.IsEffectivelyVisible);
            Assert.False(scollega.IsEffectivelyVisible);
            Assert.False(selettore.IsEffectivelyVisible);
        }
        finally
        {
            finestra.Hide();
            vm.Dispose();
        }
    });
}
