using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using TestLoom.App.Services;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Export guidato: veicolo, poi ambienti di quel veicolo, poi conferma. Il banco e il veicolo non chiedono gli ambienti.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public sealed class ExportVeicoloDialogoHeadlessTests
{
    private static readonly IReadOnlyList<VeicoloEsportabile> Veicoli =
    [
        new("Dalia", ["Dalia"], 3, [("prod.", 2), ("prod. val.", 1)]), new("Bus", ["Bus"], 1, [("test", 1)]), new("Nuovo", ["Nuovo"], 0, []),
    ];

    private static T Trova<T>(ExportVeicoloDialogo d, string id) where T : Control =>
        d.Finestra.GetVisualDescendants().OfType<T>().First(c => AutomationProperties.GetAutomationId(c) == id);
    private static void Scegli(ExportVeicoloDialogo d, int indice) { Trova<ListBox>(d, "ExportVeicolo_Elenco").SelectedIndex = indice; d.Finestra.UpdateLayout(); }
    private static void Clic(ExportVeicoloDialogo d, string id) => Trova<Button>(d, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public void Banco_NonChiedeAmbienti_ParteDalVeicoloDellaPagina_EAnnullaNonEsporta() => LayoutHeadlessSessione.Esegui(() =>
    {
        var d = new ExportVeicoloDialogo(TipoExportVeicolo.Banco, Veicoli, "Bus", null, "");
        d.Finestra.Show(); d.Finestra.UpdateLayout();
        try
        {
            Assert.False(Trova<StackPanel>(d, "ExportVeicolo_Ambienti").IsVisible);
            Assert.False(Trova<CheckBox>(d, "ExportVeicolo_FiltriPagina").IsVisible);
            Assert.True(Trova<Button>(d, "ExportVeicolo_Esporta").IsEnabled);
            Clic(d, "ExportVeicolo_Annulla");
            Assert.Null(d.Risultato.Result);
        }
        finally { d.Finestra.Close(); }
    });

}
