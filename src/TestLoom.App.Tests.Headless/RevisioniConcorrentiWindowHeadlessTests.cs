using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Schermata di unione delle revisioni concorrenti (Category=LayoutHeadless).</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public sealed class RevisioniConcorrentiWindowHeadlessTests
{
    private static T PerId<T>(Visual radice, string id) where T : Visual =>
        radice.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    [Fact]
    public void OperazioneConRisultatiDiversi_PreselezionaLaPiuRecente_EOffreDiTenereEntrambe()
    {
        LayoutHeadlessSessione.Esegui(() =>
        {
            var prima = new Esecuzione { Iterazione = 2, Operatore = "Anna", Data = new DateTime(2026, 12, 1) };
            var dopo = new Esecuzione { Iterazione = 3, Operatore = "Bruno", Data = new DateTime(2026, 12, 2) };
            var a = new Condizione { Funzionalita = "F1", Esito = Esito.Conforme };
            var b = new Condizione { Funzionalita = "F1", Esito = Esito.NonConforme };
            prima.Condizioni.Add(a);
            dopo.Condizioni.Add(b);
            var piano = new PianoUnioneRevisioni(new CoppiaConcorrente(prima.Data, "Anna", dopo.Data, "Bruno", false), prima, dopo,
                new[] { new RigaUnione(b.Uid, a, b, TipoRigaUnione.DaScegliere, SceltaOperazione.Corrente, true) });
            var w = new TestMergeDecisionsWindow(new UnioneRevisioniRequest("T-1", piano));
            try
            {
                LayoutHeadlessSessione.Mostra(w);
                var id = "TestMerge_Decisione_" + b.Uid.ToString("N");
                Assert.True(PerId<RadioButton>(w, id + "_Altra").IsChecked);
                Assert.True(PerId<Button>(w, "UnioneRev_Conferma_Button").IsEnabled);
                PerId<RadioButton>(w, id + "_Entrambe").IsChecked = true;
                LayoutHeadlessSessione.Assesta(w);
                Assert.False(PerId<RadioButton>(w, id + "_Altra").IsChecked);
            }
            finally { w.Close(); }
        });
    }
}
