using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Selettore delle viste salvate della Matrice Report in headless (feedback 2026-11-27, punto 1): AutomationId stabili
/// dei nuovi controlli, scelta della vista dal ComboBox reale che riapplica filtri e assi, comandi del team disabilitati senza
/// un operatore che possa pubblicare, avviso di applicazione parziale visibile.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public class ReportMatriceVisteHeadlessTests
{
    [Fact]
    public void SelettoreViste_SceltaDalComboRiapplicaLaVista_EAvvisoParziale() => LayoutHeadlessSessione.Esegui(() =>
    {
        using var stato = CreaStato();
        var vm = new ReportViewModel(stato.State);
        var vista = new ReportView { DataContext = vm };
        var finestra = new Window { Width = 1280, Height = 672, Content = vista };
        try
        {
            LayoutHeadlessSessione.Mostra(finestra);
            AttendiMatrice(vm, finestra);

            foreach (var id in new[]
                     {
                         "Report_Viste_Panel", "Report_Viste_ComboBox", "Report_Viste_Salva_Button", "Report_Viste_Pubblica_Button",
                         "Report_Viste_Predefinita_Button", "Report_Viste_Elimina_Button", "Report_Viste_Ricarica_Button",
                     })
                Assert.True(PerId(vista, id).Single().IsVisible, id + " deve essere visibile");
            // Senza vista del team selezionata il pulsante di aggiornamento non compare; senza operatore non si pubblica.
            Assert.False(PerId(vista, "Report_Viste_AggiornaTeam_Button").Single().IsVisible);
            Assert.False(PerId(vista, "Report_Viste_Pubblica_Button").Single().IsEffectivelyEnabled);
            Assert.False(PerId(vista, "Report_Viste_Elimina_Button").Single().IsEffectivelyEnabled);

            vm.FiltroEcu = "EDC";
            vm.AsseYMatrice = vm.OpzioniDimensioniMatrice.First(d => d.Id == DimensioniMatrice.Esito);
            vm.SalvaVistaReportPersonale("Solo EDC");
            vm.FiltroEcu = "BCM";
            vm.AsseYMatrice = vm.OpzioniDimensioniMatrice.First(d => d.Id == DimensioniMatrice.Funzionalita);
            LayoutHeadlessSessione.Assesta(finestra);

            var combo = (ComboBox)PerId(vista, "Report_Viste_ComboBox").Single();
            combo.SelectedItem = null;
            LayoutHeadlessSessione.Assesta(finestra);
            combo.SelectedItem = vm.VisteReport.Single(v => v.Nome == "Solo EDC");
            AttendiMatrice(vm, finestra, () => vm.FiltroEcu == "EDC");

            Assert.Equal("EDC", vm.FiltroEcu);
            Assert.Equal(DimensioniMatrice.Esito, vm.AsseYMatrice?.Id);
            Assert.True(PerId(vista, "Report_Viste_Elimina_Button").Single().IsEffectivelyEnabled);
            Assert.False(PerId(vista, "Report_Viste_Avviso_Text").Single().IsVisible);

            // Vista con un campo che non esiste piu': applicata in parte, avviso visibile, nessuna eccezione.
            vm.ApplicaVistaReport(new VoceVistaReport
            {
                Nome = "Vecchia",
                Valori = new Dictionary<string, string?> { ["CampiX"] = "[\"dimensione-rimossa\",\"" + DimensioniMatrice.Componente + "\"]", ["Componente"] = "Componente_DISMESSA" },
            });
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.True(PerId(vista, "Report_Viste_Avviso_Text").Single().IsVisible);
            Console.WriteLine($"REPORT_VISTE_HEADLESS|viste={vm.VisteReport.Count}|avviso={vm.AvvisoVistaReport}");
        }
        finally
        {
            finestra.Hide();
        }
    });

    private static void AttendiMatrice(ReportViewModel vm, Window finestra, Func<bool>? condizione = null)
    {
        var limite = DateTime.UtcNow.AddSeconds(30);
        while ((vm.RigheMatrice.Count == 0 || !(condizione?.Invoke() ?? true)) && DateTime.UtcNow < limite)
        {
            LayoutHeadlessSessione.Assesta(finestra);
            Thread.Sleep(50);
        }
        LayoutHeadlessSessione.Assesta(finestra);
        Assert.NotEmpty(vm.RigheMatrice);
    }

    private static IEnumerable<Control> PerId(Visual radice, string id) =>
        radice.GetVisualDescendants().OfType<Control>().Where(c => AutomationProperties.GetAutomationId(c) == id);

    private static StatoViste CreaStato()
    {
        var dir = Path.Combine(Path.GetTempPath(), "TestLoom_ReportViste_" + Guid.NewGuid().ToString("N"));
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(dir);
        state.InizializzaCartella(dir);
        state.Master.Veicoli.Save(new List<Veicolo> { new() { Nome = "Dalia A", GammaNome = "LCV" } });
        state.Master.Componente.Save(new List<Componente>
        {
            new() { Nome = "BCM", VeicoliAssociati = ["Dalia A"] },
            new() { Nome = "EDC", VeicoliAssociati = ["Dalia A"] },
        });
        state.Master.Funzionalita.Save(new List<Funzionalita> { new() { Nome = "Lettura guasto", Categorie = ["Diagnostica"] } });
        SalvaTest(state, "T-A", "BCM", Esito.Conforme);
        SalvaTest(state, "T-B", "EDC", Esito.NonConforme);
        return new StatoViste(state, dir);
    }

    private static void SalvaTest(AppState state, string id, string componente, Esito esito)
    {
        var tc = new TestCase { Id = id, Componente = new EcuSelection([componente]), Veicoli = ["Dalia A"], Funzionalita = ["Lettura guasto"] };
        tc.Esecuzioni.Add(new Esecuzione
        {
            Data = new DateTime(2026, 1, 1).AddDays(id.Length),
            Condizioni = [new Condizione { Funzionalita = "Lettura guasto", Esito = esito, Componente = new EcuSelection([componente]) }],
        });
        state.TestCases.Save(tc, isNew: true);
    }

    private sealed class StatoViste(AppState state, string dir) : IDisposable
    {
        public AppState State { get; } = state;

        public void Dispose()
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
