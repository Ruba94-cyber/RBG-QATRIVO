using Avalonia.Controls;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Bug utente 2026-11-27: dopo un salvataggio fallito con componente vuota il campo componente veniva evidenziato in giallo
/// (Spotlight "campo-Componente") e l'evidenziazione restava su ogni test creato dopo, perché Spotlight.TargetId è statico e
/// il controllo componente del nuovo editor si registrava ereditando la classe. Ora si spegne aprendo un altro test e quando il
/// campo viene compilato; i target del tour guidato non vengono toccati.</summary>
[Collection("Localization")]
public sealed class EvidenziazioneCampoMancanteTests : IDisposable
{
    public void Dispose() => Spotlight.TargetId = null;

    private static Button CampoEcuDiUnEditor()
    {
        var campo = new Button();
        Spotlight.SetTargetId(campo, "campo-" + CampiSistema.Componente);
        return campo;
    }

    [Fact]
    public void SalvaFallitoSenzaEcu_NuovoTest_NessunaEvidenziazioneEcu()
    {
        var primo = CampoEcuDiUnEditor();
        SpotlightCampi.Evidenzia(CampiSistema.Componente);             // VaiAlCampo dopo il salvataggio fallito
        Assert.Contains("SpotlightTarget", primo.Classes);

        SpotlightCampi.Rilascia();                               // apertura/creazione di un altro test (DataContextChanged)
        var secondo = CampoEcuDiUnEditor();                      // il campo componente del nuovo editor si registra

        Assert.DoesNotContain("SpotlightTarget", secondo.Classes);
        Assert.DoesNotContain("SpotlightTarget", primo.Classes);
        GC.KeepAlive(primo);
    }

    [Fact]
    public void CampoCompilato_SpegneLEvidenziazione_CampoAncoraVuoto_LaMantiene()
    {
        var campo = CampoEcuDiUnEditor();
        SpotlightCampi.Evidenzia(CampiSistema.Componente);

        SpotlightCampi.RilasciaSeCompilato(_ => false);
        Assert.Contains("SpotlightTarget", campo.Classes);

        SpotlightCampi.RilasciaSeCompilato(chiave => chiave == CampiSistema.Componente);
        Assert.DoesNotContain("SpotlightTarget", campo.Classes);
    }

    [Fact]
    public void Rilascia_NonToccaIlTargetDelTourGuidato()
    {
        Spotlight.TargetId = "tour-passo-1";
        SpotlightCampi.Rilascia();
        SpotlightCampi.RilasciaSeCompilato(_ => true);
        Assert.Equal("tour-passo-1", Spotlight.TargetId);
    }
}
