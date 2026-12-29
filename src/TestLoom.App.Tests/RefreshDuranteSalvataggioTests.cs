using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// Un aggiornamento in background che parte mentre QUESTA app sta salvando vede il marker del proprio salvataggio. Non e' un altro PC:
/// l'app non deve andare in sola lettura (il Salva successivo verrebbe rifiutato fino al giro dopo) ne' annunciare un salvataggio interrotto.
/// </summary>
[Collection("SharedGuardStatics")]
public sealed class RefreshDuranteSalvataggioTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "testloom-refresh-save-" + Guid.NewGuid().ToString("N"));

    private static AppState Apri(string root)
    {
        Directory.CreateDirectory(root);
        var state = TestStateFactory.Create();
        state.InizializzaCartella(root);
        Assert.Equal(StatoCondivisione.Operativa, state.StatoCondivisione.Stato);
        return state;
    }

    private static string FileDaSalvare(AppState state) => Path.Combine(state.Paths.TestCasesDir, "testcase_T-REFRESH-0001.json");

    /// <summary>Esegue su un altro thread senza ereditare la transazione del chiamante (AsyncLocal), come il timer reale.</summary>
    private static Exception? SuAltroThread(Action azione)
    {
        Exception? errore = null;
        var t = new Thread(() => { try { azione(); } catch (Exception ex) { errore = ex; } });
        t.UnsafeStart();
        Assert.True(t.Join(TimeSpan.FromSeconds(60)), "l'aggiornamento non e' terminato");
        return errore;
    }

    [Fact]
    public void AggiornamentoDuranteIlProprioSalvataggio_NonMetteLAppInSolaLettura()
    {
        using var state = Apri(_root);
        using var tx = WorkflowTransactionService.Begin(state.Paths, "save-test:T-REFRESH-0001");
        WorkflowTransactionService.ProtectFile(FileDaSalvare(state));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "_ditm", "transactions"), "*.pending.json"));

        Assert.Null(SuAltroThread(() => state.RileggiDaDisco()));

        Assert.Equal(StatoCondivisione.Operativa, state.StatoCondivisione.Stato);
        tx.Rollback();
        Assert.True(state.PuoScrivere || state.EViewer);
    }

    [Fact]
    public async Task AggiornamentoInBackground_AttendeLaFineDelSalvataggioEPoiRilegge()
    {
        using var state = Apri(_root);
        using var tx = WorkflowTransactionService.Begin(state.Paths, "save-test:T-REFRESH-0001");
        WorkflowTransactionService.ProtectFile(FileDaSalvare(state));

        Task refresh;
        using (ExecutionContext.SuppressFlow()) refresh = Task.Run(() => state.RileggiDaDisco());
        await Task.Delay(300);
        Assert.False(refresh.IsCompleted, "l'aggiornamento doveva attendere la fine del salvataggio");
        // Un altro PC aggiunge una anomalia mentre l'aggiornamento aspetta: dopo l'attesa deve essere riletto davvero, non saltato.
        var altro = new NonConformita { Id = "NC-ALTRO-0001" };
        File.WriteAllText(state.Paths.NonConformitaFile(altro.Id), System.Text.Json.JsonSerializer.Serialize(altro, JsonIo.Options)); // non JsonIo: farebbe parte della transazione aperta
        Assert.DoesNotContain(state.NonConformita.GetAll(), n => n.Id == altro.Id);
        tx.Rollback();
        tx.Dispose();
        await refresh.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(StatoCondivisione.Operativa, state.StatoCondivisione.Stato);
        Assert.Contains(state.NonConformita.GetAll(), n => n.Id == altro.Id);
    }

    [Fact]
    public void SalvataggioDiUnAltroPc_MetteAncoraInSolaLettura_AncheConUnSalvataggioProprioInCorso()
    {
        using var state = Apri(_root);
        using var tx = WorkflowTransactionService.Begin(state.Paths, "save-test:T-REFRESH-0001");
        WorkflowTransactionService.ProtectFile(FileDaSalvare(state));
        var altro = new WorkflowTransactionMarker
        {
            Id = Guid.NewGuid(), DeviceId = "altro-pc", Device = "PC-ALTRO", MachineName = "PC-ALTRO", Description = "save-test:ALTRO",
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, LeaseSeconds = 180, SchemaVersion = 2, Phase = "Active"
        };
        JsonIo.WriteAtomic(Path.Combine(_root, "_ditm", "transactions", $"{altro.Id:N}.pending.json"), altro);

        Assert.Null(SuAltroThread(() => state.RileggiDaDisco()));

        Assert.Equal(StatoCondivisione.SolaLettura, state.StatoCondivisione.Stato);
        Assert.Contains("PC-ALTRO", state.StatoCondivisione.Messaggio);
        File.Delete(Path.Combine(_root, "_ditm", "transactions", $"{altro.Id:N}.pending.json"));
        tx.Rollback();
    }

    [Fact]
    public void SalvataggioAppenaIniziato_NonContaComeInterrotto()
    {
        using var state = Apri(_root);
        var residui = -1;
        // La cartella tx-* e' gia' visibile ma Begin non e' ancora tornato: e' il momento in cui parte il controllo di salute.
        WorkflowTransactionService.TransazioneVisibileTestHook = root =>
        {
            if (root == state.Paths.Root) residui = IncidentNoticeService.LocalTransactionLeftovers(root);
        };
        try { using var tx = WorkflowTransactionService.Begin(state.Paths, "save-test:T-REFRESH-0001"); tx.Rollback(); }
        finally { WorkflowTransactionService.TransazioneVisibileTestHook = null; }
        Assert.Equal(0, residui);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
