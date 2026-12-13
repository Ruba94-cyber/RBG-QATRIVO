using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>
/// D7 lato editor: la cartella condivisa rinominata a meta' salvataggio non crea una radice fantasma e la modifica dell'operatore
/// finisce nella coda locale persistente (mai persa, mai "salvata").
/// </summary>
[Collection("Localization")]
[Trait("Category", "Lento")]
public sealed class TestSaveRootRenamedMidSaveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TestLoom_SaveRootRen_" + Guid.NewGuid().ToString("N"));
    private readonly string _away = Path.Combine(Path.GetTempPath(), "TestLoom_SaveRootRenAway_" + Guid.NewGuid().ToString("N"));
    private readonly string _local = Path.Combine(Path.GetTempPath(), "TestLoom_SaveRootRenLocal_" + Guid.NewGuid().ToString("N"));

    public TestSaveRootRenamedMidSaveTests()
    {
        SeedDemoDataService.Genera(_root);
        Directory.CreateDirectory(_local);
    }

    public void Dispose()
    {
        JsonIo.DopoScritturaRiuscita = null;
        foreach (var d in new[] { _root, _away, _local }) { try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { } }
    }

    [Fact]
    public async Task RootChangedMidSave_RollsBack_ChangeGoesToLocalQueue()
    {
        using var state = new AppState(new AppConfigService(Path.Combine(_local, "config.json")), runBackgroundMaintenance: false);
        state.InizializzaCartella(_root);
        var operatore = state.Master.Operatori.Load().First(o => o.Ruolo == RuoloOperatore.Master);
        Assert.True(state.ImpostaOperatore(operatore.Nome, "1234"));

        var tc = new TestCase
        {
            Id = "TC-RENAME-0001", CreatoDa = operatore.Nome, ModificatoDa = operatore.Nome,
            DataCreazione = DateTime.Now, UltimaModifica = DateTime.Now, Descrizione = "autorevole"
        };
        tc.Componente.Add("VCM");
        state.TestCases.Save(tc, isNew: true);
        var path = state.TestCases.PercorsoPer(tc);
        var before = File.ReadAllBytes(path);

        using var vm = new TestCaseEditorViewModel(state, tc.Id, () => { }, _ => { });
        await vm.IniziaModificaCommand.ExecuteAsync(null);
        Assert.True(vm.InModifica);
        vm.TestCase.Descrizione = "modifica a meta' salvataggio";
        vm.ModificheNonSalvate = true;

        // L'AppState tiene handle aperti sulla radice (watcher): una vera rinomina e' impossibile qui. Si simula la SOSTITUZIONE della radice
        // cambiandone l'identita' (WorkspaceId) dopo la prima scrittura riuscita: la guardia reale della transazione la rileva.
        var cambiata = false;
        JsonIo.DopoScritturaRiuscita = p =>
        {
            if (cambiata || !p.StartsWith(_root, StringComparison.OrdinalIgnoreCase)) return;
            cambiata = true;
            // Identità del workspace sostituita (la data di creazione è solo un ripiego quando manca l'id): un'altra cartella con id diverso.
            var idFile = TestLoom.App.Services.WorkspaceIdentityService.SharedIdFile(new TestLoom.App.Services.DataPaths(_root));
            File.WriteAllText(idFile, "{\"WorkspaceId\":\"" + Guid.NewGuid() + "\"}");
        };

        Exception? errore = null;
        try { await vm.SalvaSicuroCommand.ExecuteAsync(null); }
        catch (Exception ex) { errore = ex; }
        JsonIo.DopoScritturaRiuscita = null;

        Assert.True(cambiata, "lo scenario deve cambiare la radice a meta' salvataggio");
        Assert.Null(errore);
        Assert.Equal(before, File.ReadAllBytes(path));                              // nessuna scrittura parziale
        Assert.True(state.PendingChanges!.PendingCount == 1, $"esito={vm.EsitoSalvataggio} errori={string.Join(";", vm.ErroriValidazione)}");
        Assert.Equal(1, state.PendingChanges!.PendingCount);                       // la modifica non e' persa
        Assert.Equal(TestCaseEditorViewModel.EsitoSalvataggioTest.SalvatoLocalmente, vm.EsitoSalvataggio);
        Assert.Null(WorkflowTransactionService.ActiveId);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "_ditm", "transactions"), "*.pending.json"));   // niente marker rimasto
    }
}
