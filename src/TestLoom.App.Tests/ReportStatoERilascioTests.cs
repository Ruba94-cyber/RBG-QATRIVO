using ClosedXML.Excel;
using TestLoom.App.Models;
using TestLoom.App.Services;
using Xunit;

namespace TestLoom.App.Tests;

/// <summary>Status UnitLogger fra piu' ambienti, ticket su piu' guasto e stati "Non rilasciato"/"Da eseguire" con due date.</summary>
public sealed partial class ReportDedicatiCorrettiviTests
{
    private static Condizione OpAmb(string funz, Esito esito, string ambiente) => new()
    {
        Componente = new EcuSelection(new[] { "BCM" }), Funzionalita = funz, Esito = esito,
        ValoriStrumenti = new() { ["UnitLogger::Ambiente UnitLogger"] = ambiente },
    };

    private void Decidi(string funz, string veicolo, StatoRilascio stato, DateTime? dueDate, string nota = "attendiamo il SW") =>
        Assert.True(StatoFunzionaleManualeService.ApplicaDecisioni(_state.Master.StatiFunzionalitaEcuVeicolo,
            new[] { new DecisioneStatoFunzionale(funz, "BCM", veicolo, Rilascio: stato, DueDate: dueDate) }, nota, "Master", true, out var errore), errore);

    private static string ValoreRiga(XLWorkbook wb, string foglio, string primaCella, int colonna) =>
        wb.Worksheet(foglio).RowsUsed().Last(r => r.Cell(1).GetString() == primaCella).Cell(colonna).GetFormattedString();

