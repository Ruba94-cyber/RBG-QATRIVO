using ClosedXML.Excel;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using Xunit;

namespace TestLoom.App.Tests;

/// <summary>Regressioni dei report dedicati: i numeri si leggono dalle cartelle generate.</summary>
public sealed partial class ReportDedicatiCorrettiviTests : IDisposable
{
    private static readonly DateTime Giorno = new(2026, 12, 10, 9, 0, 0);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_RepCorr_" + Guid.NewGuid().ToString("N"));
    private readonly AppState _state;
    private readonly Guid _udt, _banco, _veicolo;

    public ReportDedicatiCorrettiviTests()
    {
        Directory.CreateDirectory(_dir);
        _state = TestStateFactory.Create();
        _state.InizializzaCartella(_dir);
        _state.Master.Operatori.Save(new List<Operatore>
        {
            TestOperatori.Sigilla(new Operatore { Nome = "Master", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Seed" })
        });
        Assert.True(_state.ImpostaOperatore("Master", "1234"));
        _state.Master.Gamma.Save(new List<Gamma> { new() { Nome = "LCV", ModificatoDa = "Seed" } });
        _state.Master.Veicoli.Save(new[] { "Dalia", "Bus", "Banco-Test-Dalia" }
            .Select(n => new Veicolo { Nome = n, GammaNome = "LCV", ModificatoDa = "Seed" }).ToList());
        _state.Master.Componente.Save(new[] { "BCM", "ECM" }
            .Select(n => new Componente { Nome = n, VeicoliAssociati = new() { "Dalia", "Bus", "Banco-Test-Dalia" }, ModificatoDa = "Seed" }).ToList());
        _state.Master.Funzionalita.Save(new List<Funzionalita>
        {
            new() { Nome = "Luci", Categorie = new() { "Base", "Extra" }, ModificatoDa = "Seed" },
            new() { Nome = "Guasti", Categorie = new() { "Base" }, ModificatoDa = "Seed" },
        });
        var templates = _state.Master.TestTemplate.Load();
        Guid Tpl(string nome, params string[] strumenti)
        {
            var t = templates.FirstOrDefault(x => x.Nome.Equals(nome, StringComparison.OrdinalIgnoreCase));
            if (t == null) templates.Add(t = new TestTemplate { Uid = Guid.NewGuid(), Nome = nome, ModificatoDa = "Seed" });
            t.StrumentiPreselezionati = strumenti.ToList();
            return t.Uid;
        }
        _udt = Tpl("UnitLogger", "UnitLogger");
        _banco = Tpl("Validazione Banco", "ValidationTool", "Guasto Injection");
        _veicolo = Tpl("Validazione Veicolo", "Breakout Box");
        _state.Master.TestTemplate.Save(templates);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private TestCase Salva(string id, Guid tpl, string[] veicoli, string[] componente, string[] funz, DateTime? data = null, params Condizione[] ops)
    {
        var tc = new TestCase
        {
            Id = id, TestTemplateUid = tpl, Componente = new EcuSelection(componente), Veicolo = veicoli[0], Veicoli = veicoli.ToList(),
            Funzionalita = funz.ToList(), DataCreazione = Giorno, UltimaModifica = data ?? Giorno, ModificatoDa = "Master", CreatoDa = "Master",
            StrumentiUsati = tpl == _udt ? new() { "UnitLogger" } : tpl == _banco ? new() { "ValidationTool", "Guasto Injection" } : new() { "Breakout Box" },
        };
        if (ops.Length > 0)
            tc.Esecuzioni.Add(new Esecuzione { Iterazione = 1, Data = data ?? Giorno, Operatore = "Master", Condizioni = ops.ToList() });
        _state.TestCases.Save(tc, isNew: true, null);
        return tc;
    }

    private static Condizione Op(string funz, Esito esito, string componente = "BCM") =>
        new() { Componente = new EcuSelection(new[] { componente }), Funzionalita = funz, Esito = esito };

    private static Condizione Guasto(string codice, Esito esito, PassoDtc passo = PassoDtc.Validazione, string componente = "BCM", string? veicolo = null) =>
        new() { Componente = new EcuSelection(new[] { componente }), Guasto = codice, DtcPasso = passo, Esito = esito, DtcVeicolo = veicolo };

    private static XLWorkbook Apri(byte[] b) => new(new MemoryStream(b));
    private XLWorkbook Dfc(ReportFilter? f = null, FiltroReportDedicato? x = null) =>
        Apri(DiagnosiDfcReportService.GeneraExcel(f ?? new(), _state, "Master", filtriExtra: x));
    private XLWorkbook Banco(ReportFilter? f = null, FiltroReportDedicato? x = null) =>
        Apri(PianoTestReportService.GeneraExcelBanco(f ?? new(), _state, "Master", filtriExtra: x));
    private XLWorkbook Veicolo(ReportFilter? f = null, FiltroReportDedicato? x = null) =>
        Apri(PianoTestReportService.GeneraExcelVeicolo(f ?? new(), _state, "Master", filtriExtra: x));

    /// <summary>Righe di un foglio tabellare (intestazione in riga 1) come dizionari colonna -> testo.</summary>
    private static List<Dictionary<string, string>> Righe(XLWorkbook wb, string foglio)
    {
        var ws = wb.Worksheet(foglio);
        var h = ws.Row(1).CellsUsed().ToDictionary(c => c.Address.ColumnNumber, c => c.GetFormattedString());
        return ws.RowsUsed().Skip(1).Select(r => h.ToDictionary(k => k.Value, k => r.Cell(k.Key).GetFormattedString())).ToList();
    }

    private static string Kpi(XLWorkbook wb, string foglio, string colonna)
    {
        var ws = wb.Worksheet(foglio);
        var col = ws.Row(4).CellsUsed().First(c => c.GetString() == colonna).Address.ColumnNumber;
        return ws.Cell(5, col).GetFormattedString();
    }

    private static string Pct(double v) => v.ToString("0.0%");

    [Fact]
    public void ReportBancoEVeicolo_SeguonoIPianiWord()
    {
        _state.Master.Requisiti.Save(new List<Requisito>
        {
            new() { Id = "R1", Testo = "Accesso Gateway", ModificatoDa = "Seed" }, new() { Id = "R2", Testo = "Mai provato", ModificatoDa = "Seed" },
            new() { Id = "R3", Testo = "Archiviato", Archiviata = true, ModificatoDa = "Seed" },
            new() { Id = "R4", Testo = "Solo Bus", VeicoliEcuD4D = new() { new RequisitoVeicoloEcu { Veicolo = "Bus", Componente = "BCM" } }, ModificatoDa = "Seed" },
        });
        var validationtool = Op("Luci", Esito.NonConforme);
        validationtool.ValoriStrumenti["ValidationTool::Comando (Service)"] = "31 01";
        validationtool.ValoriStrumenti["ValidationTool::Risposta attesa/ottenuta"] = "7F 31 34";
        var tb = Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, validationtool, Guasto("P1", Esito.Conforme), Guasto("P2", Esito.DaEseguire));
        tb.RequisitoId.Add("R1");
        _state.TestCases.Save(tb, isNew: false, null);
        Salva("V1", _veicolo, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, Op("Luci", Esito.Conforme));
        var daily = new FiltroReportDedicato { Veicoli = new[] { "Dalia" } };

        static string[] Intestazioni(XLWorkbook wb, string foglio, int prime) =>
            wb.Worksheet(foglio).Row(1).CellsUsed().Take(prime).Select(c => c.GetString()).ToArray();
        static (string Stato, string Valore, string Dettaglio)[] Criteri(XLWorkbook wb) => wb.Worksheet("Criteri di completamento").RowsUsed()
            .Where(r => r.RowNumber() > 4).Select(r => (r.Cell(2).GetString(), r.Cell(3).GetString(), r.Cell(4).GetString())).ToArray();

        using (var b = Banco(x: daily))
        {
            Assert.Equal(new[] { "Componente", "Veicolo / Banco", "Comando", "ID", "Risposta", "ADA", "SGW", "Componente Status", "Diagnostic Session", "Description ID", "Esito", "Note" }, Intestazioni(b, "Test On Bench", 12));
            Assert.Equal(new[] { "ID", "Componente", "Veicolo / Banco", "Operazione", "Stato chiave/nottolino", "Scenario", "Transizioni", "Guasto atteso", "Parametri correlati", "Esito", "Note" }, Intestazioni(b, "Guasto Injection", 11));
            var bench = Assert.Single(Righe(b, "Test On Bench"));
            Assert.Equal(("31 01", "7F 31 34", Esito.NonConforme.Label()), (bench["Comando"], bench["Risposta"], bench["Esito"]));
            Assert.Equal(new[] { "0-1", "0-2" }, Righe(b, "Guasto Injection").Select(r => r["ID"]));
            // Il requisito mai provato compare; quello archiviato e quello Extra di un altro veicolo no.
            Assert.Equal(new[] { "R1:Non Conforme", "R2:Non Testato" }, Righe(b, "Copertura Requisiti (Banco)").Select(r => $"{r["Requisito"]}:{r["Esito"]}"));
            var criteri = Criteri(b);
            Assert.Equal(("Non soddisfatto", "1 su 2 (50.0%)", "R2"), (criteri[0].Stato, criteri[0].Valore.Replace(',', '.'), criteri[0].Dettaglio));
            Assert.Equal(("Non soddisfatto", "R1 (Non Conforme senza NC)"), (criteri[1].Stato, criteri[1].Dettaglio));
            Assert.Equal("Non soddisfatto", criteri[2].Stato);
            Assert.Equal("Da verificare nel report a veicolo", criteri[3].Stato);
            Assert.Contains("Versione ValidationTool", Assert.Single(Righe(b, "Baseline di test"))["Dati mancanti"]);
        }
        // Con un filtro in piu' il report e' parziale: nessun criterio puo' dirsi soddisfatto.
        using (var filtrato = Banco(x: new FiltroReportDedicato { Veicoli = new[] { "Dalia" }, Esiti = new[] { "OK" } }))
            Assert.DoesNotContain(Criteri(filtrato), c => c.Stato == "Soddisfatto");
        using (var v = Veicolo(x: daily))
        {
            Assert.Equal(new[] { "Veicolo", "Componente", "Azione", "PIN", "Segnale inviato", "Segnali letti", "Risultato atteso", "Stato veicolo", "Reazione osservata", "Esito", "Note" }, Intestazioni(v, "Test a Veicolo", 11));
            Assert.Equal("V1", Assert.Single(Righe(v, "Test a Veicolo"))["ID Test"]);
            var criteri = Criteri(v);
            Assert.Equal(5, criteri.Length);
            Assert.Contains("BCM / Luci", criteri[4].Dettaglio); // NOK a banco, OK a veicolo: discrepanza da investigare
        }
    }

    [Fact]
    public void TestSenzaOperazioni_DtcDichiaratiDalRequisito()
    {
        var req = new Requisito { Id = "REQ-D", Testo = "D", ModificatoDa = "Seed" };
        var reqs = _state.Master.Requisiti.Load();
        reqs.Add(req);
        _state.Master.Requisiti.Save(reqs);
        _state.Master.RequisitiDtc.Scrivi(new[]
        {
            new DtcScrittura(req, new[] { new DtcRequisito { Codice = "P0900", Componente = "BCM" }, new DtcRequisito { Codice = "P0901", Componente = "ECM" } }, null)
        }, "Master");
        var tc = Salva("B-REQ", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" });
        tc.RequisitoId.Add("REQ-D");
        _state.TestCases.Save(tc, isNew: false, null);

        using var d = Dfc();
        var r = Assert.Single(Righe(d, "DFC Validation Summary"));
        Assert.Equal(("P0900", "TBT"), (r["Guasto / DFC"], r["Result"]));
    }

    [Fact]
    public void FiltriNonApplicabili_DichiaratiNelSottotitolo()
    {
        Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, Guasto("P1", Esito.Conforme));
        var x = new FiltroReportDedicato { WorkingUnit = new[] { "WU1" }, AmbientiUdt = new[] { "prod." }, SoloMatrice = new[] { "Stato matrice" } };
        using var d = Dfc(x: x);
        using var b = Banco(x: x);
        foreach (var sottotitolo in new[] { d.Worksheet("Management KPI").Cell(2, 1).GetString(), b.Worksheet("Riepilogo Management").Cell(2, 1).GetString() })
            Assert.Contains("filtri NON applicati a questo report: Ambiente UnitLogger, WU, Stato matrice", sottotitolo);
        Assert.Single(Righe(d, "DFC Validation Summary"));
    }

    [Fact]
    public async Task ViewModel_FiltriEcuETemplateApplicati_EAvvisoNelMessaggio()
    {
        Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM", "ECM" }, new[] { "Luci" }, null, Guasto("P1", Esito.Conforme), Guasto("P2", Esito.Conforme, componente: "ECM"));
        using var vm = new ReportViewModel(_state, aggiornaInBackground: false);
        vm.FiltroEcu = "ECM";
        vm.FiltroStatiMatrice.Opzioni[0].Selezionato = true;
        var path = Path.Combine(_dir, "dfc.xlsx");
        await vm.EsportaDiagnosiDfcVerso(path);
        using (var wb = new XLWorkbook(path))
            Assert.Equal("P2", Assert.Single(Righe(wb, "DFC Validation Summary"))["Guasto / DFC"]);
        Assert.Contains(LocalizationService.Instance.Traduci("MatriceFiltroStatiLabel"), vm.Messaggio);

        var udtTemplate = vm.FiltroTemplate.Opzioni.First(o => o.Valore == _udt.ToString());
        udtTemplate.Selezionato = true;
        var path2 = Path.Combine(_dir, "dfc2.xlsx");
        await vm.EsportaDiagnosiDfcVerso(path2);
        using var wb2 = new XLWorkbook(path2);
        Assert.Empty(Righe(wb2, "DFC Validation Summary"));
    }

    [Fact]
    public void PianoTest_FiltroEsitoSulleOperazioni_EDtcVeicoloNeiRiepiloghi()
    {
        Salva("B1", _banco, new[] { "Dalia", "Bus" }, new[] { "BCM" }, new[] { "Luci" }, null,
            Guasto("P1", Esito.Conforme, veicolo: "Dalia"), Guasto("P2", Esito.NonConforme, veicolo: "Dalia"));
        using (var b = Banco())
        {
            Assert.Equal(("1", "1"), (Kpi(b, "Riepilogo Management", "Op. OK"), Kpi(b, "Riepilogo Management", "Op. NOK")));
            Assert.DoesNotContain(b.Worksheet("Riepilogo Management").RowsUsed(), r => r.Cell(2).GetString() == "Bus");
        }
        using var soloNok = Banco(x: new FiltroReportDedicato { Esiti = new[] { "NOK" } });
        Assert.Equal(("0", "1"), (Kpi(soloNok, "Riepilogo Management", "Op. OK"), Kpi(soloNok, "Riepilogo Management", "Op. NOK")));
        Assert.Equal("P2", Assert.Single(Righe(soloNok, "Guasto Injection"))["Guasto"]);
    }

    [Fact]
    public void Dfc_UnisceBancoEVeicoloStessoDtc_DettaglioConNomiOriginali()
    {
        Salva("B1", _banco, new[] { "Banco-Test-Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, Guasto("P1", Esito.Conforme));
        Salva("V1", _veicolo, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, Guasto("P1", Esito.NonConforme));
        using var d = Dfc();
        var r = Assert.Single(Righe(d, "DFC Validation Summary"));
        Assert.Equal(("Dalia", "B1", "V1", "Failed"), (r["Veicolo"], r["Test Banco ID"], r["Test Veicolo ID"], r["Result"]));
        Assert.Equal("1", Kpi(d, "Management KPI", "Totale guasto"));
        Assert.Equal(new[] { "Banco-Test-Dalia", "Dalia" }, Righe(d, "Dettaglio Esecuzioni guasto").Select(x => x["Veicolo"]).Order().ToArray());
    }

    [Fact]
    public void NonConformita_AttribuitePerRigaInDfcEPiano()
    {
        var tc = Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM", "ECM" }, new[] { "Luci" }, null,
            Guasto("P1", Esito.NonConforme), Guasto("P2", Esito.Conforme, componente: "ECM"));
        _state.NonConformita.Save(new NonConformita
        {
            Id = "NC-BCM", TestCaseId = tc.Id, TestUid = tc.Uid, EcuSegnalate = new EcuSelection(new[] { "BCM" }),
            StatoWorkflow = StatoAnomalia.InVerifica, Descrizione = "x", DataApertura = Giorno, Owner = "Master"
        });
        using (var d = Dfc())
        {
            var righe = Righe(d, "DFC Validation Summary").ToDictionary(r => r["Componente"], r => r["NC Aperte"]);
            Assert.Equal(("1", "0"), (righe["BCM"], righe["ECM"]));
        }
        using var b = Banco();
        var ws = b.Worksheet("Riepilogo Management");
        var perEcu = ws.RowsUsed().Where(r => r.RowNumber() >= 8).ToDictionary(r => r.Cell(1).GetString(), r => r.Cell(13).GetFormattedString());
        Assert.Equal(("1", "0"), (perEcu["BCM"], perEcu["ECM"]));
    }

    [Fact]
    public void DevalidazioneNonRichiesta_NonGeneraTbt()
    {
        Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null,
            Guasto("P1", Esito.NonApplicabile), Guasto("P1", Esito.DaEseguire, PassoDtc.Devalidazione));
        using (var d = Dfc())
        {
            Assert.Equal("N/A", Assert.Single(Righe(d, "DFC Validation Summary"))["Result"]);
            Assert.Equal(2, Righe(d, "Dettaglio Esecuzioni guasto").Count);
        }
        using var b = Banco();
        Assert.Equal(("1", "0"), (Kpi(b, "Riepilogo Management", "Op. N/A"), Kpi(b, "Riepilogo Management", "Op. NT")));
    }

    [Fact]
    public void Dispose_SalvaLUltimoValoreDelFiltroTempo()
    {
        var vm = new ReportViewModel(_state, aggiornaInBackground: false);
        vm.ImpostaAggiornamentoInBackgroundPerTest(true); // attiva il debounce di 300 ms
        vm.TestoFiltroTempoOperazione = "42";
        vm.TestoFiltroTempoTotaleTest = "7";
        vm.Dispose();
        Assert.Equal("42", ViewStateService.Leggi(_state, "Report.FiltroTempoOperazione.Minuti"));
        Assert.Equal("7", ViewStateService.Leggi(_state, "Report.FiltroTempoTotaleTest.Minuti"));
    }

    [Fact]
    public void Dfc_PercentualiBancoVeicolo_ContanoIVincentiPerDtc()
    {
        Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, Giorno, Guasto("P1", Esito.NonConforme), Guasto("P2", Esito.NonConforme));
        Salva("B2", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, Giorno.AddDays(1), Guasto("P1", Esito.Conforme));
        using var d = Dfc();
        var ws = d.Worksheet("Management KPI");
        Assert.Equal(Pct(0.5), ws.Cell(8, 10).GetFormattedString());      // P1 OK, P2 NOK
        Assert.Equal(Pct(1d / 3), ws.Cell(8, 13).GetFormattedString());   // 1 esecuzione conforme su 3
    }

    [Fact]
    public void Dfc_FiltroVeicolo_IncludeIlBancoDelVeicoloBase()
    {
        Salva("B1", _banco, new[] { "Banco-Test-Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, Guasto("P1", Esito.Conforme));
        Salva("V1", _veicolo, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, Guasto("P1", Esito.Conforme));
        Salva("B2", _banco, new[] { "Bus" }, new[] { "BCM" }, new[] { "Luci" }, null, Guasto("P2", Esito.Conforme));
        var pagina = new ReportFilter { Veicoli = new() { "Dalia" } };
        var matrice = new FiltroReportDedicato { Veicoli = new[] { "Dalia" } };
        foreach (var (f, x) in new[] { (pagina, (FiltroReportDedicato?)null), (new ReportFilter(), matrice), (pagina, matrice) })
        {
            using var d = Dfc(f, x);
            var r = Assert.Single(Righe(d, "DFC Validation Summary"));
            Assert.Equal(("B1", "V1"), (r["Test Banco ID"], r["Test Veicolo ID"]));
        }
    }

}
