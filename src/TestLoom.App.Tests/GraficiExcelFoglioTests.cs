using ClosedXML.Excel;
using TestLoom.App.Models;
using TestLoom.App.Services;
using SkiaSharp;

namespace TestLoom.App.Tests;

/// <summary>Foglio "Grafici" dell'export Excel del Report (Category "Grafici"): tre immagini ad alta risoluzione, filtri
/// attivi e data in testa, tabelle dei dati coerenti con lo stesso filtro dell'export.</summary>
[Trait("Category", "Grafici")]
public class GraficiExcelFoglioTests : IDisposable
{
    private readonly string _dir;
    private readonly AppState _state;

    public GraficiExcelFoglioTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "TestLoomGraficiExcel_" + Guid.NewGuid().ToString("N"));
        SeedDemoDataService.Genera(_dir);
        _state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        _state.InizializzaCartella(_dir);
    }

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    [Fact]
    public void FoglioGrafici_TreImmaginiAdAltaRisoluzioneEFiltriInTesta()
    {
        var bytes = ReportService.GeneraExcel(new ReportFilter(), _state, "Operatore Prova A");
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var ws = wb.Worksheet("Grafici");
        var loc = LocalizationService.Instance;

        Assert.Equal(3, ws.Pictures.Count());
        Assert.Equal(loc.Traduci("FoglioGraficiTitolo"), ws.Cell(1, 1).GetString());
        Assert.Contains(loc.Traduci("GraficoNessunFiltro"), ws.Cell(2, 1).GetString());
        Assert.Contains("Operatore Prova A", ws.Cell(3, 1).GetString());
        foreach (var immagine in ws.Pictures)
        {
            using var bmp = SKBitmap.Decode(immagine.ImageStream);
            Assert.NotNull(bmp);
            Assert.True(bmp.Width >= GraficoRenderer.LarghezzaMinimaEsportazionePx, $"immagine {bmp.Width} px");
        }
    }

    [Fact]
    public void FoglioGrafici_ConFiltroEcu_TabellaCoperturaUgualeALoSnapshotDelFiltro()
    {
        var componente = _state.TestCases.GetAll().SelectMany(tc => tc.Componente).Distinct().First();
        var filtro = new ReportFilter { Componente = new List<string> { componente } };
        var bytes = ReportService.GeneraExcel(filtro, _state, "Operatore Prova A");

        var testFiltrati = _state.TestCases.GetAll().Where(filtro.Corrisponde).ToList();
        var attesi = GraficiDatiService.PerReport(_state.Master.Requisiti.Load(), testFiltrati,
            _state.NonConformita.GetByTestIds(testFiltrati.Select(tc => tc.Id).ToList()));
        var copertura = Assert.IsType<DatiCopertura>(attesi[0].Dati);

        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var ws = wb.Worksheet("Grafici");
        Assert.Contains(componente, ws.Cell(2, 1).GetString());

        var riga = TrovaRiga(ws, "Conforme");
        Assert.Equal(copertura.Conformi, ws.Cell(riga, 2).GetValue<long>());
        Assert.Equal(copertura.ConformiConDeviazioni, ws.Cell(riga + 1, 2).GetValue<long>());
        Assert.Equal(copertura.NonConformi, ws.Cell(riga + 2, 2).GetValue<long>());
        Assert.Equal(copertura.NonTestati, ws.Cell(riga + 3, 2).GetValue<long>());
    }

    [Fact]
    public void FoglioGrafici_TabellaEsitiConLaRigaTotaleDelloSnapshot()
    {
        var bytes = ReportService.GeneraExcel(new ReportFilter(), _state, "Operatore Prova A");
        var tuttiTest = _state.TestCases.GetAll().ToList();
        var attesi = GraficiDatiService.PerReport(_state.Master.Requisiti.Load(), tuttiTest, _state.NonConformita.GetAll());
        var esiti = Assert.IsType<DatiEsiti>(attesi[2].Dati);

        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var ws = wb.Worksheet("Grafici");
        var rigaTotale = Enumerable.Range(1, ws.LastRowUsed()!.RowNumber())
            .Last(r => ws.Cell(r, 1).GetString() == LocalizationService.Instance.Traduci("FoglioGraficiTabellaTotale"));
        Assert.Equal(esiti.PerVeicoloEsito.Sum(x => x.Valore), ws.Cell(rigaTotale, 2).GetValue<long>());
    }

    [Fact]
    public void FoglioGrafici_ImmaginiPiazzateSottoLeAltreSenzaSovrapporreLeTabelle()
    {
        var bytes = ReportService.GeneraExcel(new ReportFilter(), _state, "Operatore Prova A");
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var ws = wb.Worksheet("Grafici");
        var ancore = ws.Pictures.Select(p => p.TopLeftCell.Address.RowNumber).ToList();
        Assert.Equal(ancore.OrderBy(r => r), ancore);
        Assert.True(ancore[1] - ancore[0] >= 20, $"immagini troppo vicine: righe {string.Join(", ", ancore)}");
        Assert.True(ancore[2] - ancore[1] >= 20, $"immagini troppo vicine: righe {string.Join(", ", ancore)}");
    }

    private static int TrovaRiga(IXLWorksheet ws, string testo)
    {
        var ultima = ws.LastRowUsed()!.RowNumber();
        for (var r = 1; r <= ultima; r++)
            if (ws.Cell(r, 1).GetString() == testo) return r;
        throw new InvalidOperationException($"Riga «{testo}» non trovata nel foglio Grafici.");
    }

    [Fact]
    public void AndamentoNc_IncludeOggiEGestisceChiusaSenzaDataChiusura()
    {
        var oggi = DateTime.Now.Date;
        var inizio = oggi.AddDays(-45); // passo = 2 -> 45 non è divisibile per 2: prima oggi veniva escluso
        var ncApertaOggi = new NonConformita { Id = "NC-OGGI", DataApertura = oggi };
        var ncChiusaSenzaData = new NonConformita { Id = "NC-CHIUSA", DataApertura = inizio, StatoWorkflow = StatoAnomalia.Conclusa, DataChiusura = null };

        var punti = ReportService.AndamentoNc(new[] { ncApertaOggi, ncChiusaSenzaData });

        Assert.NotEmpty(punti);
        Assert.Equal(oggi, punti[^1].Data);
        Assert.Equal(1, punti[^1].Aperte);
        Assert.Equal(1, punti[^1].Chiuse);
    }

    [Fact]
    public async Task GeneraExcelVista_ConOriginePreparataFiltrata_GraficiFiltraNc()
    {
        const string ecuTarget = "Componente-FILTER-ONLY";
        const string ecuOther = "Componente-OTHER";

        var esempio = _state.TestCases.GetAll()
            .First(t => t.Esecuzioni.Count > 0 && t.Funzionalita.Count > 0 && t.Veicoli.Count > 0 && t.Componente.Count > 0);
        var ecuLista = _state.Master.Componente.Load();
        var ecuRef = ecuLista.FirstOrDefault(e => string.Equals(e.Nome, esempio.Componente[0], StringComparison.OrdinalIgnoreCase));
        var veicoliRef = ecuRef?.VeicoliAssociati.ToList() ?? esempio.Veicoli.ToList();
        var ecuPrima = ecuLista.ToList();
        ecuLista.Add(new Componente { Nome = ecuTarget, VeicoliAssociati = veicoliRef.ToList() });
        ecuLista.Add(new Componente { Nome = ecuOther, VeicoliAssociati = veicoliRef.ToList() });
        _state.Master.Componente.Save(ecuLista, ecuPrima);

        TestCase ClonaPerEcu(string id, string componente)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(esempio, JsonIo.Options);
            var clone = System.Text.Json.JsonSerializer.Deserialize<TestCase>(json, JsonIo.Options)!;
            clone.Uid = Guid.NewGuid();
            clone.Id = id;
            clone.Componente = componente;
            clone.RevisioneDati = 1;
            TestCaseFingerprint.Stamp(clone);
            foreach (var es in clone.Esecuzioni)
            {
                if (es.Dettagli != null) es.Dettagli.Componente = componente;
                es.Esito = Esito.NonConforme;
                es.Data = DateTime.Now.Date;
                foreach (var c in es.Condizioni)
                {
                    c.Componente = componente;
                    c.Esito = Esito.NonConforme;
                }
            }
            return clone;
        }

        var tcIn = ClonaPerEcu("TC-IN", ecuTarget);
        var tcOut = ClonaPerEcu("TC-OUT", ecuOther);
        _state.TestCases.Save(tcIn, isNew: true);
        _state.TestCases.Save(tcOut, isNew: true);
        var ncIn = new NonConformita { Id = "NC-IN", TestUid = tcIn.Uid, TestCaseId = tcIn.Id, DataApertura = DateTime.Now.Date };
        var ncOut = new NonConformita { Id = "NC-OUT", TestUid = tcOut.Uid, TestCaseId = tcOut.Id, DataApertura = DateTime.Now.Date };
        _state.NonConformita.Save(ncIn);
        _state.NonConformita.Save(ncOut);
        _state.TestCases.RefreshIndex();
        _state.NonConformita.RefreshIndex();

        using var vm = new TestLoom.App.ViewModels.ReportViewModel(_state, aggiornaInBackground: false);
        vm.FiltroEcu = ecuTarget;
        var (filtro, config, origine) = await vm.PreparaOrigineExportAsync();

        var bytes = ReportService.GeneraExcelVista(filtro, _state, "QA", config, origine, CancellationToken.None);
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var ws = wb.Worksheet("Grafici");
        var rigaData = TrovaRiga(ws, LocalizationService.Instance.Traduci("FoglioGraficiTabellaData")) + 1;
        Assert.Equal(1, ws.Cell(rigaData, 2).GetValue<int>()); // solo ncIn, non ncOut!
    }
}
