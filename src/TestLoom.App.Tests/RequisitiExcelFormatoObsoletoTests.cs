using ClosedXML.Excel;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Import Excel requisiti: il layout obsoleto Banco/Veicolo blocca l'intero import con un solo messaggio chiaro.</summary>
[Collection("Localization")]
public sealed class RequisitiExcelFormatoObsoletoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_ReqObs_" + Guid.NewGuid().ToString("N"));
    private readonly List<AppState> _stati = new();

    public void Dispose()
    {
        foreach (var s in _stati) { try { s.Dispose(); } catch { } }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } }
    }

    [Theory]
    [InlineData("Banco", "Veicolo")]
    [InlineData("Bench", "Vehicle")]
    [InlineData("Banc", "Véhicule")]
    [InlineData("banco", "VEICOLO")]
    public void FormatoObsoleto_RiconosceLeColonneStoricheInTuttiLeLingue(string colonnaC, string colonnaD) =>
        Assert.True(RequisitiExcelExportService.FormatoImportObsoleto(new[] { "Id", "Testo", colonnaC, colonnaD, "Ticketing" }));

    [Fact]
    public void FormatoNuovo_NonScattaMai()
    {
        Assert.False(RequisitiExcelExportService.FormatoImportObsoleto(new[] { "Id", "Testo", "Veicolo-componente Extra", "Sottoveicoli Extra", "Ticketing" }));
        Assert.False(RequisitiExcelExportService.FormatoImportObsoleto(new[] { "Id", "Testo" }));
    }

    [Fact]
    public void LeggiIntestazione_RestituisceLaRigaScelta()
    {
        var p = ScriviExcel(2, new[] { "Titolo" }, new[] { "Id", "Testo", "Banco", "Veicolo" }, new[] { "R9", "t", "x", "Dalia" });

        using var fs = File.OpenRead(p);
        var intestazione = ExcelImportService.LeggiIntestazione(fs, null, 2);

        Assert.Equal(new[] { "Id", "Testo", "Banco", "Veicolo" }, intestazione);
        Assert.True(RequisitiExcelExportService.FormatoImportObsoleto(intestazione));
    }

    [Fact]
    public void FileObsoleto_BloccaLImportIntero_ConUnSoloMessaggio()
    {
        var state = TestStateFactory.Create();
        _stati.Add(state);
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        var op = TestOperatori.Sigilla(new Operatore { Nome = "Master Obs", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Test" });
        var ops = state.Master.Operatori.Load().ToList(); ops.Add(op); state.Master.Operatori.Save(ops);
        Assert.True(state.ImpostaOperatore("Master Obs", "1234"));
        ConfirmService.Handler = (_, _, _, _) => Task.FromResult(true);
        var p = ScriviExcel(1, Array.Empty<string>(), new[] { "Id", "Testo", "Banco", "Veicolo" }, new[] { "R9", "testo", "x", "Dalia 24" });

        var vm = new RequisitiViewModel(state, TipoRequisito.Extra);
        vm.IniziaModificaCommand.AttendiModifica();
        vm.ImportaDaExcelCommand.Execute(new ImportExcelRichiesta(p, null, 1));

        Assert.DoesNotContain(vm.Items, r => r.Id == "R9");
        Assert.Contains(LocalizationService.Instance.Traduci("RequisitiImportFormatoObsoleto"), vm.MessaggioErrore ?? "");
    }

    private string ScriviExcel(int rigaIntestazione, string[] righePrecedenti, string[] intestazione, params string[][] righe)
    {
        Directory.CreateDirectory(_dir);
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Requisiti");
        var riga = 1;
        foreach (var titolo in righePrecedenti) ws.Cell(riga++, 1).Value = titolo;
        while (riga < rigaIntestazione) riga++;
        for (var c = 0; c < intestazione.Length; c++) ws.Cell(rigaIntestazione, c + 1).Value = intestazione[c];
        for (var r = 0; r < righe.Length; r++)
            for (var c = 0; c < righe[r].Length; c++) ws.Cell(rigaIntestazione + 1 + r, c + 1).Value = righe[r][c];
        var p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".xlsx");
        wb.SaveAs(p);
        return p;
    }
}
