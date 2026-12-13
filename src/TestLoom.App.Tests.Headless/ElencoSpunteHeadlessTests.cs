using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TestLoom.App.Views.Controls;

namespace TestLoom.App.Tests;

/// <summary>Menu a spunte: stesso schema delle tendine, ricerca solo oltre 10 voci.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public sealed class ElencoSpunteHeadlessTests
{
    private static StackPanel Pannello(int voci)
    {
        var panel = new StackPanel();
        for (var i = 1; i <= voci; i++) panel.Children.Add(new CheckBox { Content = "Componente " + i, IsChecked = i == 2 });
        return panel;
    }

    [Fact]
    public void FinoADieciVoci_RestaIlMenuSemplice() => LayoutHeadlessSessione.Esegui(() =>
    {
        var panel = Pannello(10);
        Assert.Same(panel, ElencoSpunte.ConRicerca(panel));
    });

    [Fact]
    public void OltreDieciVoci_LaRicercaNascondeSenzaToccareLeSpunte() => LayoutHeadlessSessione.Esegui(() =>
    {
        var panel = Pannello(12);
        var finestra = new Window { Content = ElencoSpunte.ConRicerca(panel) };
        try
        {
            LayoutHeadlessSessione.Mostra(finestra);
            var ricerca = finestra.GetVisualDescendants().OfType<TextBox>()
                .Single(t => AutomationProperties.GetAutomationId(t) == ElencoSpunte.AutomationIdRicerca);
            ricerca.Text = "componente 1";
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.Equal(new[] { "Componente 1", "Componente 10", "Componente 11", "Componente 12" },
                panel.Children.Cast<CheckBox>().Where(c => c.IsVisible).Select(c => (string)c.Content!));
            Assert.True(((CheckBox)panel.Children[1]).IsChecked);
            ricerca.Text = "";
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.All(panel.Children, c => Assert.True(c.IsVisible));
        }
        finally { finestra.Close(); }
    });
}
