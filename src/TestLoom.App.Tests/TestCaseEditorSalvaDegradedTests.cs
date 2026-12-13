using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Salva dell'editor con workspace non scrivibile: coda locale, esiti distinti, nessun falso "salvato".</summary>
[Collection("Localization")]
public sealed class TestCaseEditorSalvaDegradedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_SalvaDegraded_" + Guid.NewGuid().ToString("N"));
    private readonly Func<string, string, string, string, Task<bool>>? _confirmOriginale = ConfirmService.Handler;

    public void Dispose()
    {
        ConfirmService.Handler = _confirmOriginale;
        try { WorkspaceReadOnlyService.SetEnabled(_dir, false); } catch { }
        if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } }
    }

    private AppState CreateState()
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        var ops = state.Master.Operatori.Load().ToList();
        ops.Add(TestOperatori.Crea("Mario Rossi", RuoloOperatore.Master));
        state.Master.Operatori.Save(ops);
        state.ImpostaOperatore("Mario Rossi", "1234");
        ConfirmService.Handler = (_, _, _, _) => Task.FromResult(true);
        return state;
    }

    private static async Task<string> CreaTest(AppState state)
    {
        var vm = new TestCaseEditorViewModel(state, null, () => { }, _ => { });
        vm.SceglieTemplateCommand.Execute(vm.TemplatesDisponibili[0]);
        vm.AggiungiEcuCommand.Execute("BCM");
        vm.VeicoloSelezionato = "Dalia 24";
        vm.TestCase.Descrizione = "Descrizione completa";
        vm.AssegnatarioSelezionato = "Mario Rossi";
        vm.StatoLavoroSelezionato = StatoLavoroTest.Pianificato;
        if (vm.RevisioneCorrente != null) vm.RevisioneCorrente.Matricola = "";
        await vm.SalvaCommand.ExecuteAsync(null);
        var id = vm.TestCase.Id;
        vm.Dispose();
        return id;
    }

    [Fact]
    public async Task ExistingTest_WorkspaceNotWritable_QueuesLocally_AndNeverClaimsShared()
    {
        var state = CreateState();
        var id = await CreaTest(state);
        var revisioneCondivisa = state.TestCases.GetById(id)!.RevisioneDati;
        var vm = new TestCaseEditorViewModel(state, id, () => { }, _ => { });
        vm.IniziaModificaCommand.AttendiModifica();
        vm.TestCase.Descrizione = "modifica durante il degrado";
        WorkspaceReadOnlyService.SetEnabled(_dir, true);   // barriera/OneDrive/radice: qui sola lettura locale

        await vm.SalvaSicuroCommand.ExecuteAsync(null);

        Assert.True(TestCaseEditorViewModel.EsitoSalvataggioTest.SalvatoLocalmente == vm.EsitoSalvataggio, "InModifica=" + vm.InModifica + " errori=" + string.Join(";", vm.ErroriValidazione));
        Assert.Equal(1, state.CodaModificheLocali!.PendingCount);
        Assert.Equal(LocalizationService.Instance.Traduci("SalvaEsitoLocale"), Assert.Single(vm.ErroriValidazione));
        Assert.Equal(revisioneCondivisa, state.TestCases.LoadCurrent(state.TestCases.GetById(id)!)!.RevisioneDati);
        Assert.NotEqual("modifica durante il degrado", state.TestCases.LoadCurrent(state.TestCases.GetById(id)!)!.Descrizione);

        // quando torna scrivibile, il replay normale lo applica
        WorkspaceReadOnlyService.SetEnabled(_dir, false);
        var svc = new PendingChangeReplayService(state.CodaModificheLocali, new IPendingChangeApplier[] { new TestPendingChangeApplier(state.TestCases) },
            _ => PendingAuthorization.Ok, () => true);
        Assert.Equal(1, svc.ReplayOnce().Applied);
        Assert.Equal("modifica durante il degrado", state.TestCases.LoadCurrent(state.TestCases.GetById(id)!)!.Descrizione);
        vm.Dispose();
    }

    [Fact]
    public async Task NewTest_WorkspaceNotWritable_IsExplicitlyNotSaved_NothingQueued()
    {
        var state = CreateState();
        WorkspaceReadOnlyService.SetEnabled(_dir, true);
        var vm = new TestCaseEditorViewModel(state, null, () => { }, _ => { });
        vm.TestCase.Descrizione = "nuovo";

        await vm.SalvaSicuroCommand.ExecuteAsync(null);

        Assert.Equal(TestCaseEditorViewModel.EsitoSalvataggioTest.NonSalvato, vm.EsitoSalvataggio);
        Assert.Equal(0, state.CodaModificheLocali!.PendingCount);
        Assert.StartsWith("Non salvato", Assert.Single(vm.ErroriValidazione), StringComparison.OrdinalIgnoreCase);
        vm.Dispose();
    }
}
