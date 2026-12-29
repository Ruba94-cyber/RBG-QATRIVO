using Avalonia.Controls;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>P4 (6): riportare in primo piano (menu della tray, seconda istanza) non deve cambiare lo stato di una finestra
/// massimizzata. Il ripristino a Normale vale solo per una finestra minimizzata.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public class MainWindowPortaInPrimoPianoHeadlessTests
{
    [Fact]
    public void MostraDaTray_UnaFinestraMassimizzataRestaMassimizzata() =>
        LayoutHeadlessSessione.Esegui(() => EseguiConFinestra(finestra =>
        {
            finestra.WindowState = WindowState.Maximized;
            finestra.MostraDaTray();
            Assert.Equal(WindowState.Maximized, finestra.WindowState);
        }));

    [Fact]
    public void MostraDaTray_UnaFinestraMinimizzataTornaNormale() =>
        LayoutHeadlessSessione.Esegui(() => EseguiConFinestra(finestra =>
        {
            finestra.WindowState = WindowState.Minimized;
            finestra.MostraDaTray();
            Assert.Equal(WindowState.Normal, finestra.WindowState);
        }));

    /// <summary>Il riquadro dei campi mancanti non e' modale: Esc nella finestra principale chiude lui, non la pagina in modifica, e
    /// quando la pagina esce dallo schermo il riquadro non resta orfano sopra la lista.</summary>
    [Fact]
    public void RiquadroCampiMancanti_EscChiudePrimaLui_EUscendoDallaPaginaSiChiude() => LayoutHeadlessSessione.Esegui(() =>
        EseguiConFinestra(finestra =>
        {
            var vm = (MainViewModel)finestra.DataContext!;
            var pagina = vm.CurrentPage;
            var ospite = new Avalonia.Controls.Border();
            var radice = (Avalonia.Controls.Panel)finestra.Content!;
            radice.Children.Add(ospite);
            bool Aperto() => finestra.OwnedWindows.OfType<CampiMancantiDialog>().Any(w => w.IsVisible);
            void Apri() => CampiMancantiDialog.Mostra(finestra, ospite, new[] { new CampoMancante("Indica almeno una matricola", "Matricola") }, _ => { });

            Apri();
            Assert.True(Aperto());
            finestra.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape, Source = finestra });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(Aperto());
            Assert.Same(pagina, vm.CurrentPage);

            Apri();
            radice.Children.Remove(ospite);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(Aperto());
        }));

    private static void EseguiConFinestra(Action<MainWindow> verifica)
    {
        var stato = MasterHeadless.StatoConCartella(out var dir);
        try
        {
            var finestra = LayoutHeadlessSessione.CreaFinestraPrincipale(new MainViewModel(stato) { MostraPrimoAvvio = false }, 1280, 672);
            LayoutHeadlessSessione.Mostra(finestra);
            verifica(finestra);
        }
        finally
        {
            MasterHeadless.Pulisci(dir);
        }
    }
}
