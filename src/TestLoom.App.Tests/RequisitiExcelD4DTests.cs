using ClosedXML.Excel;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Interscambio Excel dei requisiti (7.5.0): A Id, B Testo, C coppie Extra Veicolo-componente, D sottoveicoli Extra, E Ticketing.
/// Colonne C-E facoltative; su un requisito esistente i valori si aggiungono (unione), mai rimossi.</summary>
[Collection("Localization")]
public sealed class RequisitiExcelD4DTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_ReqD4D_" + Guid.NewGuid().ToString("N"));
    private readonly Func<string, string, string, string, Task<bool>>? _confirmOriginale = ConfirmService.Handler;
    private readonly List<AppState> _stati = new();

    public void Dispose()
    {
        ConfirmService.Handler = _confirmOriginale;
        foreach (var s in _stati) { try { s.Dispose(); } catch { } }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } }
    }

    private AppState CreaStato(params Requisito[] requisiti)
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        _stati.Add(state);
        var op = TestOperatori.Sigilla(new Operatore { Nome = "Master Extra", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Test" });
        var ops = state.Master.Operatori.Load().ToList(); ops.Add(op); state.Master.Operatori.Save(ops);
        Assert.True(state.ImpostaOperatore("Master Extra", "1234"));
        state.Master.Veicoli.Save(new List<Veicolo> { new() { Nome = "Dalia 24" }, new() { Nome = "eDalia 24" }, new() { Nome = "Vecchio", Archiviata = true } });
        state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM" }, new() { Nome = "ABS" } });
        if (requisiti.Length > 0) state.Master.Requisiti.Save(requisiti.ToList());
        ConfirmService.Handler = (_, _, _, _) => Task.FromResult(true);
        return state;
    }

    private static Requisito Extra(string id, params (string V, string E)[] coppie)
    {
        var r = new Requisito { Id = id, Testo = "Testo " + id, UltimaModifica = DateTime.Now, ModificatoDa = "Test" };
        RequisitoApplicabilita.ImpostaTipo(r, TipoRequisito.Extra);
        if (coppie.Length > 0) r.VeicoliEcuD4D = coppie.Select(c => new RequisitoVeicoloEcu { Veicolo = c.V, Componente = c.E }).ToList();
        return r;
    }

    private string Excel(int colonne, params string[][] righe)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Requisiti");
        var intest = new[] { "Id", "Testo", "Veicolo-componente Extra", "Sottoveicoli Extra", "Ticketing" };
        for (var c = 0; c < colonne; c++) ws.Cell(1, c + 1).Value = intest[c];
        for (var r = 0; r < righe.Length; r++)
            for (var c = 0; c < righe[r].Length; c++) ws.Cell(r + 2, c + 1).Value = righe[r][c];
        var p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".xlsx");
        wb.SaveAs(p);
        return p;
    }

    private static RequisitiViewModel Apri(AppState state, string percorso, TipoRequisito scheda = TipoRequisito.Extra)
    {
        var vm = new RequisitiViewModel(state, scheda);
        vm.IniziaModificaCommand.AttendiModifica();
        vm.ImportaDaExcelCommand.Execute(new ImportExcelRichiesta(percorso, null, 1));
        return vm;
    }

    private static string Coppie(Requisito r) => string.Join(";", (r.VeicoliEcuD4D ?? new()).Select(c => c.Veicolo + "|" + c.Componente));
    private static string Sv(Requisito r) => string.Join(";", RequisitoApplicabilita.SottoveicoliDi(r));
    private static string Pol(Requisito r) => string.Join(";", RequisitoPolarionRegole.Tutti(r).Select(l => l.ToString()));

    [Fact]
    public void FileASoleDueColonne_NonCancellaCoppieSottoveicoliECollegamentiEsistenti()
    {
        var r1 = Extra("R1", ("Dalia 24", "BCM"));
        RequisitoApplicabilita.ImpostaSottoveicoli(r1, new[] { "Dalia 24" });
        RequisitoPolarionRegole.ImpostaTutti(r1, new[] { new RequisitoPolarionLink("REQ_PROJ", "REQ-1") });
        var state = CreaStato(r1);
        var vm = Apri(state, Excel(2, new[] { "R1", "Testo nuovo" }, new[] { "R2", "Altro" }));
        Assert.False(vm.HaMessaggioErrore);
        var dopo = vm.Items.Single(x => x.Id == "R1");
        Assert.Equal("Dalia 24|BCM", Coppie(dopo));
        Assert.Equal("Dalia 24", Sv(dopo));
        Assert.Equal("REQ_PROJ/REQ-1", Pol(dopo));
        var r2 = vm.Items.Single(x => x.Id == "R2");
        Assert.Null(r2.VeicoliEcuD4D);
        Assert.Empty(RequisitoApplicabilita.SottoveicoliDi(r2));
    }

    [Fact]
    public void ColonnaCVuota_NonCancellaLeCoppieEsistenti()
    {
        var state = CreaStato(Extra("R1", ("Dalia 24", "BCM")));
        var vm = Apri(state, Excel(5, new[] { "R1", "x", "", "", "" }));
        Assert.False(vm.HaMessaggioErrore);
        Assert.Equal("Dalia 24|BCM", Coppie(vm.Items.Single(x => x.Id == "R1")));
    }

    [Fact]
    public void ColonnaC_AggiungeCoppieSenzaPerdereQuelleEsistenti_ESuNuoviRequisiti()
    {
        var state = CreaStato(Extra("R1", ("Dalia 24", "BCM")));
        var vm = Apri(state, Excel(3,
            new[] { "R1", "x", "Dalia 24|BCM; eDalia 24|ABS" },
            new[] { "R9", "Nuovo", "eDalia 24|BCM" }));
        Assert.False(vm.HaMessaggioErrore);
        Assert.Equal("Dalia 24|BCM;eDalia 24|ABS", Coppie(vm.Items.Single(x => x.Id == "R1")));
        var r9 = vm.Items.Single(x => x.Id == "R9");
        Assert.Equal("eDalia 24|BCM", Coppie(r9));
        Assert.True(RequisitoApplicabilita.ED4D(r9));
        // Undo ripristina le coppie originali di R1.
        vm.AnnullaUltimoImportCommand.Execute(null);
        Assert.Equal("Dalia 24|BCM", Coppie(vm.Items.Single(x => x.Id == "R1")));
        Assert.DoesNotContain(vm.Items, x => x.Id == "R9");
    }

    [Fact]
    public void ColonnaC_FormatoNonValidoOMasterSconosciuto_BloccaTuttoSenzaModifiche()
    {
        var state = CreaStato(Extra("R1", ("Dalia 24", "BCM")));
        var vm = Apri(state, Excel(3, new[] { "R1", "x", "Dalia 24|ABS" }, new[] { "R2", "x", "SoloVeicolo" }));
        Assert.True(vm.HaMessaggioErrore);
        Assert.DoesNotContain(vm.Items, x => x.Id == "R2");
        Assert.Equal("Dalia 24|BCM", Coppie(vm.Items.Single(x => x.Id == "R1")));
    }

    [Fact]
    public void ColonnaC_VeicoloOEcuNonNeiMaster_Bloccata()
    {
        var state = CreaStato(Extra("R1", ("Dalia 24", "BCM")));
        var vm2 = Apri(state, Excel(3, new[] { "R3", "x", "Fantasma|BCM" }));
        Assert.True(vm2.HaMessaggioErrore);
        Assert.DoesNotContain(vm2.Items, x => x.Id == "R3");
    }

    [Fact]
    public void ColonnaC_VeicoloFuoriDaiSottoveicoliDelRequisito_BloccaTuttoSenzaModifiche()
    {
        var r1 = Extra("R1", ("Dalia 24", "BCM"));
        RequisitoApplicabilita.ImpostaSottoveicoli(r1, new[] { "Dalia 24" });
        var state = CreaStato(r1, Extra("R5"));
        var vm = Apri(state, Excel(3,
            new[] { "R5", "x", "eDalia 24|ABS" },
            new[] { "R1", "x", "eDalia 24|ABS" }));
        Assert.True(vm.HaMessaggioErrore);
        Assert.Contains("eDalia 24", vm.MessaggioErrore);
        Assert.Equal("Dalia 24|BCM", Coppie(vm.Items.Single(x => x.Id == "R1")));
        Assert.Null(vm.Items.Single(x => x.Id == "R5").VeicoliEcuD4D);
    }

    [Fact]
    public void ColonnaC_VeicoloAmmessoDaiSottoveicoli_AggiungeLaCoppia()
    {
        var r1 = Extra("R1", ("Dalia 24", "BCM"));
        RequisitoApplicabilita.ImpostaSottoveicoli(r1, new[] { "Dalia 24", "eDalia 24" });
        var state = CreaStato(r1);
        var vm = Apri(state, Excel(3, new[] { "R1", "x", "eDalia 24|ABS" }));
        Assert.False(vm.HaMessaggioErrore);
        Assert.Equal("Dalia 24|BCM;eDalia 24|ABS", Coppie(vm.Items.Single(x => x.Id == "R1")));
    }

    // === Colonna D: sottoveicoli Extra (7.5.0) ===

    [Fact]
    public void ColonnaD_NuovoRequisito_ImportaISottoveicoli()
    {
        var state = CreaStato();
        var vm = Apri(state, Excel(4, new[] { "R1", "x", "", "Dalia 24; eDalia 24" }));
        Assert.False(vm.HaMessaggioErrore);
        var r1 = vm.Items.Single(x => x.Id == "R1");
        Assert.True(RequisitoApplicabilita.ED4D(r1));
        Assert.Equal("Dalia 24;eDalia 24", Sv(r1));
    }

    [Fact]
    public void ColonnaD_RequisitoEsistente_UnioneSenzaDuplicatiMaiRimossi()
    {
        var r1 = Extra("R1");
        RequisitoApplicabilita.ImpostaSottoveicoli(r1, new[] { "Dalia 24" });
        var state = CreaStato(r1);
        var vm = Apri(state, Excel(4, new[] { "R1", "x", "", "dalia 24\neDalia 24" }));
        Assert.False(vm.HaMessaggioErrore);
        var dopo = vm.Items.Single(x => x.Id == "R1");
        Assert.Equal("Dalia 24;eDalia 24", Sv(dopo));
        Assert.Contains(dopo.Changelog, c => c.Campo == nameof(Requisito.SottoveicoliD4DTesto));
        vm.AnnullaUltimoImportCommand.Execute(null);
        Assert.Equal("Dalia 24", Sv(vm.Items.Single(x => x.Id == "R1")));
    }

    [Theory]
    [InlineData("Fantasma")]
    [InlineData("Vecchio")] // archiviato: il selettore della UI non lo propone
    public void ColonnaD_VeicoloNonInAnagraficaAttiva_BloccaTutto(string veicolo)
    {
        var state = CreaStato(Extra("R1"));
        var vm = Apri(state, Excel(4, new[] { "R1", "x", "", "Dalia 24; " + veicolo }, new[] { "R2", "y", "", "Dalia 24" }));
        Assert.True(vm.HaMessaggioErrore);
        Assert.Contains(veicolo, vm.MessaggioErrore);
        Assert.DoesNotContain(vm.Items, x => x.Id == "R2");
        Assert.Empty(RequisitoApplicabilita.SottoveicoliDi(vm.Items.Single(x => x.Id == "R1")));
    }

    [Fact]
    public void ColonnaD_CoppieDelFileFuoriDaiSottoveicoliDelFile_Bloccata()
    {
        var state = CreaStato();
        var vm = Apri(state, Excel(4, new[] { "R1", "x", "eDalia 24|ABS", "Dalia 24" }));
        Assert.True(vm.HaMessaggioErrore);
        Assert.Contains("eDalia 24", vm.MessaggioErrore);
        Assert.DoesNotContain(vm.Items, x => x.Id == "R1");
    }

    [Fact]
    public void ColonnaD_RestringereEscludendoCoppieEsistenti_Bloccata()
    {
        // R1 vale per tutti i veicoli e ha una coppia su eDalia 24: importare il solo sottoveicolo Dalia 24 la escluderebbe
        // (stessa regola del selettore UI: "rimuovi prima i componenti associate ai veicoli esclusi").
        var state = CreaStato(Extra("R1", ("eDalia 24", "ABS")));
        var vm = Apri(state, Excel(4, new[] { "R1", "x", "", "Dalia 24" }));
        Assert.True(vm.HaMessaggioErrore);
        Assert.Empty(RequisitoApplicabilita.SottoveicoliDi(vm.Items.Single(x => x.Id == "R1")));
    }

    [Fact]
    public void SchedaStandard_ConColonnaDValorizzata_VieneRifiutata()
    {
        var state = CreaStato();
        var vm = Apri(state, Excel(4, new[] { "S1", "x", "", "Dalia 24" }), TipoRequisito.Standard);
        Assert.True(vm.HaMessaggioErrore);
        Assert.DoesNotContain(vm.Items, x => x.Id == "S1");
    }

    // === Colonna E: collegamenti Ticketing multipli (7.5.0) ===

    [Fact]
    public void ColonnaE_RequisitoEsistente_UnioneDeiCollegamentiSenzaDuplicatiNeSostituzioni()
    {
        var r1 = Extra("R1");
        RequisitoPolarionRegole.ImpostaTutti(r1, new[] { new RequisitoPolarionLink("REQ_PROJ", "REQ-1") });
        var state = CreaStato(r1);
        var vm = Apri(state, Excel(5, new[] { "R1", "x", "", "", "req_proj/req-1; OTHER/REQ-9\nREQ_PROJ/REQ-2" }));
        Assert.False(vm.HaMessaggioErrore);
        var dopo = vm.Items.Single(x => x.Id == "R1");
        Assert.Equal("REQ_PROJ/REQ-1;OTHER/REQ-9;REQ_PROJ/REQ-2", Pol(dopo));
        Assert.Equal("REQ_PROJ", dopo.PolarionProgetto); // il primo collegamento resta quello che vedono i client vecchi
        Assert.Equal("REQ-1", dopo.PolarionWorkItemId);
    }

    [Fact]
    public void ColonnaE_SegmentoNonValido_BloccaTuttoSenzaPerdereNulla()
    {
        var state = CreaStato(Extra("R1"));
        var vm = Apri(state, Excel(5, new[] { "R1", "x", "", "", "REQ_PROJ/REQ-1; non valido" }));
        Assert.True(vm.HaMessaggioErrore);
        Assert.Contains("non valido", vm.MessaggioErrore);
        Assert.Empty(RequisitoPolarionRegole.Tutti(vm.Items.Single(x => x.Id == "R1")));
    }

    [Fact]
    public async Task EsportaExcelVerso_ScriveLeSoleRichiesteDellaSchedaCorrenteNelFormatoDiImport()
    {
        var standard = new Requisito { Id = "S1", Testo = "std", UltimaModifica = DateTime.Now, ModificatoDa = "Test" };
        var state = CreaStato(Extra("R1", ("Dalia 24", "BCM")), standard);
        var vm = new RequisitiViewModel(state, TipoRequisito.Extra);
        var file = Path.Combine(_dir, "export-vm.xlsx");
        await vm.EsportaExcelVerso(file);
        using var wb = new XLWorkbook(file);
        var ws = wb.Worksheet(RequisitiExcelExportService.NomeFoglio);
        Assert.Equal("R1", ws.Cell(2, 1).GetString());
        Assert.Equal("Dalia 24|BCM", ws.Cell(2, 3).GetString());
        Assert.True(ws.Cell(3, 1).IsEmpty());
        Assert.True(vm.HaMessaggio);
    }

    [Fact]
    public void RoundTrip_EsportaPoiImportaSuCatalogoVuotoRicostruisceCoppieSottoveicoliECollegamenti()
    {
        var r1 = Extra("R1", ("Dalia 24", "BCM"), ("eDalia 24", "ABS"));
        RequisitoApplicabilita.ImpostaSottoveicoli(r1, new[] { "Dalia 24", "eDalia 24" });
        RequisitoPolarionRegole.ImpostaTutti(r1, new[] { new RequisitoPolarionLink("REQ_PROJ", "REQ-1"), new RequisitoPolarionLink("OTHER", "REQ-2") });
        var sorgente = new[] { r1, Extra("R2") };
        var file = Path.Combine(_dir, "export.xlsx");
        Directory.CreateDirectory(_dir);
        RequisitiExcelExportService.Esporta(sorgente, file);

        using (var wb = new XLWorkbook(file))
        {
            var ws = wb.Worksheet(RequisitiExcelExportService.NomeFoglio);
            Assert.Equal(new[] { "Id", "Testo", "Veicolo-componente Extra", "Sottoveicoli Extra", "Ticketing" },
                Enumerable.Range(1, 5).Select(c => ws.Cell(1, c).GetString()).ToArray());
            Assert.True(ws.Cell(1, 6).IsEmpty());
            Assert.Equal("Dalia 24|BCM; eDalia 24|ABS", ws.Cell(2, 3).GetString());
            Assert.Equal("Dalia 24; eDalia 24", ws.Cell(2, 4).GetString());
            Assert.Equal("REQ_PROJ/REQ-1; OTHER/REQ-2", ws.Cell(2, 5).GetString());
            Assert.Equal("", ws.Cell(3, 3).GetString());
        }

        var state = CreaStato();
        var vm = Apri(state, file);
        Assert.False(vm.HaMessaggioErrore);
        var importato = vm.Items.Single(x => x.Id == "R1");
        Assert.Equal("Dalia 24|BCM;eDalia 24|ABS", Coppie(importato));
        Assert.Equal("Dalia 24;eDalia 24", Sv(importato));
        Assert.Equal("REQ_PROJ/REQ-1;OTHER/REQ-2", Pol(importato));
        Assert.Null(vm.Items.Single(x => x.Id == "R2").VeicoliEcuD4D);
    }

    [Fact]
    public void SchedaStandard_ConColonnaCValorizzata_VieneRifiutata()
    {
        var state = CreaStato();
        var vm = Apri(state, Excel(3, new[] { "S1", "x", "Dalia 24|BCM" }), TipoRequisito.Standard);
        Assert.True(vm.HaMessaggioErrore);
        Assert.DoesNotContain(vm.Items, x => x.Id == "S1");
    }
}
