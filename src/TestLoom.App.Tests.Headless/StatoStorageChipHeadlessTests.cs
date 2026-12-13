using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Chip di stato operativo nella sidebar: presente, legato al ViewModel (testo, colore) e visibile solo a workspace aperto.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public class StatoStorageChipHeadlessTests
{
    [Fact]
    public void Chip_ESuaMostraTestoEColoreDelViewModel() =>
        LayoutHeadlessSessione.Esegui(() =>
        {
            var stato = MasterHeadless.StatoConCartella(out var dir);
            try
            {
                var vm = new MainViewModel(stato) { MostraPrimoAvvio = false };
                var finestra = LayoutHeadlessSessione.CreaFinestraPrincipale(vm, 1280, 672);
                LayoutHeadlessSessione.Mostra(finestra);

                vm.TestoChipSalute = StorageHealthText.StateLabel(OperationalState.Recovering);
                vm.SfondoChipSalute = Brush.Parse(StorageHealthText.ChipColorHex(OperationalState.Recovering));
                vm.MostraChipSalute = true;

                var chip = finestra.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => b.Name == null && Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "Main_StatoStorage_Chip");
                Assert.NotNull(chip);
                Assert.True(chip!.IsVisible);
                var testo = chip.GetVisualDescendants().OfType<TextBlock>()
                    .First(t => Avalonia.Automation.AutomationProperties.GetAutomationId(t) == "Main_StatoStorage_Text");
                Assert.Equal(StorageHealthText.StateLabel(OperationalState.Recovering), testo.Text);
                Assert.Equal(Brush.Parse("#B45309").ToString(), ((ISolidColorBrush)chip.Background!).ToString());

                vm.MostraChipSalute = false;
                Assert.False(chip.IsVisible);
            }
            finally
            {
                MasterHeadless.Pulisci(dir);
            }
        });
}
