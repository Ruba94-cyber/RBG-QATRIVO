using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Invio sulla riga selezionata della Lista Test apre il Test, con tastiera reale sulla DataGrid.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public sealed class TestCaseListInvioHeadlessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_Invio_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } }
    }

    [Fact]
    public void Invio_SullaRigaSelezionata_ApreQuelTest() => LayoutHeadlessSessione.Esegui(() =>
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        state.Master.Operatori.Save([TestOperatori.Sigilla(new Operatore
        {
            Nome = "Master Invio", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Seed"
        })]);
        Assert.True(state.ImpostaOperatore("Master Invio", "1234"));
        for (var i = 0; i < 3; i++)
            state.TestCases.Save(new TestCase { Id = $"TEST-{i}", Componente = "BCM", Veicolo = "VEI-1" }, isNew: true);

        var aperti = new List<string?>();
        using var vm = new TestCaseListViewModel(state, id => aperti.Add(id));
        var vista = new TestCaseListView { DataContext = vm };
        var finestra = new Window { Width = 1366, Height = 768, Content = vista };
        try
        {
            LayoutHeadlessSessione.Mostra(finestra);
            var griglia = vista.FindControl<DataGrid>("TabellaTest")!;
            griglia.SelectedIndex = 0;
            griglia.Focus();
            LayoutHeadlessSessione.Assesta(finestra);
            var atteso = ((TestCase)griglia.SelectedItem!).Id;

            finestra.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            LayoutHeadlessSessione.Assesta(finestra);

            Assert.Equal([atteso], aperti);
        }
        finally
        {
            finestra.Close();
        }
    });
}
