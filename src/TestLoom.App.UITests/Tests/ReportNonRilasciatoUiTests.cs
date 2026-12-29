using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.UITests.Helpers;
using TestLoom.App.UITests.Infrastructure;
using TestLoom.App.UITests.PageObjects;
using FlaUI.Core.AutomationElements;

namespace TestLoom.App.UITests.Tests;

/// <summary>Il Master segna "Non rilasciato" con due date dalla matrice del Report e lo ritrova nella cella.</summary>
[Collection("TestLoom UI")]
[Trait("Category", "Report")]
public sealed class ReportNonRilasciatoUiTests : UiTestBase
{
    public ReportNonRilasciatoUiTests() : base(CreaWorkspace()) { }

    private static TestWorkspace CreaWorkspace()
    {
        var workspace = TestWorkspace.CreateLoggedIn(nameof(ReportNonRilasciatoUiTests), seedTestFixtures: false);
        using var state = new AppState(new AppConfigService(workspace.ConfigPath), runBackgroundMaintenance: false);
        state.Master.Veicoli.Save(new[] { "Dalia", "Evolution" }.Select(v => new Veicolo { Nome = v, GammaNome = "LCV", ModificatoDa = "UITests" }).ToList());
        state.Master.Componente.Save(new[] { "BCM", "ECM" }.Select(e => new Componente { Nome = e, VeicoliAssociati = { "Dalia", "Evolution" }, ModificatoDa = "UITests" }).ToList());
        state.Master.Funzionalita.Save([new Funzionalita { Nome = "Lettura guasto", Categorie = { "Diagnostica" }, ModificatoDa = "UITests" }]);
        state.TestCases.Save(new TestCase
        {
            Id = "T-Rilascio", Componente = new EcuSelection(["BCM", "ECM"]), Veicoli = ["Dalia", "Evolution"], Funzionalita = ["Lettura guasto"], ModificatoDa = "UITests",
        }, isNew: true);
        return workspace;
    }

    [Fact]
    public void Master_SegnaNonRilasciatoConDueDate_ELoVedeNellaCella()
    {
        try
        {
            var window = App.WaitForMainWindow();
            new MainShellPage(window, App).GoToReport();
            var report = new ReportPage(window, window, App);
            ElementFinders.WaitById(window, "Report_ModalitaMatrice_ComboBox").AsComboBox().SelectByText("Stato");

            Wait.ForCondition(() => report.CellaVisibile("Diagnostica", "BCM"), "celle: " + string.Join(", ", window.FindAllDescendants()
                .Select(e => e.Properties.AutomationId.ValueOrDefault ?? "").Where(i => i.StartsWith("ReportMatrice_Cella"))));
            var pannello = report.ApriCorreggiStato("Diagnostica", "BCM");
            ElementFinders.WaitById(pannello, "CorreggiStato_Tutte_Esito").AsComboBox().Select(4);
            ElementFinders.WaitById(pannello, "CorreggiStato_Tutte_DueDate").DigitaDataConTastiera("31/01/2027");
            ElementFinders.WaitTextBoxById(pannello, "CorreggiStato_Nota_TextBox").SetText("SW componente previsto a gennaio");
            Foto(pannello, "pannello");
            ElementFinders.WaitButtonById(pannello, "CorreggiStato_Salva_Button").SafeInvoke();
            Wait.ForCondition(() => App.IsWindowClosedByContent("CorreggiStato_Salva_Button"), "chiusura del pannello");

            Wait.ForCondition(() => report.TestoCella("Diagnostica", "BCM").Contains("31/01/2027"), "la cella mostra la due date");
            Foto(window, "report");
        }
        catch (Exception ex)
        {
            FailureArtifacts.Capture(App, nameof(Master_SegnaNonRilasciatoConDueDate_ELoVedeNellaCella), ex);
            throw;
        }
    }

    private static void Foto(Window finestra, string nome)
    {
        var cartella = Path.Combine(AppContext.BaseDirectory, "TestResults", "NonRilasciato");
        Directory.CreateDirectory(cartella);
        using var immagine = finestra.Capture();
        immagine.Save(Path.Combine(cartella, nome + ".png"), System.Drawing.Imaging.ImageFormat.Png);
    }
}
