using TestLoom.App.Models;

namespace TestLoom.App.Tests;

/// <summary>Rimozione di un singolo collegamento Ticketing: solo quel collegamento, senza perdere le voci non valide.</summary>
public sealed class RequisitoPolarionRimuoviTests
{
    private static Requisito Req(string? progetto, string? id, params RequisitoPolarionRiferimento[] aggiuntivi) => new()
    {
        Id = "R1",
        Testo = "Testo",
        UltimaModifica = DateTime.Now,
        ModificatoDa = "Test",
        PolarionProgetto = progetto,
        PolarionWorkItemId = id,
        PolarionCollegamentiAggiuntivi = aggiuntivi.Length == 0 ? null : aggiuntivi.ToList(),
    };

    private static RequisitoPolarionRiferimento Rif(string progetto, string id) => new() { Progetto = progetto, WorkItemId = id };

    [Fact]
    public void Rimuovi_ToglieSoloIlLinkIndicato_ConservaLeVociNonValideNellOrdine()
    {
        var r = Req("REQ_PROJ", "REQ-1", Rif("REQ_PROJ", "REQ-2"), Rif("bad proj!", "???"), Rif("OTHER", "OT-3"));

        RequisitoPolarionRegole.Rimuovi(r, new RequisitoPolarionLink("REQ_PROJ", "REQ-2"));

        Assert.Equal("REQ_PROJ", r.PolarionProgetto);
        Assert.Equal("REQ-1", r.PolarionWorkItemId);
        var aggiuntivi = Assert.IsType<List<RequisitoPolarionRiferimento>>(r.PolarionCollegamentiAggiuntivi);
        Assert.Equal(2, aggiuntivi.Count);
        Assert.Equal("bad proj!", aggiuntivi[0].Progetto);
        Assert.Equal("???", aggiuntivi[0].WorkItemId);
        Assert.Equal("OTHER", aggiuntivi[1].Progetto);
        Assert.Equal("OT-3", aggiuntivi[1].WorkItemId);
    }

    [Fact]
    public void Rimuovi_IlPrimoValido_PromuoveIlSuccessivoEConservaIInvalidi()
    {
        var r = Req("REQ_PROJ", "REQ-1", Rif("OTHER", "OT-3"), Rif("bad proj!", "???"));

        RequisitoPolarionRegole.Rimuovi(r, new RequisitoPolarionLink("req_proj", "req-1"));

        Assert.Equal("OTHER", r.PolarionProgetto);
        Assert.Equal("OT-3", r.PolarionWorkItemId);
        var aggiuntivi = Assert.IsType<List<RequisitoPolarionRiferimento>>(r.PolarionCollegamentiAggiuntivi);
        var solo = Assert.Single(aggiuntivi);
        Assert.Equal("bad proj!", solo.Progetto);
    }

    [Fact]
    public void Rimuovi_ConScalareNonValido_NonToccaIlCampoScalareENeLeVoci()
    {
        var r = Req("bad proj!", "???", Rif("REQ_PROJ", "REQ-2"));

        RequisitoPolarionRegole.Rimuovi(r, new RequisitoPolarionLink("REQ_PROJ", "REQ-2"));

        Assert.Equal("bad proj!", r.PolarionProgetto);
        Assert.Equal("???", r.PolarionWorkItemId);
        Assert.Null(r.PolarionCollegamentiAggiuntivi);
    }

    [Fact]
    public void Rimuovi_UnicoCollegamentoValido_AzzeraIlCampoScalare()
    {
        var r = Req("REQ_PROJ", "REQ-1");

        RequisitoPolarionRegole.Rimuovi(r, new RequisitoPolarionLink("REQ_PROJ", "REQ-1"));

        Assert.Null(r.PolarionProgetto);
        Assert.Null(r.PolarionWorkItemId);
        Assert.Null(r.PolarionCollegamentiAggiuntivi);
        Assert.Empty(RequisitoPolarionRegole.Tutti(r));
    }
}
