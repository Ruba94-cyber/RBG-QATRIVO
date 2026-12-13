using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.UITests.Helpers;
using TestLoom.App.UITests.Infrastructure;
using TestLoom.App.UITests.PageObjects;

namespace TestLoom.App.UITests.Tests;

/// <summary>Feedback utente 2026-11-27, punto 3a: in un Test aperto in sola visualizzazione il link "Apri" di un ticket
/// Ticketing collegato resta attivo; rimuovi e collega restano disabilitati finche' non si entra in modifica. Il clic su
/// "Apri" non viene eseguito: lancerebbe il browser predefinito della macchina di collaudo (il comando e' coperto dal test
/// headless TestCaseEditorVeicoliTicketHeadlessTests).</summary>
[Collection("TestLoom UI")]
[Trait("Category", "CRUD")]
public sealed class TicketApriSolaLetturaUiTests : UiTestBase
{
    private const string TestId = "TC-QA-TICKET";
    private const string Ticket = "TICKET-12345";

    public TicketApriSolaLetturaUiTests() : base(CreaWorkspace()) { }

    private static TestWorkspace CreaWorkspace()
    {
        var workspace = TestWorkspace.CreateLoggedIn(nameof(TicketApriSolaLetturaUiTests));
        var configService = new AppConfigService(workspace.ConfigPath);
        using var state = new AppState(configService, runBackgroundMaintenance: false);
        var esecuzione = new Esecuzione
        {
            Iterazione = 1, Data = DateTime.Now.AddHours(-3), Operatore = TestWorkspace.DefaultOperatorName, Matricola = "VINQA000000000002",
            Condizioni = { new Condizione { Esito = Esito.Conforme, Componente = new EcuSelection(new[] { TestWorkspace.DefaultEcuName }), Nota = "Operazione 1" } }
        };
        esecuzione.SincronizzaEsito();
        // Tipo test con il campo di sistema "Ticket collegati" nei Riferimenti: senza, l'elenco dei ticket manuali non e' mostrato.
        var templates = state.Master.TestTemplate.Load();
        var template = templates.Single(t => t.Nome == TestWorkspace.DefaultTemplateName);
        template.CampiRiferimenti.Add(new CampoTemplate { Tipo = TipoCampoTemplate.CampoSistema, CampoSistemaChiave = CampiSistema.TicketCollegati });
        state.Master.TestTemplate.Save(templates);
        state.TestCases.Save(new TestCase
        {
            Id = TestId, TestTemplateUid = template.Uid, DescrizioneBreve = "Test con ticket collegato - QA",
            Componente = { TestWorkspace.DefaultEcuName }, Veicolo = TestWorkspace.DefaultVehicleName,
            Veicoli = { TestWorkspace.DefaultVehicleName }, Assegnatario = TestWorkspace.DefaultOperatorName,
            StatoLavoro = StatoLavoroTest.InCorso, DataCreazione = DateTime.Now.AddHours(-3),
            UltimaModifica = DateTime.Now.AddHours(-3), ModificatoDa = "UITests",
            Esecuzioni = new List<Esecuzione> { esecuzione },
            TicketCollegati = { new TicketRif { Riferimento = Ticket, Url = "https://example.invalid/ticketing/" + Ticket, CollegatoIl = DateTime.Now.AddHours(-2), CollegatoDa = "UITests" } }
        }, isNew: true);
        return workspace;
    }

    [Fact]
    public void SolaVisualizzazione_ApriAttivo_RimuoviECollegaDisabilitati()
    {
        try
        {
            var window = App.WaitForMainWindow();
            var shell = new MainShellPage(window);
            shell.GoToTestList().OpenOnlyRow();
            AnomalieCollegateNelTestTests.Massimizza(window);

            var apri = ElementFinders.WaitButtonById(window, $"Editor_Ticket_{Ticket}_Apri_Button");
            var rimuovi = ElementFinders.WaitButtonById(window, $"Editor_Ticket_{Ticket}_Rimuovi_Button");
            var collega = ElementFinders.WaitButtonById(window, "Editor_TicketNuovo_Collega_Button");

            Wait.ForCondition(() => apri.IsEnabled, "Apri del ticket attivo in sola visualizzazione");
            Assert.False(rimuovi.IsEnabled, "Rimuovi ticket disabilitato in sola visualizzazione");
            Assert.False(collega.IsEnabled, "Collega ticket disabilitato in sola visualizzazione");
        }
        catch (Exception ex)
        {
            CaptureFailureAndRethrow(nameof(SolaVisualizzazione_ApriAttivo_RimuoviECollegaDisabilitati), ex);
        }
    }
}
