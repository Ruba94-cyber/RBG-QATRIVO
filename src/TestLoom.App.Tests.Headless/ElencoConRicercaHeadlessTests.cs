using System.Collections.ObjectModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;
using TestLoom.App.Views.Controls;
using static TestLoom.App.Tests.LayoutHeadlessMisure;

namespace TestLoom.App.Tests;

/// <summary>Segnalazione utente: alcuni campi (Funzionalità e simili) mostravano ancora la tendina classica con moltissime voci.
/// Oltre 10 voci la ComboBox con ElencoConRicerca apre il dialog di ricerca e scrive la scelta su se stessa.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public sealed class ElencoConRicercaHeadlessTests
{
    private static void ConDialogo(Func<IReadOnlyList<VoceSelezionabile>, VoceSelezionabile?> scegli, Action prova)
    {
        var precedente = SelezionaDialogService.Handler;
        SelezionaDialogService.Handler = (_, voci, _) =>
            Task.FromResult<IReadOnlyList<VoceSelezionabile>>(scegli(voci) is { } v ? [v] : []);
        try { prova(); }
        finally { SelezionaDialogService.Handler = precedente; }
    }

    [Fact]
    public void OltreSoglia_ApreIlDialogEScriveLaScelta_EntroSogliaRestaLaTendina() => LayoutHeadlessSessione.Esegui(() =>
    {
        var aperture = 0;
        var voci = new ObservableCollection<string>(Enumerable.Range(1, 10).Select(i => $"F{i:00}"));
        var combo = new ComboBox { ItemsSource = voci };
        ElencoConRicerca.SetAttivo(combo, true);
        var finestra = new Window { Content = combo, Width = 400, Height = 300 };
        ConDialogo(v => { aperture++; return v[^1]; }, () =>
        {
            LayoutHeadlessSessione.Mostra(finestra);
            try
            {
                combo.IsDropDownOpen = true;
                Assert.True(combo.IsDropDownOpen);
                Assert.Equal(0, aperture);
                combo.IsDropDownOpen = false;

                voci.Add("F11"); // collezione riempita dopo la creazione
                LayoutHeadlessSessione.Assesta(finestra);
                Assert.Contains(ElencoConRicerca.ClasseRicerca, combo.Classes);
                var freccia = combo.GetVisualDescendants().OfType<PathIcon>().Single(p => p.Name == "DropDownGlyph");
                Assert.True(freccia.Data!.Bounds.Width > 0 && freccia.Data.Bounds.Width < 100, "la freccia non e' diventata una lente");

                combo.IsDropDownOpen = true;
                LayoutHeadlessSessione.Assesta(finestra);
                Assert.False(combo.IsDropDownOpen);
                Assert.Equal(1, aperture);
                Assert.Equal("F11", combo.SelectedItem);
            }
            finally { finestra.Close(); }
        });
    });

    [Fact]
    public void DialogAnnullato_LasciaLaSelezione() => LayoutHeadlessSessione.Esegui(() =>
    {
        var combo = new ComboBox { ItemsSource = Enumerable.Range(1, 12).Select(i => $"F{i:00}").ToList(), SelectedIndex = 2 };
        ElencoConRicerca.SetAttivo(combo, true);
        var finestra = new Window { Content = combo, Width = 400, Height = 300 };
        ConDialogo(_ => null, () =>
        {
            LayoutHeadlessSessione.Mostra(finestra);
            try
            {
                combo.IsDropDownOpen = true;
                LayoutHeadlessSessione.Assesta(finestra);
                Assert.False(combo.IsDropDownOpen);
                Assert.Equal("F03", combo.SelectedItem);
            }
            finally { finestra.Close(); }
        });
    });

    [Fact]
    public void EditorTest_FunzionalitaDellOperazione_ConMolteVoci_SiSceglieDalDialog() => LayoutHeadlessSessione.Esegui(() =>
    {
        LocalizationService.Instance.Lingua = "it";
        using var fixture = CreaFixtureEditor();
        var test = fixture.State.TestCases.GetById(IdTestLayout)!;
        foreach (var i in Enumerable.Range(1, 15)) test.Funzionalita.Add($"Funz{i:00}");
        fixture.State.TestCases.Save(test, isNew: false);
        var vm = new TestCaseEditorViewModel(fixture.State, IdTestLayout, () => { }, _ => { }) { ModoEditorRapido = false };
        var pagina = new TestCaseEditorView { DataContext = vm };
        var finestra = MostraInSidebar(pagina, 1280, 900);
        ConDialogo(v => v.Single(x => x.TestoPrincipale == "Funz14"), () =>
        {
            try
            {
                LayoutHeadlessSessione.Assesta(finestra);
                LayoutHeadlessSessione.AttendiComando(vm.IniziaModificaCommand.ExecuteAsync(null), TimeSpan.FromSeconds(30));
                var condizione = vm.RevisioneCorrente!.Condizioni.Single(c => c.Uid == fixture.Prima);
                condizione.ParametriAperti = true;
                LayoutHeadlessSessione.Assesta(finestra);
                var combo = pagina.GetVisualDescendants().OfType<ComboBox>().Single(c =>
                    AutomationProperties.GetAutomationId(c) == $"Editor_Condizione_{fixture.Prima}_Funzionalita_Combo");

                combo.IsDropDownOpen = true;
                LayoutHeadlessSessione.Assesta(finestra);

                Assert.False(combo.IsDropDownOpen);
                Assert.Equal("Funz14", condizione.Funzionalita);
            }
            finally
            {
                finestra.Hide();
                vm.Dispose();
            }
        });
    });
}
