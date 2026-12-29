using System.Reflection;
using ClosedXML.Excel;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using Xunit;

namespace TestLoom.App.Tests;

public sealed class Wave5HardeningPerVehicleAndUxTests : IDisposable
{
    private readonly string _dir;

    public Wave5HardeningPerVehicleAndUxTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "TestLoom_Wave5_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private (AppState State, Guid UdtUid, Guid BancoUid, Guid VeicoloUid) CreateWorkspace()
    {
        var state = TestStateFactory.Create();
        state.InizializzaCartella(_dir);
        state.Master.Operatori.Save(new List<Operatore>
        {
            TestOperatori.Sigilla(new Operatore { Nome = "Master", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Seed" })
        });
        Assert.True(state.ImpostaOperatore("Master", "1234"));

        state.Master.Gamma.Save(new List<Gamma>
        {
            new() { Nome = "LCV", ModificatoDa = "Seed" },
            new() { Nome = "MHD", ModificatoDa = "Seed" },
        });
        state.Master.Veicoli.Save(new List<Veicolo>
        {
            new() { Nome = "Dalia MY24", GammaNome = "LCV", ModificatoDa = "Seed" },
            new() { Nome = "Banco-Test-Dalia MY24", GammaNome = "LCV", ModificatoDa = "Seed" },
            new() { Nome = "Evolution MY24", GammaNome = "MHD", ModificatoDa = "Seed" },
            new() { Nome = "Banco-Test-Evolution MY24", GammaNome = "MHD", ModificatoDa = "Seed" },
        });
        state.Master.Componente.Save(new List<Componente>
        {
            new() { Nome = "BCM", VeicoliAssociati = new() { "Dalia MY24", "Banco-Test-Dalia MY24" }, ModificatoDa = "Seed" },
            new() { Nome = "EMS", VeicoliAssociati = new() { "Evolution MY24", "Banco-Test-Evolution MY24" }, ModificatoDa = "Seed" },
        });
        state.Master.Funzionalita.Save(new List<Funzionalita>
        {
            new() { Nome = "Lettura guasti", Categorie = new() { "Diag. Base" }, ModificatoDa = "Seed" },
            new() { Nome = "Attuatori luci", Categorie = new() { "Diag. Avanzata" }, ModificatoDa = "Seed" },
        });

        var templates = state.Master.TestTemplate.Load();
        Guid EnsureTpl(string nome, params string[] strumenti)
        {
            var esistente = templates.FirstOrDefault(t => string.Equals(t.Nome, nome, StringComparison.OrdinalIgnoreCase));
            if (esistente != null)
            {
                esistente.StrumentiPreselezionati = strumenti.ToList();
                return esistente.Uid;
            }
            var t = new TestTemplate { Uid = Guid.NewGuid(), Nome = nome, StrumentiPreselezionati = strumenti.ToList(), ModificatoDa = "Seed" };
            templates.Add(t);
            return t.Uid;
        }
        var udtUid = EnsureTpl("UnitLogger", "UnitLogger");
        var bancoUid = EnsureTpl("Validazione Banco", "ValidationTool", "Guasto Injection");
        var veicoloUid = EnsureTpl("Validazione Veicolo", "Breakout Box");
        state.Master.TestTemplate.Save(templates);
        return (state, udtUid, bancoUid, veicoloUid);
    }

    [Fact]
    public void PhaseDMasterDeferredBatchScope_StagePatch_NonScrivePrimaDelPubblicaBatchUnico()
    {
        var (state, _, _, _) = CreateWorkspace();
        var reqA = new Requisito { Id = "REQ-A", Testo = "Req A", ModificatoDa = "Seed" };
        var reqB = new Requisito { Id = "REQ-B", Testo = "Req B", ModificatoDa = "Seed" };
        var reqs = state.Master.Requisiti.Load();
        reqs.Add(reqA);
        reqs.Add(reqB);
        state.Master.Requisiti.Save(reqs);

        // 1) Verifica rollback (Dispose senza PubblicaBatchUnico): nessuna voce guasto scritta.
        using (var scopeRollback = PhaseDMasterDeferredBatchScope.Begin())
        {
            state.Master.RequisitiDtc.Scrivi(new[]
            {
                new DtcScrittura(reqA, new[] { new DtcRequisito { Codice = "P0100", Componente = "BCM" } }, null)
            }, "Master");
            Assert.Empty(state.Master.RequisitiDtc.Voci(reqA));
        }
        Assert.Empty(state.Master.RequisitiDtc.Voci(reqA));

        // 2) Verifica commit (PubblicaBatchUnico): le voci diventano visibili solo dopo la pubblicazione.
        using (var scopeCommit = PhaseDMasterDeferredBatchScope.Begin())
        {
            state.Master.RequisitiDtc.Scrivi(new[]
            {
                new DtcScrittura(reqA, new[] { new DtcRequisito { Codice = "P0200", Componente = "BCM" } }, null)
            }, "Master");
            Assert.Empty(state.Master.RequisitiDtc.Voci(reqA));
            scopeCommit.PubblicaBatchUnico();
        }
        var lette = state.Master.RequisitiDtc.Voci(reqA);
        Assert.Single(lette);
        Assert.Equal("P0200", lette[0].Codice);
    }

    [Fact]
    public void GlobalSearchViewModel_Dispose_ImpostaFlagDisposed()
    {
        var (state, _, _, _) = CreateWorkspace();
        var vm = new GlobalSearchViewModel(state, _ => { }, debounceMs: 50);
        var campo = typeof(GlobalSearchViewModel).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(campo);
        Assert.False((bool)campo!.GetValue(vm)!);

        vm.Dispose();
        Assert.True((bool)campo.GetValue(vm)!);
    }

    [Fact]
    public void PianoTestVeicolo_FiltroVeicolo_NonInquinaConSoloBancoDiAltriVeicoli()
    {
        var (state, _, bancoUid, veicoloUid) = CreateWorkspace();
        var now = new DateTime(2026, 12, 18, 10, 0, 0);
        state.TestCases.Save(new TestCase
        {
            Id = "TC-BNC-D", TestTemplateUid = bancoUid, Componente = new EcuSelection(new[] { "BCM" }),
            Veicolo = "Banco-Test-Dalia MY24", Veicoli = new() { "Banco-Test-Dalia MY24" },
            Funzionalita = new() { "Lettura guasti" }, StrumentiUsati = new() { "ValidationTool" },
            Esecuzioni = new() { new() { Iterazione = 1, Data = now, Condizioni = new() { new() { Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Lettura guasti", Esito = Esito.Conforme } } } }
        }, isNew: true, null);
        state.TestCases.Save(new TestCase
        {
            Id = "TC-BNC-E", TestTemplateUid = bancoUid, Componente = new EcuSelection(new[] { "EMS" }),
            Veicolo = "Banco-Test-Evolution MY24", Veicoli = new() { "Banco-Test-Evolution MY24" },
            Funzionalita = new() { "Attuatori luci" }, StrumentiUsati = new() { "ValidationTool" },
            Esecuzioni = new() { new() { Iterazione = 1, Data = now, Condizioni = new() { new() { Componente = new EcuSelection(new[] { "EMS" }), Funzionalita = "Attuatori luci", Esito = Esito.Conforme } } } }
        }, isNew: true, null);
        state.TestCases.Save(new TestCase
        {
            Id = "TC-VEI-D", TestTemplateUid = veicoloUid, Componente = new EcuSelection(new[] { "BCM" }),
            Veicolo = "Dalia MY24", Veicoli = new() { "Dalia MY24" },
            Funzionalita = new() { "Lettura guasti" }, StrumentiUsati = new() { "Breakout Box" },
            Esecuzioni = new() { new() { Iterazione = 1, Data = now.AddHours(1), Condizioni = new() { new() { Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Lettura guasti", Esito = Esito.Conforme } } } }
        }, isNew: true, null);

        var extra = new FiltroReportDedicato { Veicoli = new[] { "Dalia MY24" } };
        var bytes = PianoTestReportService.GeneraExcelVeicolo(new ReportFilter(), state, "Master", filtriExtra: extra);
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var conf = wb.Worksheet("Confronto con Banco").RowsUsed().Skip(1).ToList();

        Assert.Single(conf);
        Assert.Equal("Dalia MY24", conf[0].Cell(1).GetFormattedString());
        Assert.Equal("Allineato OK", conf[0].Cell(12).GetFormattedString());
        Assert.DoesNotContain(conf, r => r.Cell(3).GetFormattedString() == "EMS");
    }

    [Fact]
    public void ReportViewModel_SuffissoNomeFilePerContesto_RifletteVeicoloOGamma()
    {
        var (state, _, _, _) = CreateWorkspace();
        var vm = new ReportViewModel(state, aggiornaInBackground: false);
        Assert.Equal("", vm.SuffissoNomeFilePerContesto());

        vm.FiltroVeicolo = "Dalia MY24";
        Assert.Equal("_Dalia_MY24", vm.SuffissoNomeFilePerContesto());

        vm.FiltroVeicolo = null;
        var filtroGamma = vm.FiltriMatrice.First(f => f.Dimensione.Id == DimensioniMatrice.Gamma).Filtro;
        filtroGamma.Ripopola(new[] { ("LCV", "LCV") });
        filtroGamma.Opzioni[0].Selezionato = true;
        Assert.Equal("_LCV", vm.SuffissoNomeFilePerContesto());
    }

    [Fact]
    public void MasterUnioneService_UnisciRequisitiD4d_UnisceDtcERimuoveArchivioOrigine()
    {
        var (state, _, _, _) = CreateWorkspace();
        var reqDst = new Requisito { Id = "REQ-DST", Testo = "Dest", ModificatoDa = "Seed" };
        RequisitoApplicabilita.ImpostaTipo(reqDst, TipoRequisito.Extra);
        var reqSrc = new Requisito { Id = "REQ-SRC", Testo = "Src", ModificatoDa = "Seed" };
        RequisitoApplicabilita.ImpostaTipo(reqSrc, TipoRequisito.Extra);
        var reqs = state.Master.Requisiti.Load().ToList();
        reqs.Add(reqDst);
        reqs.Add(reqSrc);
        state.Master.Requisiti.Save(reqs);

        var loaded = state.Master.Requisiti.Load();
        var srcSaved = loaded.First(r => r.Id == "REQ-SRC");
        var dstSaved = loaded.First(r => r.Id == "REQ-DST");
        state.Master.RequisitiDtc.Scrivi(new[]
        {
            new DtcScrittura(dstSaved, new[] { new DtcRequisito { Codice = "P0200", Componente = "BCM" } }, null),
            new DtcScrittura(srcSaved, new[] { new DtcRequisito { Codice = "P0100", Componente = "BCM" } }, null),
        }, "Seed");
        var srcUid = MasterEntityIdentityService.GetRequired(srcSaved);

        MasterUnioneService.Unisci(state, state.Master.Requisiti, "Requisito", "REQ-SRC", "REQ-DST", r => r.Id, new List<string>());

        var dstDopo = state.Master.Requisiti.Load().First(r => r.Id == "REQ-DST");
        var codiciDst = state.Master.RequisitiDtc.Voci(dstDopo).Select(v => v.Codice).OrderBy(c => c).ToArray();
        Assert.Equal(new[] { "P0100", "P0200" }, codiciDst);
        Assert.DoesNotContain(state.Master.Requisiti.Load(), r => r.Id == "REQ-SRC");
        Assert.Empty(state.Master.RequisitiDtc.Voci(srcSaved));
        Assert.False(state.Master.RequisitiDtc.ConteggiLeggeri().ContainsKey(srcUid));
    }

    [Fact]
    public void PhaseDMasterDeferredBatchScope_DueStagePatchSulloStessoCatalogo_PubblicaEVerificaSenzaFalsiConflitti()
    {
        var (state, _, _, _) = CreateWorkspace();
        var reqA = new Requisito { Id = "REQ-A", Testo = "Req A", ModificatoDa = "Seed" };
        RequisitoApplicabilita.ImpostaTipo(reqA, TipoRequisito.Extra);
        var reqB = new Requisito { Id = "REQ-B", Testo = "Req B", ModificatoDa = "Seed" };
        RequisitoApplicabilita.ImpostaTipo(reqB, TipoRequisito.Extra);
        var reqs = state.Master.Requisiti.Load().ToList();
        reqs.Add(reqA);
        reqs.Add(reqB);
        state.Master.Requisiti.Save(reqs);

        var loaded = state.Master.Requisiti.Load();
        var a = loaded.First(r => r.Id == "REQ-A");
        var b = loaded.First(r => r.Id == "REQ-B");

        using (var scope = PhaseDMasterDeferredBatchScope.Begin())
        {
            state.Master.RequisitiDtc.Scrivi(new[]
            {
                new DtcScrittura(a, new[] { new DtcRequisito { Codice = "P0100", Componente = "BCM" } }, null)
            }, "Master");
            state.Master.RequisitiDtc.Scrivi(new[]
            {
                new DtcScrittura(b, new[] { new DtcRequisito { Codice = "P0200", Componente = "BCM" } }, null)
            }, "Master");
            scope.PubblicaBatchUnico();
        }

        Assert.Equal("P0100", Assert.Single(state.Master.RequisitiDtc.Voci(a)).Codice);
        Assert.Equal("P0200", Assert.Single(state.Master.RequisitiDtc.Voci(b)).Codice);
    }

    [Fact]
    public void PianoTestVeicolo_TestMultiveicoloFiltrato_ConfrontoNonIncludeAltriVeicoli()
    {
        var (state, _, bancoUid, veicoloUid) = CreateWorkspace();
        var now = new DateTime(2026, 12, 18, 10, 0, 0);
        state.TestCases.Save(new TestCase
        {
            Id = "TC-BNC-D", TestTemplateUid = bancoUid, Componente = new EcuSelection(new[] { "BCM" }),
            Veicolo = "Banco-Test-Dalia MY24", Veicoli = new() { "Banco-Test-Dalia MY24" },
            Funzionalita = new() { "Lettura guasti" }, StrumentiUsati = new() { "ValidationTool" },
            Esecuzioni = new() { new() { Iterazione = 1, Data = now, Condizioni = new() { new() { Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Lettura guasti", Esito = Esito.Conforme } } } }
        }, isNew: true, null);
        state.TestCases.Save(new TestCase
        {
            Id = "TC-VEI-MULTI", TestTemplateUid = veicoloUid, Componente = new EcuSelection(new[] { "BCM" }),
            Veicolo = "Dalia MY24", Veicoli = new() { "Dalia MY24", "Evolution MY24" },
            Funzionalita = new() { "Lettura guasti" }, StrumentiUsati = new() { "Breakout Box" },
            Esecuzioni = new() { new() { Iterazione = 1, Data = now.AddHours(1), Condizioni = new() { new() { Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Lettura guasti", Esito = Esito.Conforme } } } }
        }, isNew: true, null);

        var bytes = PianoTestReportService.GeneraExcelVeicolo(
            new ReportFilter(), state, "Master",
            filtriExtra: new FiltroReportDedicato { Veicoli = new[] { "Dalia MY24" } });
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var conf = wb.Worksheet("Confronto con Banco").RowsUsed().Skip(1).ToList();

        Assert.Single(conf);
        Assert.Equal("Dalia MY24", conf[0].Cell(1).GetFormattedString());
        Assert.DoesNotContain(conf, r => r.Cell(1).GetFormattedString() == "Evolution MY24");
    }
}
