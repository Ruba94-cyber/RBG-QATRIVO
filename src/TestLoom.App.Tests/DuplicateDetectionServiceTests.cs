using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

public class DuplicateDetectionServiceTests
{
    private static readonly Guid TemplateBanco = Guid.NewGuid();
    private static readonly Guid TemplateVeicolo = Guid.NewGuid();

    [Fact]
    public void TrovaIdDuplicati_RilevaDuePercorsiConLoStessoId()
    {
        var file = new[]
        {
            ("C:/dati/testcase_componente-TEST-BCM-20260813-OPA-01.json", "Componente-TEST-BCM-20260813-OPA-01"),
            ("C:/dati/testcase_componente-TEST-BCM-20260813-OPA-01-PC2.json", "Componente-TEST-BCM-20260813-OPA-01"),
            ("C:/dati/testcase_componente-TEST-BCM-20260813-OPA-02.json", "Componente-TEST-BCM-20260813-OPA-02"),
        };

        var duplicati = DuplicateDetectionService.TrovaIdDuplicati(file);

        var duplicato = Assert.Single(duplicati);
        Assert.Equal("Componente-TEST-BCM-20260813-OPA-01", duplicato.Id);
        Assert.Equal(2, duplicato.Percorsi.Count);
    }

    [Fact]
    public void TrovaIdDuplicati_NessunDuplicato_RitornaListaVuota()
    {
        var file = new[]
        {
            ("a.json", "ID-1"),
            ("b.json", "ID-2"),
        };

        Assert.Empty(DuplicateDetectionService.TrovaIdDuplicati(file));
    }

    [Fact]
    public void TrovaIdDuplicati_ListaVuota_NonSolleva()
    {
        Assert.Empty(DuplicateDetectionService.TrovaIdDuplicati(Array.Empty<(string, string)>()));
    }

    private static TestCase Test(string id, string componente, Guid template, params string[] requisiti) =>
        new() { Id = id, Componente = componente, TestTemplateUid = template, RequisitoId = requisiti.ToList() };

    [Fact]
    public void TrovaCandidatiIterazione_StessoRequisitoStessaEcuStessoTipo_EProposto()
    {
        var archivio = new[] { Test("TC-1", "Componente-A", TemplateBanco, "R1") };

        var candidati = DuplicateDetectionService.TrovaCandidatiIterazione(
            archivio, "Componente-A", new[] { "R1" }, Array.Empty<string>(), TemplateBanco, "SW1", "HW1");

        Assert.Single(candidati);
    }

    [Fact]
    public void TrovaCandidatiIterazione_BaselineDiversa_RestaPropostoMaSegnalato()
    {
        var esistente = Test("TC-1", "Componente-A", TemplateBanco, "R1");
        esistente.Esecuzioni.Add(new Esecuzione { BaselineSw = "1.0", BaselineHw = "H1", Matricola = "V" });

        var candidati = DuplicateDetectionService.TrovaCandidatiIterazione(
            new[] { esistente }, "Componente-A", new[] { "R1" }, Array.Empty<string>(), TemplateBanco, "2.0", "H1");

        var candidato = Assert.Single(candidati);
        Assert.True(candidato.BaselineDiversa);
    }

    [Fact]
    public void TrovaCandidatiIterazione_SenzaRequisitoNeFunzionalita_NonPropongeNulla()
    {
        var archivio = new[] { Test("TC-1", "Componente-A", TemplateBanco, "R1") };
        var candidati = DuplicateDetectionService.TrovaCandidatiIterazione(
            archivio, "Componente-A", Array.Empty<string>(), Array.Empty<string>(), TemplateBanco, "SW", "HW");
        Assert.Empty(candidati);
    }

    private static TestCase ConOperazioni(string id, string veicolo, string[] funzionalita, params (string Funz, Esito Esito)[] operazioni)
    {
        var t = new TestCase { Id = id, Componente = "Componente-A", Veicoli = { veicolo }, TestTemplateUid = TemplateBanco, Funzionalita = funzionalita.ToList() };
        t.Esecuzioni.Add(new Esecuzione { Condizioni = operazioni.Select(o => new Condizione { Funzionalita = o.Funz, Esito = o.Esito }).ToList() });
        return t;
    }

    private static List<TestCaseCandidato> Suggeriti(TestCase esistente, string[] veicoli, params string[] funzionalita) =>
        DuplicateDetectionService.TrovaCandidatiIterazione(new[] { esistente }, new[] { "Componente-A" }, Array.Empty<string>(), funzionalita,
            TemplateBanco, "", "", null, veicoli);

