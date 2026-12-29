using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Chiusura del dettaglio anomalia con modifiche non salvate: X ed Esc chiedono conferma, una volta sola.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public sealed class AnomaliaDettaglioChiusuraHeadlessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_AnomChiusura_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ModificheNonSalvate_ChiedonoConferma(bool conEsc, bool conferma) => LayoutHeadlessSessione.Esegui(() =>
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        state.Master.Operatori.Save([TestOperatori.Sigilla(new Operatore
        {
            Nome = "Master Anom", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Seed"
        })]);
        Assert.True(state.ImpostaOperatore("Master Anom", "1234"));
        var nc = new NonConformita { Id = "NC-1", Descrizione = "Prova" };
        state.NonConformita.Save(nc);
        var vm = new AnomaliaDettaglioViewModel(state, state.NonConformita.GetAll().Single());

        var precedente = ConfirmService.Handler;
        var domande = 0;
        var chiusa = false;
        var finestra = new AnomaliaDettaglioWindow { DataContext = vm };
        finestra.Closed += (_, _) => chiusa = true;
        try
        {
            ConfirmService.Handler = (_, _, _, _) => { domande++; return Task.FromResult(conferma); };
            LayoutHeadlessSessione.Mostra(finestra);
            vm.MotivoChiusura = "modifica non salvata";
            Assert.True(vm.HaModificheNonSalvate);

            if (conEsc) finestra.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            else finestra.Close();
            LayoutHeadlessSessione.Assesta(finestra);

            Assert.Equal(1, domande);
            Assert.Equal(conferma, chiusa);
        }
        finally
        {
            ConfirmService.Handler = (_, _, _, _) => Task.FromResult(true);
            if (!chiusa) finestra.Close();
            ConfirmService.Handler = precedente;
        }
    });
}
