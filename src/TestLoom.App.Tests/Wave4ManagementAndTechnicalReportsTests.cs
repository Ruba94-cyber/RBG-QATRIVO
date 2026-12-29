using ClosedXML.Excel;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

[Collection("Localization")]
public sealed class Wave4ManagementAndTechnicalReportsTests : IDisposable
{
    private readonly string _dir;

    public Wave4ManagementAndTechnicalReportsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "TestLoomWave4_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private (AppState State, Guid UdtUid, Guid BancoUid, Guid VeicoloUid) CreateScenario()
    {
        var root = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var state = TestStateFactory.Create();
        state.InizializzaCartella(root);

        state.Master.Operatori.Save(new List<Operatore>
        {
            TestOperatori.Sigilla(new Operatore { Nome = "Mario", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Seed" }),
        });
        Assert.True(state.ImpostaOperatore("Mario", "1234"));

        state.Master.Gamma.Save(new List<Gamma> { new() { Nome = "LCV", ModificatoDa = "Seed" } });
        state.Master.Veicoli.Save(new List<Veicolo>
        {
            new() { Nome = "Dalia MY24", GammaNome = "LCV", ModificatoDa = "Seed" },
            new() { Nome = "Banco-Test-Dalia MY24", GammaNome = "LCV", ModificatoDa = "Seed" },
        });
        state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM", ModificatoDa = "Seed" } });
        state.Master.Funzionalita.Save(new List<Funzionalita>
        {
            new() { Nome = "Lettura guasti", Categorie = new List<string> { "Diag. Base" }, ModificatoDa = "Seed" },
            new() { Nome = "Attuatori luci", Categorie = new List<string> { "Diag. Avanzata" }, ModificatoDa = "Seed" },
        });
        state.Master.Requisiti.Save(new List<Requisito>
        {
            new() { Id = "REQ-Extra-01", Testo = "Gestione guasto P0100", ModificatoDa = "Seed" },
            new() { Id = "REQ-STD-01", Testo = "Lettura guasti UDS", ModificatoDa = "Seed" },
        });

        var templates = state.Master.TestTemplate.Load();
        Guid EnsureTemplate(string nome, params string[] strumenti)
        {
            var existing = templates.FirstOrDefault(t => string.Equals(t.Nome, nome, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.StrumentiPreselezionati = strumenti.ToList();
                return existing.Uid;
            }
            var t = new TestTemplate { Uid = Guid.NewGuid(), Nome = nome, StrumentiPreselezionati = strumenti.ToList(), ModificatoDa = "Seed" };
            templates.Add(t);
            return t.Uid;
        }
        var udtUid = EnsureTemplate("UnitLogger", "UnitLogger");
        var bancoUid = EnsureTemplate("Validazione Banco", "ValidationTool", "Guasto Injection");
        var veicoloUid = EnsureTemplate("Validazione Veicolo", "Breakout Box");
        state.Master.TestTemplate.Save(templates);

        var now = new DateTime(2026, 12, 10, 10, 0, 0);

        // 1) Test UnitLogger (prod.) con OK e NOK + guasto che NON deve inquinare Diagnosi DFC
        var tcUdtProd = new TestCase
        {
            Id = "TC-UnitLogger-01",
            TestTemplateUid = udtUid,
            Componente = new EcuSelection(new[] { "BCM" }),
            Veicolo = "Dalia MY24",
            Veicoli = new List<string> { "Dalia MY24" },
            Funzionalita = new List<string> { "Lettura guasti", "Attuatori luci" },
            StrumentiUsati = new List<string> { "UnitLogger" },
            ValoriStrumentiTest = new()
            {
                ["UnitLogger::Licenza"] = "LIC-PROD-01",
                ["UnitLogger::Ambiente UnitLogger"] = "prod.",
                ["UnitLogger::Versione UnitLogger"] = "2.5.0",
            },
            TicketCollegati = new List<TicketRif> { new() { Riferimento = "TICKET-1001" } },
            DataCreazione = now, UltimaModifica = now, ModificatoDa = "Mario", CreatoDa = "Mario",
            Esecuzioni = new List<Esecuzione>
            {
                new()
                {
                    Iterazione = 1, Data = now, Operatore = "Mario", BaselineSw = "SW1.0", BaselineHw = "HW1.0",
                    Condizioni = new List<Condizione>
                    {
                        new() { Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Lettura guasti", Esito = Esito.Conforme,
                            ValoriStrumenti = new() { ["UnitLogger::Pacchetto"] = "WU_READ", ["UnitLogger::Versione Pacchetto"] = "12" } },
                        new() { Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Attuatori luci", Esito = Esito.NonConforme,
                            DescrizioneProblema = "Timeout risposta",
                            ValoriStrumenti = new() { ["UnitLogger::Pacchetto"] = "WU_ACT", ["UnitLogger::Versione Pacchetto"] = "4" } },
                        new() { Componente = new EcuSelection(new[] { "BCM" }), Guasto = "P9999", DtcRequisitoId = "REQ-Extra-01", DtcPasso = PassoDtc.Validazione, Esito = Esito.NonConforme },
                    }
                }
            }
        };

        // 2) Test UnitLogger (pre-prod, usando alias "UnitLogger Environment")
        var tcUdtPreProd = new TestCase
        {
            Id = "TC-UnitLogger-02",
            TestTemplateUid = udtUid,
            Componente = new EcuSelection(new[] { "BCM" }),
            Veicolo = "Dalia MY24",
            Veicoli = new List<string> { "Dalia MY24" },
            Funzionalita = new List<string> { "Lettura guasti" },
            StrumentiUsati = new List<string> { "UnitLogger" },
            ValoriStrumentiTest = new()
            {
                ["UnitLogger::Licenza"] = "LIC-PREPROD-01",
                ["UnitLogger::UnitLogger Environment"] = "pre-prod",
            },
            DataCreazione = now.AddDays(1), UltimaModifica = now.AddDays(1), ModificatoDa = "Mario", CreatoDa = "Mario",
            Esecuzioni = new List<Esecuzione>
            {
                new()
                {
                    Iterazione = 1, Data = now.AddDays(1), Operatore = "Mario",
                    Condizioni = new List<Condizione>
                    {
                        new() { Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Lettura guasti", Esito = Esito.Conforme }
                    }
                }
            }
        };

        // 3) Test a Banco (ValidationTool + guasto Injection)
        var tcBanco = new TestCase
        {
            Id = "TC-BNC-01",
            TestTemplateUid = bancoUid,
            Componente = new EcuSelection(new[] { "BCM" }),
            Veicolo = "Banco-Test-Dalia MY24",
            Veicoli = new List<string> { "Banco-Test-Dalia MY24" },
            Funzionalita = new List<string> { "Lettura guasti", "Attuatori luci" },
            RequisitoId = new List<string> { "REQ-STD-01", "REQ-Extra-01" },
            StrumentiUsati = new List<string> { "ValidationTool", "Guasto Injection" },
            DataCreazione = now, UltimaModifica = now, ModificatoDa = "Mario", CreatoDa = "Mario",
            Esecuzioni = new List<Esecuzione>
            {
                new()
                {
                    Iterazione = 1, Data = now, Operatore = "Mario",
                    Condizioni = new List<Condizione>
                    {
                        new()
                        {
                            Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Lettura guasti", Strumento = "ValidationTool", Esito = Esito.Conforme,
                            ValoriStrumenti = new() { ["ValidationTool::Comando (Service)"] = "0x19", ["ValidationTool::ID/Sub-funzione"] = "0x02" }
                        },
                        new()
                        {
                            Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Attuatori luci", Strumento = "ValidationTool", Esito = Esito.Conforme,
                        },
                        new()
                        {
                            Componente = new EcuSelection(new[] { "BCM" }), Guasto = "P0100", DtcRequisitoId = "REQ-Extra-01", DtcPasso = PassoDtc.Validazione,
                            Strumento = "Guasto Injection", Esito = Esito.Conforme,
                            ValoriStrumenti = new() { ["Guasto Injection::guasto - Operazione"] = "Corto a massa" }
                        },
                        new()
                        {
                            Componente = new EcuSelection(new[] { "BCM" }), Guasto = "P0100", DtcRequisitoId = "REQ-Extra-01", DtcPasso = PassoDtc.Devalidazione,
                            Strumento = "Guasto Injection", Esito = Esito.Conforme,
                        },
                    }
                }
            }
        };

        // 4) Test a Veicolo (Breakout Box) — Attuatori luci NOK (discrepanza vs Banco OK!) + guasto P0200 NOK
        var tcVeicolo = new TestCase
        {
            Id = "TC-VEI-01",
            TestTemplateUid = veicoloUid,
            Componente = new EcuSelection(new[] { "BCM" }),
            Veicolo = "Dalia MY24",
            Veicoli = new List<string> { "Dalia MY24" },
            Funzionalita = new List<string> { "Lettura guasti", "Attuatori luci" },
            RequisitoId = new List<string> { "REQ-STD-01", "REQ-Extra-01" },
            StrumentiUsati = new List<string> { "Breakout Box" },
            DataCreazione = now.AddDays(2), UltimaModifica = now.AddDays(2), ModificatoDa = "Mario", CreatoDa = "Mario",
            Esecuzioni = new List<Esecuzione>
            {
                new()
                {
                    Iterazione = 1, Data = now.AddDays(2), Operatore = "Mario", Matricola = "ZCFC1234567890", BaselineSw = "VSW2", BaselineHw = "VHW1",
                    Condizioni = new List<Condizione>
                    {
                        new()
                        {
                            Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Lettura guasti", Strumento = "Breakout Box", Esito = Esito.Conforme,
                            ValoriStrumenti = new() { ["Breakout Box::PIN"] = "PIN-14", ["Breakout Box::Segnale inviato"] = "12V" }
                        },
                        new()
                        {
                            Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = "Attuatori luci", Strumento = "Breakout Box", Esito = Esito.NonConforme,
                            DescrizioneProblema = "Lampada non accesa"
                        },
                        new()
                        {
                            Componente = new EcuSelection(new[] { "BCM" }), Guasto = "P0200", DtcRequisitoId = "REQ-Extra-01", DtcPasso = PassoDtc.Validazione,
                            Esito = Esito.NonConforme, DescrizioneProblema = "Guasto non rilevato a veicolo"
                        },
                    }
                }
            }
        };

        state.TestCases.Save(tcUdtProd, isNew: true, null);
        state.TestCases.Save(tcUdtPreProd, isNew: true, null);
        state.TestCases.Save(tcBanco, isNew: true, null);
        state.TestCases.Save(tcVeicolo, isNew: true, null);

        state.NonConformita.Save(new NonConformita
        {
            Id = "NC-UnitLogger-1", TestCaseId = tcUdtProd.Id, TestUid = tcUdtProd.Uid,
            StatoWorkflow = StatoAnomalia.InVerifica, Priorita = PrioritaOperativa.Critical, Severita = SeveritaAnomalia.High,
            Descrizione = "Errore UnitLogger attuatori", DataApertura = now, Owner = "Mario",
            CollegamentiPolarion = new List<CollegamentoPolarion> { new() { Codice = "TICKET-UnitLogger-1" } }
        });

        state.NonConformita.Save(new NonConformita
        {
            Id = "NC-BNC-1", TestCaseId = tcBanco.Id, TestUid = tcBanco.Uid,
            StatoWorkflow = StatoAnomalia.InVerifica, Priorita = PrioritaOperativa.Major,
            Descrizione = "Anomalia banco", DataApertura = now, Owner = "Mario"
        });

        state.NonConformita.Save(new NonConformita
        {
            Id = "NC-VEI-1", TestCaseId = tcVeicolo.Id, TestUid = tcVeicolo.Uid,
            StatoWorkflow = StatoAnomalia.InVerifica, Priorita = PrioritaOperativa.Critical,
            Descrizione = "Anomalia veicolo", DataApertura = now, Owner = "Mario"
        });

        return (state, udtUid, bancoUid, veicoloUid);
    }

    private static List<string> TutteCelleTesto(IXLWorksheet ws) =>
        ws.CellsUsed().Select(c => c.GetFormattedString()).ToList();

    [Fact]
    public void DiagnosiDfcReport_EscludeUdt_UnisceBancoEVeicolo()
    {
        var (state, _, _, _) = CreateScenario();
        var bytes = DiagnosiDfcReportService.GeneraExcel(new ReportFilter(), state, "Mario");
        using var wb = new XLWorkbook(new MemoryStream(bytes));

        Assert.Equal(new[] { "Management KPI", "DFC Validation Summary", "Dettaglio Esecuzioni guasto", "Ticket Ticketing - guasto" },
            wb.Worksheets.Select(w => w.Name).ToArray());

        var summary = TutteCelleTesto(wb.Worksheet("DFC Validation Summary"));
        Assert.Contains("P0100", summary);
        Assert.Contains("P0200", summary);
        Assert.Contains("Passed", summary);
        Assert.Contains("Failed", summary);

        var dettaglio = TutteCelleTesto(wb.Worksheet("Dettaglio Esecuzioni guasto"));
        Assert.Contains("Corto a massa", dettaglio);
    }

    [Fact]
    public void PianoTestReport_BancoEVeicoloSeparati_EConfrontoBancoVeicoloFunziona()
    {
        var (state, _, _, _) = CreateScenario();

        var bancoBytes = PianoTestReportService.GeneraExcelBanco(new ReportFilter(), state, "Mario");
        using (var wbB = new XLWorkbook(new MemoryStream(bancoBytes)))
        {
            Assert.Equal(new[] { "Legenda", "Copertura Requisiti (Banco)", "Test On Bench", "Guasto Injection", "Baseline di test", "Criteri di completamento", "Riepilogo Management", "Anomalie (NC)" },
                wbB.Worksheets.Select(w => w.Name).ToArray());
            var bench = TutteCelleTesto(wbB.Worksheet("Test On Bench"));
            Assert.Contains("0x19", bench);
            Assert.DoesNotContain("TC-UnitLogger-01", bench);
            Assert.DoesNotContain("TC-VEI-01", bench);
            var guasto = TutteCelleTesto(wbB.Worksheet("Guasto Injection"));
            Assert.Contains("P0100", guasto);
            Assert.Contains("Corto a massa", guasto);
            var nc = TutteCelleTesto(wbB.Worksheet("Anomalie (NC)"));
            Assert.Contains("NC-BNC-1", nc);
            Assert.DoesNotContain("NC-UnitLogger-1", nc);
        }

        var veiBytes = PianoTestReportService.GeneraExcelVeicolo(new ReportFilter(), state, "Mario");
        using (var wbV = new XLWorkbook(new MemoryStream(veiBytes)))
        {
            Assert.Equal(new[] { "Legenda", "Copertura Requisiti (Veicolo)", "Test a Veicolo", "Confronto con Banco", "Baseline di test", "Criteri di completamento", "Riepilogo Management", "Anomalie (NC)" },
                wbV.Worksheets.Select(w => w.Name).ToArray());
            var vei = TutteCelleTesto(wbV.Worksheet("Test a Veicolo"));
            Assert.Contains("PIN-14", vei);
            Assert.Contains("ZCFC1234567890", vei);
            Assert.DoesNotContain("TC-UnitLogger-01", vei);
            Assert.DoesNotContain("TC-BNC-01", vei);

            var conf = TutteCelleTesto(wbV.Worksheet("Confronto con Banco"));
            Assert.Contains("Allineato OK", conf);
            Assert.Contains("Discrepanza (OK Banco / NOK Veicolo)", conf);
        }
    }

    [Fact]
    public void DiagnosiDfcReport_DeduplicaNcAperteERispettaDtcVeicolo()
    {
        var (state, _, bancoUid, _) = CreateScenario();
        var veicoli = state.Master.Veicoli.Load();
        veicoli.Add(new Veicolo { Nome = "Evolution MY24", GammaNome = "MHD" });
        state.Master.Veicoli.Save(veicoli);
        var now = new DateTime(2026, 12, 13, 10, 0, 0);
        var tcMultiDtc = new TestCase
        {
            Id = "TC-DFC-MULTI",
            TestTemplateUid = bancoUid,
            Componente = new EcuSelection(new[] { "EMS" }),
            Veicolo = "Evolution MY24",
            Veicoli = new List<string> { "Evolution MY24", "Dalia MY24" },
            StrumentiUsati = new List<string> { "Guasto Injection" },
            DataCreazione = now, UltimaModifica = now, ModificatoDa = "Mario", CreatoDa = "Mario",
            Esecuzioni = new List<Esecuzione>
            {
                new()
                {
                    Iterazione = 1, Data = now, Operatore = "Mario",
                    Condizioni = new List<Condizione>
                    {
                        new() { Componente = new EcuSelection(new[] { "EMS" }), Guasto = "P1001", DtcVeicolo = "Evolution MY24", DtcPasso = PassoDtc.Validazione, Esito = Esito.NonConforme },
                        new() { Componente = new EcuSelection(new[] { "EMS" }), Guasto = "P1002", DtcVeicolo = "Evolution MY24", DtcPasso = PassoDtc.Validazione, Esito = Esito.NonConforme },
                        new() { Componente = new EcuSelection(new[] { "EMS" }), Guasto = "P1003", DtcVeicolo = "Evolution MY24", DtcPasso = PassoDtc.Devalidazione, Esito = Esito.Conforme },
                    }
                }
            }
        };
        state.TestCases.Save(tcMultiDtc, isNew: true, null);
        state.NonConformita.Save(new NonConformita
        {
            Id = "NC-EMS-SINGLE", TestCaseId = tcMultiDtc.Id, TestUid = tcMultiDtc.Uid,
            StatoWorkflow = StatoAnomalia.InVerifica, Priorita = PrioritaOperativa.Critical,
            Descrizione = "Una sola NC per 3 guasto", DataApertura = now, Owner = "Mario"
        });

        var bytes = DiagnosiDfcReportService.GeneraExcel(new ReportFilter(), state, "Mario");
        using var wb = new XLWorkbook(new MemoryStream(bytes));

        // 1) Una sola NC aperta nel dettaglio Management KPI per (Evolution MY24, EMS), non 3!
        var kpi = wb.Worksheet("Management KPI");
        var rigaEms = kpi.RowsUsed().First(r => r.Cell(1).GetFormattedString() == "Evolution MY24" && r.Cell(2).GetFormattedString() == "EMS");
        Assert.Equal(1, rigaEms.Cell(12).GetValue<int>());

        // 2) Condizione.DtcVeicolo limita l'espansione a Evolution MY24 (nessuna riga P1001 su Dalia MY24).
        var summary = wb.Worksheet("DFC Validation Summary");
        var righeP1001 = summary.RowsUsed().Skip(1).Where(r => r.Cell(3).GetFormattedString() == "P1001").ToList();
        Assert.Single(righeP1001);
        Assert.Equal("Evolution MY24", righeP1001[0].Cell(1).GetFormattedString());
    }

    [Fact]
    public void PianoTestVeicolo_FallbackGammaSenzaDuplicatiSoloBancoEPreservaPassoDtc()
    {
        var (state, _, bancoUid, veicoloUid) = CreateScenario();
        state.Master.Veicoli.Save(new List<Veicolo>
        {
            new() { Nome = "Banco-LCV-Lab", GammaNome = "LCV" },
            new() { Nome = "Dalia Electric MY26", GammaNome = "LCV" },
        });
        var now = new DateTime(2026, 12, 14, 10, 0, 0);
        var tcBanco = new TestCase
        {
            Id = "TC-BNC-GAMMA",
            TestTemplateUid = bancoUid,
            Componente = new EcuSelection(new[] { "VCU" }),
            Veicolo = "Banco-LCV-Lab",
            Veicoli = new List<string> { "Banco-LCV-Lab" },
            StrumentiUsati = new List<string> { "ValidationTool", "Guasto Injection" },
            DataCreazione = now, UltimaModifica = now, ModificatoDa = "Mario", CreatoDa = "Mario",
            Esecuzioni = new List<Esecuzione>
            {
                new()
                {
                    Iterazione = 1, Data = now, Operatore = "Mario",
                    Condizioni = new List<Condizione>
                    {
                        new() { Componente = new EcuSelection(new[] { "VCU" }), Guasto = "U0100", DtcRequisitoId = "REQ-U", DtcPasso = PassoDtc.Validazione, Esito = Esito.Conforme },
                        new() { Componente = new EcuSelection(new[] { "VCU" }), Guasto = "U0100", DtcRequisitoId = "REQ-U", DtcPasso = PassoDtc.Devalidazione, Esito = Esito.NonConforme },
                    }
                }
            }
        };
        var tcVei = new TestCase
        {
            Id = "TC-VEI-GAMMA",
            TestTemplateUid = veicoloUid,
            Componente = new EcuSelection(new[] { "VCU" }),
            Veicolo = "Dalia Electric MY26",
            Veicoli = new List<string> { "Dalia Electric MY26" },
            StrumentiUsati = new List<string> { "Breakout Box" },
            DataCreazione = now.AddHours(1), UltimaModifica = now.AddHours(1), ModificatoDa = "Mario", CreatoDa = "Mario",
            Esecuzioni = new List<Esecuzione>
            {
                new()
                {
                    Iterazione = 1, Data = now.AddHours(1), Operatore = "Mario",
                    Condizioni = new List<Condizione>
                    {
                        new() { Componente = new EcuSelection(new[] { "VCU" }), Guasto = "U0100", DtcRequisitoId = "REQ-U", DtcPasso = PassoDtc.Validazione, Esito = Esito.Conforme },
                        new() { Componente = new EcuSelection(new[] { "VCU" }), Guasto = "U0100", DtcRequisitoId = "REQ-U", DtcPasso = PassoDtc.Devalidazione, Esito = Esito.NonConforme },
                    }
                }
            }
        };
        state.TestCases.Save(tcBanco, isNew: true, null);
        state.TestCases.Save(tcVei, isNew: true, null);

        var bytes = PianoTestReportService.GeneraExcelVeicolo(new ReportFilter(), state, "Mario");
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var conf = wb.Worksheet("Confronto con Banco").RowsUsed().Skip(1)
            .Where(r => r.Cell(3).GetFormattedString() == "VCU")
            .ToList();

        Assert.Equal(2, conf.Count);
        Assert.DoesNotContain(conf, r => r.Cell(12).GetFormattedString() == "Solo Banco");
        Assert.Contains(conf, r => r.Cell(4).GetFormattedString().Contains("Validazione") && r.Cell(12).GetFormattedString() == "Allineato OK");
        Assert.Contains(conf, r => r.Cell(4).GetFormattedString().Contains("Devalidazione") && r.Cell(12).GetFormattedString() == "Allineato NOK");
    }
}
