using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Feedback 2026-12: una funzionalita' conta solo sui componenti a cui e' associata. Nel Report le coppie componente x
/// funzionalita' non valide (anche residue in revisioni precedenti) non generano celle; nell'editor le nuove operazioni
/// nascono solo per i componenti che hanno la funzionalita' e l'operatore e' avvisato.</summary>
[Collection("Localization")]
public sealed class CoppieEcuFunzionalitaTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_CoppieEcuFunz_" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private static Funzionalita FunzSoloBcm() => new() { Nome = "Funz-A", TutteLeEcu = false, EcuAssociate = ["BCM"] };

    private static TestCase TestConDueEcu(bool conRevisionePrecedente, bool ultimaSoloBcm = true)
    {
        var tc = new TestCase { Id = "T1", Componente = new EcuSelection(["BCM", "EDC"]), Veicoli = ["Dalia A"], Funzionalita = ["Funz-A"] };
        if (conRevisionePrecedente)
            tc.Esecuzioni.Add(new Esecuzione
            {
                Data = new DateTime(2026, 1, 1),
                Condizioni = [new Condizione { Funzionalita = "Funz-A", Esito = Esito.Conforme, Componente = new EcuSelection(["BCM", "EDC"]) }]
            });
        tc.Esecuzioni.Add(new Esecuzione
        {
            Data = new DateTime(2026, 2, 1),
            Condizioni = [new Condizione { Funzionalita = "Funz-A", Esito = Esito.Conforme, Componente = new EcuSelection(ultimaSoloBcm ? ["BCM"] : ["BCM", "EDC"]) }]
        });
        return tc;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // la revisione precedente con EDC non riporta la coppia non valida nel Report
    public void Report_NonContaLeEcuSenzaLaFunzionalita(bool conRevisionePrecedente)
    {
        var config = new ConfigurazioneMatriceReport { AsseX = DimensioniMatrice.Componente, AsseY = DimensioniMatrice.Funzionalita };
        var r = ReportMatriceService.Genera([TestConDueEcu(conRevisionePrecedente, ultimaSoloBcm: false)], config, [], [FunzSoloBcm()], []);
        Assert.Equal(new[] { "BCM" }, r.Colonne);
    }

    [Fact]
    public void Report_FunzionalitaTutteLeEcu_ResteInvariata()
    {
        var config = new ConfigurazioneMatriceReport { AsseX = DimensioniMatrice.Componente, AsseY = DimensioniMatrice.Funzionalita };
        var f = new Funzionalita { Nome = "Funz-A", TutteLeEcu = true };
        var r = ReportMatriceService.Genera([TestConDueEcu(false, ultimaSoloBcm: false)], config, [], [f], []);
        Assert.Equal(new[] { "BCM", "EDC" }, r.Colonne);
    }

    [Fact]
    public void Report_FunzionalitaNonInCatalogo_NonPerdeDati()
    {
        var config = new ConfigurazioneMatriceReport { AsseX = DimensioniMatrice.Componente, AsseY = DimensioniMatrice.Funzionalita };
        var r = ReportMatriceService.Genera([TestConDueEcu(false, ultimaSoloBcm: false)], config, [], [], []);
        Assert.Equal(new[] { "BCM", "EDC" }, r.Colonne);
    }

    [Fact]
    public void Report_TestArchiviato_NonCompareNeNellaMatriceNeNeiValoriDeiFiltri()
    {
        var attivo = TestConDueEcu(false, ultimaSoloBcm: true);
        var archiviato = TestConDueEcu(false, ultimaSoloBcm: false);
        archiviato.Id = "T2";
        archiviato.Componente = new EcuSelection(["EDC"]);
        archiviato.Eliminato = true;
        var f = new Funzionalita { Nome = "Funz-A", TutteLeEcu = true };

        var config = new ConfigurazioneMatriceReport { AsseX = DimensioniMatrice.Componente, AsseY = DimensioniMatrice.Funzionalita };
        var r = ReportMatriceService.Genera([attivo, archiviato], config, [], [f], []);
        Assert.Equal(new[] { "BCM" }, r.Colonne);

        var valori = ReportMatriceService.ValoriDisponibili(DimensioniMatrice.Componente, [attivo, archiviato], [], [f], []);
        Assert.Equal(new[] { "BCM", "EDC" }.Where(x => x == "BCM"), valori.Where(x => x == "BCM"));
        Assert.DoesNotContain("EDC", ReportMatriceService.ValoriDisponibili(DimensioniMatrice.Componente, [archiviato], [], [f], []));
    }

    [Fact]
    public void Editor_NuovaOperazione_SoloEcuCheHannoLaFunzionalita_EAvviso()
    {
        Directory.CreateDirectory(_dir);
        var state = TestStateFactory.Create();
        state.InizializzaCartella(_dir);
        state.Master.Operatori.Save(new List<Operatore> { TestOperatori.Sigilla(new() { Nome = "Op", Ruolo = RuoloOperatore.Standard, PinHash = PinService.Hash("1234") }) });
        Assert.True(state.ImpostaOperatore("Op", "1234"));
        state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM" }, new() { Nome = "EDC" } });
        state.Master.Funzionalita.Save(new List<Funzionalita> { FunzSoloBcm() });

        var vm = new TestCaseEditorViewModel(state, testCaseId: null, tornaAllaLista: () => { }, navigaATest: _ => { });
        vm.SceglieTemplateCommand.Execute(vm.TemplatesDisponibili[0]);
        vm.AggiungiEcuCommand.Execute("BCM");
        vm.AggiungiEcuCommand.Execute("EDC");
        vm.NuovaFunzionalita = "Funz-A";
        vm.AggiungiFunzionalitaCommand.Execute(null);
        vm.AggiungiCondizioneCommand.Execute(null);

        Assert.Equal(new[] { "BCM" }, vm.EcuValidePerFunzionalita("Funz-A"));
        var nuova = vm.RevisioneCorrente!.Condizioni.Last();
        Assert.Equal("Funz-A", nuova.Funzionalita);
        Assert.Equal(new[] { "BCM" }, nuova.Componente.ToArray());
    }

    [Fact]
    public async Task Editor_EcuSenzaLaFunzionalita_NonBloccaIlSalvataggio_PerCopertura()
    {
        Directory.CreateDirectory(_dir);
        var state = TestStateFactory.Create();
        state.InizializzaCartella(_dir);
        state.Master.Operatori.Save(new List<Operatore> { TestOperatori.Sigilla(new() { Nome = "Op", Ruolo = RuoloOperatore.Standard, PinHash = PinService.Hash("1234") }) });
        Assert.True(state.ImpostaOperatore("Op", "1234"));
        state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM" }, new() { Nome = "EDC" } });
        state.Master.Funzionalita.Save(new List<Funzionalita> { FunzSoloBcm() });
        var vm = new TestCaseEditorViewModel(state, testCaseId: null, tornaAllaLista: () => { }, navigaATest: _ => { });
        vm.SceglieTemplateCommand.Execute(vm.TemplatesDisponibili[0]);
        vm.AggiungiEcuCommand.Execute("BCM");
        vm.AggiungiEcuCommand.Execute("EDC");
        vm.NuovaFunzionalita = "Funz-A";
        vm.AggiungiFunzionalitaCommand.Execute(null);
        vm.AggiungiCondizioneCommand.Execute(null);

        // EDC non ha la funzionalita' del test: nessuna operazione la copre, ma questo non e' un errore di copertura.
        await vm.SalvaCommand.ExecuteAsync(null);
        Assert.DoesNotContain(vm.CampiObbligatoriMancanti, c => c.Chiave == CampiSistema.Componente);
    }
}