    [Fact]
    public void Riuso_VoceInComuneMaTuttoEseguito_NonProponeNulla() =>
        Assert.Empty(Suggeriti(ConOperazioni("TC-1", "V1", new[] { "F1", "F2" }, ("F1", Esito.Conforme), ("F2", Esito.NonConforme)), new[] { "V1" }, "F1"));

    [Fact]
    public void Riuso_LavoroApertoSoloSuAltreFunzionalita_NonProponeNulla() =>
        Assert.Empty(Suggeriti(ConOperazioni("TC-1", "V1", new[] { "F1", "F2" }, ("F1", Esito.Conforme), ("F2", Esito.DaEseguire)), new[] { "V1" }, "F1"));

    [Theory]
    [InlineData(Esito.DaEseguire, 1, 0)]
    [InlineData(Esito.NonApplicabile, 0, 1)]
    public void Riuso_FunzionalitaDaEseguireONa_ProponeConMotivo(Esito esito, int daEseguire, int na)
    {
        var c = Assert.Single(Suggeriti(ConOperazioni("TC-1", "V1", new[] { "F1", "F2" }, ("F1", esito), ("F2", Esito.Conforme)), new[] { "V1" }, "F1", "F9"));
        Assert.False(c.Identico);
        Assert.Equal((daEseguire, na), (c.DaEseguire, c.NonApplicabili));
        Assert.Equal(new[] { "F1" }, c.FunzionalitaAperte);
        Assert.Equal(new[] { "F9" }, c.FunzionalitaMancanti);
        Assert.Contains("F9", c.Motivo);
    }

    [Fact]
    public void Riuso_FunzionalitaMaiProvata_Propone() =>
        Assert.Equal(new[] { "F1" }, Assert.Single(Suggeriti(ConOperazioni("TC-1", "V1", new[] { "F1", "F2" }, ("F2", Esito.Conforme)), new[] { "V1" }, "F1")).FunzionalitaAperte);

    [Fact]
    public void Riuso_IdenticoGiaConcluso_Propone() =>
        Assert.True(Assert.Single(Suggeriti(ConOperazioni("TC-1", "V1", new[] { "F1" }, ("F1", Esito.Conforme)), new[] { "V1" }, "F1")).Identico);

    [Fact]
    public void Riuso_VeicoloDiversoONonAncoraScelto_NonProponeNulla()
    {
        var t = ConOperazioni("TC-1", "V1", new[] { "F1" }, ("F1", Esito.DaEseguire));
        Assert.Empty(Suggeriti(t, new[] { "V2" }, "F1"));
        Assert.Empty(Suggeriti(t, Array.Empty<string>(), "F1"));
    }

    [Fact]
    public void Riuso_Annullato_NonProposto()
    {
        var t = ConOperazioni("TC-1", "V1", new[] { "F1" }, ("F1", Esito.DaEseguire));
        t.StatoLavoro = StatoLavoroTest.Annullato;
        Assert.Empty(Suggeriti(t, new[] { "V1" }, "F1"));
    }

    [Fact]
    public void Riuso_AlMassimoTre_PrimaGliIdentici()
    {
        var archivio = Enumerable.Range(1, 6).Select(i => ConOperazioni($"TC-{i}", "V1", i == 5 ? new[] { "F1" } : new[] { "F1", "F2" }, ("F1", Esito.DaEseguire))).ToList();
        var r = DuplicateDetectionService.TrovaCandidatiIterazione(archivio, new[] { "Componente-A" }, Array.Empty<string>(), new[] { "F1" }, TemplateBanco, "", "", null, new[] { "V1" });
        Assert.Equal(DuplicateDetectionService.MassimoSuggerimenti, r.Count);
        Assert.Equal("TC-5", r[0].TestCase.Id);
    }

    [Fact]
    public void TrovaCandidatiCorrelati_SoloTipoTestDiverso()
    {
        var archivio = new[]
        {
            Test("TC-BANCO", "Componente-A", TemplateBanco, "R1"),
            Test("TC-VEICOLO", "Componente-A", TemplateVeicolo, "R1"),
        };

        var correlati = DuplicateDetectionService.TrovaCandidatiCorrelati(archivio, "Componente-A", new[] { "R1" }, Array.Empty<string>(), TemplateBanco);

        var c = Assert.Single(correlati);
        Assert.Equal("TC-VEICOLO", c.Id);
    }
}
