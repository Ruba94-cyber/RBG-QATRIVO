using ClosedXML.Excel;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Riassunto % per riga / per colonna opzionale (feedback 2026-11-30): spenti di default, governano UI, Excel e PDF, persistiti
/// nell'ultima selezione e nelle viste salvate (chiavi assenti = spenti). Il totale generale e' visibile se almeno uno e' acceso.</summary>
public sealed class ReportMatricePercentualiOpzionaliTests : IDisposable
{
    private readonly string _dir;
    private readonly AppState _state;

    public ReportMatricePercentualiOpzionaliTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "TestLoom_MatricePercOpz_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _state = TestStateFactory.Create();
        _state.InizializzaCartella(_dir);
        _state.Master.Veicoli.Save(new List<Veicolo> { new() { Nome = "Dalia A", GammaNome = "LCV" } });
        _state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM", VeicoliAssociati = ["Dalia A"] } });
        _state.Master.Funzionalita.Save(new List<Funzionalita> { new() { Nome = "Lettura guasto", Categorie = ["Diagnostica"] } });
        var tc = new TestCase { Id = "T-A", Componente = new EcuSelection(["BCM"]), Veicoli = ["Dalia A"], Funzionalita = ["Lettura guasto"] };
        tc.Esecuzioni.Add(new Esecuzione
        {
            Data = new DateTime(2026, 1, 1),
            Condizioni = [new Condizione { Funzionalita = "Lettura guasto", Esito = Esito.Conforme, Componente = new EcuSelection(["BCM"]) }],
        });
        _state.TestCases.Save(tc, isNew: true);
    }

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private static ConfigurazioneMatriceReport Config(bool righe, bool colonne) => new()
    {
        CampiX = [DimensioniMatrice.Componente],
        CampiY = [DimensioniMatrice.Funzionalita],
        PercentualeRighe = righe,
        PercentualeColonne = colonne,
    };

    private IXLWorksheet Foglio(ConfigurazioneMatriceReport config, out XLWorkbook wb)
    {
        wb = new XLWorkbook(new MemoryStream(ReportService.GeneraExcel(new ReportFilter(), _state, "Operatore Prova A", config)));
        return wb.Worksheet("Matrice configurabile");
    }

    [Fact]
    public void Configurazione_DefaultSpenti()
    {
        var config = new ConfigurazioneMatriceReport();
        Assert.False(config.PercentualeRighe);
        Assert.False(config.PercentualeColonne);
        Assert.False(config.MostraTotaleGenerale);
    }

    [Fact]
    public void Excel_FlagSpenti_NessunRiassuntoNeTotaleGenerale()
    {
        var ws = Foglio(Config(false, false), out var wb);
        using (wb)
        {
            Assert.DoesNotContain("Totale", ws.Cell(4, 1).GetString());
            Assert.Equal("BCM", ws.Cell(4, 2).GetString());          // intestazione di colonna senza riga di riassunto
            Assert.Equal("Lettura guasto", ws.Cell(5, 1).GetString());  // intestazione di riga senza riassunto
            Assert.Contains("%", ws.Cell(5, 2).GetString());         // le celle restano invariate
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Excel_OgniFlagGovernaIlProprioRiassunto_TotaleGeneraleSeAlmenoUno(bool righe, bool colonne)
    {
        var ws = Foglio(Config(righe, colonne), out var wb);
        using (wb)
        {
            Assert.Contains("Totale:", ws.Cell(4, 1).GetString());
            Assert.Equal(colonne, ws.Cell(4, 2).GetString().Contains('\n'));
            Assert.Equal(righe, ws.Cell(5, 1).GetString().Contains('\n'));
        }
    }

    [Fact]
    public void Pdf_TestiDeiRiassuntiSeguonoIFlag()
    {
        var risultato = ReportMatriceService.Genera(_state.TestCases.GetAll(), Config(false, false),
            _state.Master.Veicoli.Load(), _state.Master.Funzionalita.Load(), []);
        var riga = risultato.Righe.Single();

        var spenti = Config(false, false);
        Assert.Null(PdfReportService.TestoTotaleGeneraleMatrice(spenti, risultato));
        Assert.Null(PdfReportService.TestoTotaleRigaMatrice(spenti, riga));
        Assert.Null(PdfReportService.TestoTotaleColonnaMatrice(spenti, "100%"));
        Assert.True(PdfReportService.GeneraPdf(new ReportFilter(), _state, "Operatore Prova A", spenti).Length > 0);

        var soloRighe = Config(true, false);
        Assert.NotNull(PdfReportService.TestoTotaleGeneraleMatrice(soloRighe, risultato));
        Assert.NotNull(PdfReportService.TestoTotaleRigaMatrice(soloRighe, riga));
        Assert.Null(PdfReportService.TestoTotaleColonnaMatrice(soloRighe, "100%"));

        var soloColonne = Config(false, true);
        Assert.NotNull(PdfReportService.TestoTotaleGeneraleMatrice(soloColonne, risultato));
        Assert.Null(PdfReportService.TestoTotaleRigaMatrice(soloColonne, riga));
        Assert.Equal("100%", PdfReportService.TestoTotaleColonnaMatrice(soloColonne, "100%"));
        Assert.True(PdfReportService.GeneraPdf(new ReportFilter(), _state, "Operatore Prova A", Config(true, true)).Length > 0);
    }

    [Fact]
    public void ViewModel_DefaultSpenti_PersistitiNellUltimaSelezione()
    {
        var vm = new ReportViewModel(_state);
        Assert.False(vm.PercentualeRighe);
        Assert.False(vm.PercentualeColonne);
        Assert.False(vm.MostraTotaleGeneraleMatrice);

        vm.PercentualeColonne = true;
        Assert.True(vm.MostraTotaleGeneraleMatrice);

        var riaperto = new ReportViewModel(_state);
        Assert.False(riaperto.PercentualeRighe);
        Assert.True(riaperto.PercentualeColonne);
        Assert.True(riaperto.MostraTotaleGeneraleMatrice);
    }

    [Fact]
    public void VisteSalvate_FlagCatturatiERipristinati_VisteVecchieSenzaChiaviSpente()
    {
        var vm = new ReportViewModel(_state);
        vm.PercentualeRighe = true;
        vm.PercentualeColonne = true;
        var valori = vm.CatturaVistaReport();
        Assert.Equal("1", valori["PercentualeRighe"]);
        Assert.Equal("1", valori["PercentualeColonne"]);

        // Vista salvata prima della 7.7.0: nessuna chiave dei flag => riassunti spenti, nessun avviso.
        var vecchia = valori.Where(kv => kv.Key is not ("PercentualeRighe" or "PercentualeColonne"))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var mancanti = vm.ApplicaVistaReport(new VoceVistaReport { Nome = "Vecchia", Valori = vecchia });
        Assert.Empty(mancanti);
        Assert.False(vm.PercentualeRighe);
        Assert.False(vm.PercentualeColonne);
        Assert.False(vm.MostraTotaleGeneraleMatrice);

        Assert.Empty(vm.ApplicaVistaReport(new VoceVistaReport { Nome = "Nuova", Valori = valori }));
        Assert.True(vm.PercentualeRighe);
        Assert.True(vm.PercentualeColonne);
    }
}