    [Fact]
    public void Dfc_UnTicketSuPiuDtc_NonRicadeSugliAltriDtcDelTest()
    {
        var p1 = Guasto("P1", Esito.NonConforme); var p2 = Guasto("P2", Esito.NonConforme); var p3 = Guasto("P3", Esito.Conforme);
        var tc = Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, p1, p2, p3);
        _state.NonConformita.Save(new NonConformita
        {
            Id = "NC-1", TestCaseId = tc.Id, TestUid = tc.Uid, StatoWorkflow = StatoAnomalia.InVerifica, Descrizione = "x",
            DataApertura = Giorno, Owner = "Master",
            CollegamentiPolarion = new() { new CollegamentoPolarion { Codice = "TICKET-1" } },
            ProveCollegate = new[] { p1, p2 }.Select(c => new RiferimentoProva { TestId = tc.Id, TestUid = tc.Uid, EsecuzioneIterazione = 1, CondizioneUid = c.Uid }).ToList(),
        });
        using var d = Dfc();
        var righe = Righe(d, "DFC Validation Summary").ToDictionary(r => r["Guasto / DFC"]);
        Assert.Equal(("TICKET-1", "TICKET-1", ""), (righe["P1"]["Ticket TICKET/Ticketing"], righe["P2"]["Ticket TICKET/Ticketing"], righe["P3"]["Ticket TICKET/Ticketing"]));
        Assert.Equal(("1", "0"), (righe["P1"]["NC Aperte"], righe["P3"]["NC Aperte"]));
        var ticket = Righe(d, "Ticket Ticketing - guasto");
        Assert.Equal(new[] { "P1", "P2" }, ticket.Select(r => r["Guasto / DFC"]).Order().ToArray());
        Assert.All(ticket, r => Assert.Equal(("TICKET-1", "2"), (r["Ticket TICKET/Ticketing"], r["Guasto coperti dal ticket"])));
    }

    [Theory]
    [InlineData(StatoLavoroTest.DaRivedere, "TBI")]
    [InlineData(StatoLavoroTest.DaRitestare, "Retest Required")]
    [InlineData(StatoLavoroTest.InCorso, "Failed")]
    public void Dfc_ResultDelNonConforme_SegueLoStatoDelTest(StatoLavoroTest stato, string atteso)
    {
        var tc = Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, Guasto("P1", Esito.NonConforme));
        tc.StatoLavoro = stato;
        _state.TestCases.Save(tc, isNew: false, null);
        using var d = Dfc();
        Assert.Equal(atteso, Assert.Single(Righe(d, "DFC Validation Summary"))["Result"]);
        Assert.Equal(stato == StatoLavoroTest.DaRivedere ? "1" : "0", Kpi(d, "Management KPI", "TBI"));
    }

    [Fact]
    public void PianoBanco_RequisitoRiportaSegnalazioneTicketEDtc()
    {
        _state.Master.Requisiti.Save(new List<Requisito> { new() { Id = "R1", Testo = "Uno", ModificatoDa = "Seed" }, new() { Id = "R2", Testo = "Due", ModificatoDa = "Seed" } });
        var p1 = Guasto("P1", Esito.NonConforme); p1.DtcRequisitoId = "R1";
        var p2 = Guasto("P2", Esito.Conforme); p2.DtcRequisitoId = "R2";
        var tc = Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, p1, p2);
        _state.NonConformita.Save(new NonConformita
        {
            Id = "NC-1", TestCaseId = tc.Id, TestUid = tc.Uid, StatoWorkflow = StatoAnomalia.InVerifica, Descrizione = "x",
            DataApertura = Giorno, Owner = "Master", CollegamentiPolarion = new() { new CollegamentoPolarion { Codice = "TICKET-1" } },
            ProveCollegate = new() { new RiferimentoProva { TestId = tc.Id, TestUid = tc.Uid, EsecuzioneIterazione = 1, CondizioneUid = p1.Uid } },
        });
        using var b = Banco();
        var righe = Righe(b, "Copertura Requisiti (Banco)").ToDictionary(r => r["Requisito"]);
        Assert.Equal(("NC-1", "TICKET-1", "1 guasto: 1 NOK (P1)"),
            (righe["R1"]["Segnalazioni (NC)"], righe["R1"]["Ticket TICKET/Ticketing"], righe["R1"]["Guasto del requisito"]));
        Assert.Equal(("", "", "1 guasto: 1 OK"),
            (righe["R2"]["Segnalazioni (NC)"], righe["R2"]["Ticket TICKET/Ticketing"], righe["R2"]["Guasto del requisito"]));
    }

    [Fact]
    public void Rilascio_NellaMatriceFiltrata_EsitoEseguitoFuoriFiltro_NonTornaNonRilasciato()
    {
        Salva("U1", _udt, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, Giorno, Op("Luci", Esito.Conforme));
        Decidi("Luci", "Dalia", StatoRilascio.NonRilasciato, null);
        Decidi("Guasti", "Dalia", StatoRilascio.NonRilasciato, null);
        // Il filtro esclude il Test eseguito: resta solo la decisione davvero in vigore.
        var decisione = Assert.Single(ReportMatriceService.DecisioniInVigore(_state));
        Assert.Equal("Guasti", decisione.Funzionalita);
        var righe = ReportMatriceService.Genera(Array.Empty<TestCase>(),
            new ConfigurazioneMatriceReport { CampiX = [DimensioniMatrice.Componente], CampiY = [DimensioniMatrice.Funzionalita], ModalitaCella = ModalitaCellaMatrice.Stato },
            _state.Master.Veicoli.Load(), _state.Master.Funzionalita.Load(), _state.Master.TestTemplate.Load(), null, null, ReportMatriceService.DecisioniInVigore(_state)).Righe;
        Assert.Equal("Guasti", Assert.Single(righe).Riga);
    }

    [Fact]
    public void PianoBanco_DevalidazioneNonRichiesta_NonRestaDaCompletare()
    {
        _state.Master.Requisiti.Save(new List<Requisito> { new() { Id = "R1", Testo = "Uno", ModificatoDa = "Seed" } });
        var v = Guasto("P1", Esito.NonEseguitoNA); v.DtcRequisitoId = "R1";
        var d = Guasto("P1", Esito.DaEseguire, PassoDtc.Devalidazione); d.DtcRequisitoId = "R1";
        Salva("B1", _banco, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, null, v, d);
        using var b = Banco();
        Assert.Equal("1 guasto: 1 N/A", Assert.Single(Righe(b, "Copertura Requisiti (Banco)"))["Guasto del requisito"]);
    }

    [Fact]
    public void Rilascio_NellaMatrice_StatoDueDateEFiltro_PoiSuperatoDalTest()
    {
        var due = new DateTime(2027, 1, 31);
        Decidi("Luci", "Dalia", StatoRilascio.NonRilasciato, due);
        CellaMatriceReport Cella() => ReportMatriceService.Genera(_state.TestCases.GetAll(),
                new ConfigurazioneMatriceReport { CampiX = [DimensioniMatrice.Componente], CampiY = [DimensioniMatrice.Funzionalita], ModalitaCella = ModalitaCellaMatrice.Stato },
                _state.Master.Veicoli.Load(), _state.Master.Funzionalita.Load(), _state.Master.TestTemplate.Load(), null, null, _state.Master.StatiFunzionalitaEcuVeicolo.Load())
            .Righe.Single(r => r.Riga == "Luci").Celle.Single();
        var cella = Cella();
        Assert.Equal(StatoCellaMatrice.NonRilasciato, cella.CodiceStato);
        Assert.StartsWith($"{StatoRilascio.NonRilasciato.Label()} · 31/01/2027", cella.TestoVisualizzato);
        Assert.Contains("attendiamo il SW", cella.TooltipManuale);

        Salva("U1", _udt, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, Giorno, Op("Luci", Esito.DaEseguire));
        Assert.Equal(StatoCellaMatrice.NonRilasciato, Cella().CodiceStato);
        Salva("U2", _udt, new[] { "Dalia" }, new[] { "BCM" }, new[] { "Luci" }, Giorno, Op("Luci", Esito.Conforme));
        cella = Cella();
        Assert.Equal((StatoCellaMatrice.Conforme, 0, 1), (cella.CodiceStato, cella.Manuali, cella.ManualiSuperati));
    }

    [Fact]
    public void DaEseguireConMotivo_NellaMatriceRestaDaEseguire_ConDueDateENota()
    {
        Decidi("Luci", "Dalia", StatoRilascio.DaEseguire, new DateTime(2027, 1, 31), "manca la licenza");
        var cella = ReportMatriceService.Genera(_state.TestCases.GetAll(),
                new ConfigurazioneMatriceReport { CampiX = [DimensioniMatrice.Componente], CampiY = [DimensioniMatrice.Funzionalita], ModalitaCella = ModalitaCellaMatrice.Stato },
                _state.Master.Veicoli.Load(), _state.Master.Funzionalita.Load(), _state.Master.TestTemplate.Load(), null, null, _state.Master.StatiFunzionalitaEcuVeicolo.Load())
            .Righe.Single(r => r.Riga == "Luci").Celle.Single();
        Assert.Equal((StatoCellaMatrice.DaEseguire, 1, 0), (cella.CodiceStato, cella.Stati.DaEseguire, cella.Stati.NonRilasciato));
        Assert.StartsWith($"{StatoRilascio.DaEseguire.Label()} · 31/01/2027", cella.TestoVisualizzato);
        Assert.Contains("manca la licenza", cella.TooltipManuale);
    }

    [Fact]
    public void Rilascio_SegueRinominaEUnioneDelVeicolo()
    {
        Decidi("Luci", "Dalia", StatoRilascio.NonRilasciato, null, "vecchia");
        Decidi("Luci", "Bus", StatoRilascio.DaEseguire, new DateTime(2027, 2, 1), "nuova");
        MasterRiferimentiService.ApplicaSuCataloghiIncrociati(_state.Master, "Veicolo", "Dalia", new[] { "Bus" }, new List<string>(), "Master");
        var unica = Assert.Single(_state.Master.StatiFunzionalitaEcuVeicolo.Load());
        Assert.Equal(("Bus", StatoRilascio.DaEseguire, "nuova"), (unica.Veicolo, unica.Rilascio, unica.Nota));
        Assert.NotEmpty(unica.Changelog);
        MasterUnioneService.Rinomina(_state, _state.Master.Componente, "Componente", "BCM", "BCM2", e => e.Nome, new List<string>());
        Assert.Equal("BCM2", Assert.Single(_state.Master.StatiFunzionalitaEcuVeicolo.Load()).Componente);
    }

    [Fact]
    public void Rilascio_FormatoAdditivo_IDatiEsistentiNonCambiano()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new StatoFunzionalitaEcuVeicolo { Funzionalita = "Luci" }, JsonIo.Options);
        Assert.DoesNotContain("Rilascio", json);
        Assert.DoesNotContain("DueDate", json);
        Assert.False(StatoFunzionaleManualeService.ApplicaDecisioni(_state.Master.StatiFunzionalitaEcuVeicolo,
            new[] { new DecisioneStatoFunzionale("Luci", "BCM", "Dalia", Esito.Conforme, Rilascio: StatoRilascio.DaEseguire) }, "n", "Master", true, out _));
    }
}
