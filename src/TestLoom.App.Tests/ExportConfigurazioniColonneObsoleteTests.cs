using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Preset di export salvati con colonne rimosse dal prodotto: la colonna sostituita si espande in place, senza perdite.</summary>
public sealed class ExportConfigurazioniColonneObsoleteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_ExportColObs_" + Guid.NewGuid().ToString("N"));
    private readonly AppState _state;

    public ExportConfigurazioniColonneObsoleteTests()
    {
        Directory.CreateDirectory(_dir);
        _state = TestStateFactory.Create();
        _state.InizializzaCartella(_dir);
    }

    public void Dispose() { _state.Dispose(); try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void NormalizzaColonne_EspandeWuRevNellaStessaPosizione()
    {
        var uscita = ExportConfigurazioniService.NormalizzaColonne(new[] { "WuExportColStatoAutomatico", "WuExportColWuRev", "WuExportColNumeroTest" });

        Assert.Equal(new[] { "WuExportColStatoAutomatico", "WuExportColWu", "WuExportColRev", "WuExportColNumeroTest" }, uscita);
    }

    [Fact]
    public void NormalizzaColonne_NonDuplicaSeLaNuovaColonnaEraGiaPresente()
    {
        var uscita = ExportConfigurazioniService.NormalizzaColonne(new[] { "WuExportColWu", "WuExportColWuRev" });

        Assert.Equal(new[] { "WuExportColWu", "WuExportColRev" }, uscita);
    }

    [Fact]
    public void Carica_PresetSalvatoConChiaveObsoleta_ConservaLaColonnaWuERevisione()
    {
        var c = new ExportConfigurazione { Nome = "WU legacy", Sezioni = new List<string> { "vista" } };
        c.Colonne["riepilogo"] = new List<string> { "WuExportColWuRev", "WuExportColStatoAutomatico" };
        Assert.Equal(EsitoSalvataggioExport.Salvata, ExportConfigurazioniService.Salva(_state, "wu", c));

        var letta = Assert.Single(ExportConfigurazioniService.Carica(_state, "wu").Configurazioni);

        Assert.Equal(new[] { "WuExportColWu", "WuExportColRev", "WuExportColStatoAutomatico" }, letta.ColonneDi("riepilogo"));
    }

    [Fact]
    public void CaricaUltimaSelezione_ConChiaveObsoleta_EspandeLaColonna()
    {
        var c = new ExportConfigurazione { Nome = "ultima" };
        c.Colonne["veicoli"] = new List<string> { "WuExportColWuRev" };
        ExportConfigurazioniService.SalvaUltimaSelezione(_state, "wu", c);

        var letta = ExportConfigurazioniService.CaricaUltimaSelezione(_state, "wu");

        Assert.NotNull(letta);
        Assert.Equal(new[] { "WuExportColWu", "WuExportColRev" }, letta!.ColonneDi("veicoli"));
    }
}
