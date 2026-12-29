using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Le schede aperte da notifiche e avvisi sono davvero quelle attese nella vista, la guida e' visibile e la finestra
/// bozza/salvata dice sempre cosa si perde con le scelte correnti.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public sealed class GuidaDecisioniHeadlessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_GuidaUi_" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } } }

    [Theory]
    [InlineData(1366)]
    [InlineData(1000)]
    public void VaiAConflitti_ApreLaSchedaGiusta_ConLaGuidaInVista(int larghezza)
    {
        LayoutHeadlessSessione.Esegui(() =>
        {
            var state = TestStateFactory.Create();
            Directory.CreateDirectory(_dir);
            state.InizializzaCartella(_dir);
            var vm = new ImpostazioniViewModel(state, () => { });
            vm.VaiAConflitti();
            var vista = new ImpostazioniView { DataContext = vm };
            var finestra = new Window { Width = larghezza, Height = 768, Content = vista };
            LayoutHeadlessSessione.Mostra(finestra);
            try
            {
                var tab = vista.GetVisualDescendants().OfType<TabControl>().Single(t => AutomationProperties.GetAutomationId(t) == "Impostazioni_Generale_Tab");
                Assert.Equal(vm.TabConflitti, Assert.IsType<TabItem>(tab.SelectedItem).Header);
                var titolo = vista.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetAutomationId(t) == "GuidaConflitti_Titolo_Text");
                Assert.True(titolo.IsEffectivelyVisible && titolo.Bounds.Height > 0);
                Assert.Equal(vm.GuidaConflittiTitolo, titolo.Text);

                vm.VaiAFileConProblemi();
                LayoutHeadlessSessione.Assesta(finestra);
                Assert.Equal(vm.TabDiagnostica, Assert.IsType<TabItem>(tab.SelectedItem).Header);
                Assert.Equal(tab.ItemCount - 1, tab.SelectedIndex);
            }
            finally { finestra.Close(); }
        });
    }

    [Fact]
    public void BozzaControSalvata_IlRiepilogoSegueLeScelte()
    {
        LayoutHeadlessSessione.Esegui(() =>
        {
            var campi = TestCaseMergeCampi();
            var dialog = MergeConflittoDialog.Crea(campi);
            LayoutHeadlessSessione.Mostra(dialog);
            try
            {
                var riepilogo = dialog.FindControl<TextBlock>("RiepilogoText")!;
                string Atteso(int mie, int loro) => string.Format(LocalizationService.Instance.Traduci("MergeRiepilogoFmt"), mie, loro);
                Assert.Equal(Atteso(2, 0), riepilogo.Text);
                dialog.GetVisualDescendants().OfType<RadioButton>().First(r => r.IsChecked != true).IsChecked = true;
                Assert.Equal(Atteso(1, 1), riepilogo.Text);
                Assert.True(riepilogo.IsEffectivelyVisible && riepilogo.Bounds.Height > 0);
            }
            finally { dialog.Close(); }
        });
    }

    private static IReadOnlyList<CampoMergeTestCase> TestCaseMergeCampi() => new[] { CreaCampo("Titolo"), CreaCampo("Note") };
    private static CampoMergeTestCase CreaCampo(string nome) =>
        new(nome, null, System.Text.Json.Nodes.JsonValue.Create("mia"), System.Text.Json.Nodes.JsonValue.Create("loro"), true, null);
}
