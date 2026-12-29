using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using TestLoom.App.Views;

namespace TestLoom.App.Tests;

/// <summary>Difetti grafici 7.16.0: niente si sposta sotto il mouse, la tabella resta dov'era, la rotella non cambia valori. Mouse reale headless.</summary>
[Collection("LayoutHeadless")]
[Trait("Category", "LayoutHeadless")]
public sealed class StabilitaGraficaHeadlessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_Stab_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } }
    }

    private static T Trova<T>(Visual radice, string id) where T : Control =>
        radice.GetVisualDescendants().OfType<T>().First(c => AutomationProperties.GetAutomationId(c) == id);

    private static Rect Area(Visual c, Visual radice) => new(c.TranslatePoint(default, radice)!.Value, c.Bounds.Size);

    private static void AttendiChe(Window finestra, Func<bool> vero)
    {
        for (var i = 0; i < 100 && !vero(); i++) { Thread.Sleep(20); LayoutHeadlessSessione.Assesta(finestra); }
        Assert.True(vero());
        LayoutHeadlessSessione.Assesta(finestra);
    }

    private static TestCase? PrimaVisibile(DataGrid griglia) => griglia.GetVisualDescendants().OfType<DataGridRow>()
        .Where(r => r.IsVisible && r.DataContext is TestCase && r.Bounds.Y > -r.Bounds.Height / 2).MinBy(r => r.Bounds.Y)?.DataContext as TestCase;

    private void ConLista(int larghezza, Action<Window, TestCaseListView, TestCaseListViewModel, DataGrid> prova) => LayoutHeadlessSessione.Esegui(() =>
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        state.Master.Operatori.Save([TestOperatori.Sigilla(new Operatore
        {
            Nome = "Master Prova", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Seed"
        })]);
        Assert.True(state.ImpostaOperatore("Master Prova", "1234"));
        for (var i = 0; i < 60; i++)
            state.TestCases.Save(new TestCase { Id = $"TEST-{i:00}", Componente = i < 5 ? "ABS" : "BCM", Veicolo = "VEI-1" }, isNew: true);
        using var vm = new TestCaseListViewModel(state, _ => { });
        var vista = new TestCaseListView { DataContext = vm };
        var finestra = new Window { Width = larghezza, Height = 768, Content = vista };
        try
        {
            LayoutHeadlessSessione.Mostra(finestra);
            AttendiChe(finestra, () => vm.Righe.Count == 60);
            prova(finestra, vista, vm, vista.FindControl<DataGrid>("TabellaTest")!);
        }
        finally { finestra.Close(); }
    });

    [Theory]
    [InlineData(1366)]
    [InlineData(860)]
    public void ListaTest_SceltaDiUnaRiga_LaTabellaNonSiSposta(int larghezza) => ConLista(larghezza, (finestra, vista, vm, griglia) =>
    {
        var prima = Area(griglia, finestra);
        Assert.False(vm.HaSelezione);
        var punto = prima.TopLeft + new Point(prima.Width / 2, prima.Height / 2);
        finestra.MouseDown(punto, MouseButton.Left);
        finestra.MouseUp(punto, MouseButton.Left);
        AttendiChe(finestra, () => vm.HaSelezione);

        Assert.Equal(prima.Top, Area(griglia, finestra).Top, 1.0);
        var archivia = Trova<TextBlock>(vista, "TestList_SelectionSummary_Text");
        Assert.True(archivia.IsEffectivelyVisible);
        if (larghezza == 1366) Assert.Equal(prima.Height, Area(griglia, finestra).Height, 1.0);
        Assert.True(Area(archivia, finestra).Bottom <= finestra.Height);
    });

    [Fact]
    public void ListaTest_AggiornamentoERicerca_PosizioneConservataENessunaRigaSceltaDaSola() => ConLista(1366, (finestra, vista, vm, griglia) =>
    {
        griglia.ScrollIntoView(vm.Righe[^1], null);
        LayoutHeadlessSessione.Assesta(finestra);
        griglia.ScrollIntoView(vm.Righe[30], null);
        LayoutHeadlessSessione.Assesta(finestra);
        griglia.SelectedItem = vm.Righe[32];
        LayoutHeadlessSessione.Assesta(finestra);
        var inAlto = PrimaVisibile(griglia)!.Id;
        var scelto = vm.Righe[32].Id;
        Assert.NotEqual(vm.Righe[0].Id, inAlto);

        // Stesse righe rilette dal disco: istanze nuove, stessa posizione e stessa scelta.
        vm.Righe.ReplaceWith(vm.Righe.Select(t => new TestCase { Id = t.Id, Componente = t.Componente, Veicolo = t.Veicolo }).ToList());
        LayoutHeadlessSessione.Assesta(finestra);
        Assert.Equal(inAlto, PrimaVisibile(griglia)!.Id);
        Assert.Equal(scelto, Assert.Single(vm.Selezionati).Id);

        // Righe diverse (ricerca): dall'alto e senza scelta automatica della prima riga.
        vm.FiltroTesto = "TEST-0";
        AttendiChe(finestra, () => vm.Righe.Count == 10);
        Assert.Equal(vm.Righe[0].Id, PrimaVisibile(griglia)!.Id);
        Assert.False(vm.HaSelezione);
    });

    [Fact]
    public void ListaTest_RimuoviFiltriCheCompare_NonSpostaIComandi() => ConLista(1366, (finestra, vista, vm, _) =>
    {
        var filtri = Trova<Button>(vista, "TestList_ToggleFiltri_Button");
        var salva = Trova<Button>(vista, "TestList_SalvaVista_Button");
        var (primaFiltri, primaSalva) = (Area(filtri, finestra), Area(salva, finestra));
        vm.FiltroTesto = "TEST-0";
        AttendiChe(finestra, () => Trova<Button>(vista, "TestList_RimuoviFiltri_Button").IsEffectivelyVisible);
        Assert.Equal(primaFiltri, Area(filtri, finestra));
        Assert.Equal(primaSalva, Area(salva, finestra));
    });

    [Fact]
    public void Rotella_SuElencoChiuso_ScorreLaPaginaENonCambiaIlValore() => LayoutHeadlessSessione.Esegui(() =>
    {
        RotellaSicura.Configura();
        var elenco = new ComboBox { ItemsSource = new[] { "A", "B", "C" }, SelectedIndex = 1, Width = 200 };
        var data = new CalendarDatePicker { SelectedDate = new DateTime(2026, 12, 9), Width = 200 };
        var scorrimento = new ScrollViewer { Content = new StackPanel { Children = { elenco, data, new Border { Height = 2000 } } } };
        var finestra = new Window { Width = 400, Height = 300, Content = scorrimento };
        try
        {
            LayoutHeadlessSessione.Mostra(finestra);
            foreach (var c in new Control[] { elenco, data })
            {
                scorrimento.Offset = default;
                LayoutHeadlessSessione.Assesta(finestra);
                c.Focus();
                var p = Area(c, finestra).Center;
                finestra.MouseMove(p);
                finestra.MouseWheel(p, new Vector(0, -1));
                LayoutHeadlessSessione.Assesta(finestra);
                Assert.True(scorrimento.Offset.Y > 0, c.GetType().Name);
            }
            Assert.Equal(1, elenco.SelectedIndex);
            Assert.Equal(new DateTime(2026, 12, 9), data.SelectedDate);
        }
        finally { finestra.Close(); }
    });

    [Fact]
    public void ColMouseSopraIlTestoDeiPulsantiScuriOColoratiRestaLeggibile() => LayoutHeadlessSessione.Esegui(() =>
    {
        var pulsanti = new[] { "Primary", "Danger", "SecondaryDark", "Colorato" }.Select(classe =>
        {
            var b = new Button { Content = classe, Classes = { classe } };
            if (classe == "Colorato") (b.Background, b.Foreground) = (Avalonia.Media.Brushes.DarkSlateGray, Avalonia.Media.Brushes.White);
            return b;
        }).ToArray();
        var pannello = new StackPanel { Spacing = 10 };
        pannello.Children.AddRange(pulsanti);
        var finestra = new Window { Width = 400, Height = 300, Content = pannello };
        try
        {
            LayoutHeadlessSessione.Mostra(finestra);
            foreach (var b in pulsanti)
            {
                var punto = Area(b, finestra).Center;
                var testo = b.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
                finestra.MouseMove(punto);
                LayoutHeadlessSessione.Assesta(finestra);
                Assert.True(b.IsPointerOver);
                Assert.Equal(Colors(b.Foreground), Colors(testo.Foreground));
                if (b.Classes.Contains("Colorato")) Assert.Equal(Colors(b.Background), Colors(testo.Background));
                finestra.MouseDown(punto, MouseButton.Left);
                LayoutHeadlessSessione.Assesta(finestra);
                Assert.True(b.IsPressed);
                Assert.Equal(Colors(b.Foreground), Colors(testo.Foreground));
                finestra.MouseUp(punto, MouseButton.Left);
            }
        }
        finally { finestra.Close(); }

        static Avalonia.Media.Color Colors(Avalonia.Media.IBrush? b) => Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(b).Color;
    });

    private static int RigheIntere(DataGrid griglia) => griglia.GetVisualDescendants().OfType<DataGridRow>()
        .Count(r => r.IsVisible && r.Bounds.Height > 0 && Area(r, griglia).Bottom <= griglia.Bounds.Height + 0.5);

    /// <summary>Anomalie e CR aperte su un portatile: almeno cinque righe per tabella, la pagina scorre e nulla resta tagliato fuori.</summary>
    [Fact]
    public void AnomalieECr_1366x768_CinqueRigheCiascuna_ELaPaginaScorre() => LayoutHeadlessSessione.Esegui(() =>
    {
        LayoutAdattivo.ReimpostaStato();
        var stato = TestStateFactory.Create();
        var finestra = LayoutHeadlessSessione.CreaFinestraPrincipale(new MainViewModel(stato) { MostraPrimoAvvio = false }, 1366, 768);
        ViewStateService.ScriviPerOperatore("Anomalie.CrEspansa", "1");
        var nc = new NonConformitaViewModel(stato, _ => { }) { FiltroTipo = FiltroTipoAnomaliaOCr.Entrambi };
        nc.Righe.ReplaceWith(Enumerable.Range(1, 40).Select(i => new NcRiga { Nc = new NonConformita { Id = $"NC-{i:0000}", Descrizione = $"Anomalia {i}" }, TestCaseIdVisualizzato = $"ST-{i:000}" }).ToList());
        nc.ChangeRequests.ReplaceWith(Enumerable.Range(1, 40).Select(i => new ChangeRequest { Id = $"CR-{i:0000}", Titolo = $"Change request {i}" }).ToList());
        var vista = new NonConformitaView();
        try
        {
            LayoutHeadlessSessione.Mostra(finestra);
            finestra.FindControl<ContentControl>("PaginaCorrenteHost")!.Content = vista;
            LayoutHeadlessSessione.Assesta(finestra);
            vista.DataContext = nc;
            for (var i = 0; i < 6; i++) LayoutHeadlessSessione.Assesta(finestra);
            Assert.True(RigheIntere(vista.FindControl<DataGrid>("AnomalieGrid")!) >= 5, "anomalie");
            Assert.True(RigheIntere(vista.FindControl<DataGrid>("ListaCr")!) >= 5, "CR");
            var pagina = vista.FindControl<ScrollViewer>("PaginaScroll")!;
            Assert.True(pagina.Extent.Height > pagina.Viewport.Height);
            pagina.ScrollToEnd();
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.True(Area(vista.FindControl<Border>("CardChangeRequest")!, finestra).Bottom <= 768.5);
        }
        finally { finestra.Hide(); }
    });

    /// <summary>Finestra bassa, due tabelle al minimo: la maniglia si trascina lo stesso, segue il mouse e resta dov'e' stata lasciata.</summary>
    [Fact]
    public void AnomalieECr_FinestraBassa_LaManigliaSiTrascinaERestaDoveLasciata() => LayoutHeadlessSessione.Esegui(() =>
    {
        LayoutAdattivo.ReimpostaStato();
        var stato = TestStateFactory.Create();
        var finestra = LayoutHeadlessSessione.CreaFinestraPrincipale(new MainViewModel(stato) { MostraPrimoAvvio = false }, 1366, 768);
        ViewStateService.ScriviPerOperatore("Anomalie.CrEspansa", "1");
        var nc = new NonConformitaViewModel(stato, _ => { }) { FiltroTipo = FiltroTipoAnomaliaOCr.Entrambi };
        nc.Righe.ReplaceWith(Enumerable.Range(1, 40).Select(i => new NcRiga { Nc = new NonConformita { Id = $"NC-{i:0000}", Descrizione = $"Anomalia {i}" }, TestCaseIdVisualizzato = $"ST-{i:000}" }).ToList());
        nc.ChangeRequests.ReplaceWith(Enumerable.Range(1, 40).Select(i => new ChangeRequest { Id = $"CR-{i:0000}", Titolo = $"Change request {i}" }).ToList());
        var vista = new NonConformitaView();
        try
        {
            LayoutHeadlessSessione.Mostra(finestra);
            finestra.FindControl<ContentControl>("PaginaCorrenteHost")!.Content = vista;
            LayoutHeadlessSessione.Assesta(finestra);
            vista.DataContext = nc;
            for (var i = 0; i < 6; i++) LayoutHeadlessSessione.Assesta(finestra);
            vista.RipristinaRapportoPredefinito();
            for (var i = 0; i < 3; i++) LayoutHeadlessSessione.Assesta(finestra);
            var maniglia = vista.FindControl<GridSplitter>("SplitterSchede")!;
            var predefinita = Area(maniglia, finestra).Top;
            var p = Area(maniglia, finestra).Center;
            finestra.MouseMove(p);
            finestra.MouseDown(p, MouseButton.Left);
            for (var i = 1; i <= 6; i++) { finestra.MouseMove(p.WithY(p.Y + 10 * i)); LayoutHeadlessSessione.Assesta(finestra); }
            Assert.InRange(Area(maniglia, finestra).Top, predefinita + 52, predefinita + 68);
            finestra.MouseUp(p.WithY(p.Y + 60), MouseButton.Left);
            for (var i = 0; i < 4; i++) LayoutHeadlessSessione.Assesta(finestra);
            Assert.InRange(Area(maniglia, finestra).Top, predefinita + 50, predefinita + 70);
            Assert.True(RigheIntere(vista.FindControl<DataGrid>("ListaCr")!) >= 5, "CR");
            vista.RipristinaRapportoPredefinito();
            for (var i = 0; i < 4; i++) LayoutHeadlessSessione.Assesta(finestra);
            Assert.InRange(Area(maniglia, finestra).Top, predefinita - 2, predefinita + 2);
        }
        finally { vista.RipristinaRapportoPredefinito(); finestra.Hide(); }
    });

    /// <summary>1366x768 al 150% = 911x512: sotto l'altezza minima la pagina scorre invece di sovrapporsi; un avviso della shell non sposta la pagina.</summary>
    [Fact]
    public void Shell_FinestraPiccolaScorre_EUnAvvisoNonSpostaIlContenuto() => LayoutHeadlessSessione.Esegui(() =>
    {
        LayoutAdattivo.ReimpostaStato();
        var vm = new MainViewModel(TestStateFactory.Create()) { MostraPrimoAvvio = false };
        var finestra = LayoutHeadlessSessione.CreaFinestraPrincipale(vm, 1000, 560);
        try
        {
            LayoutHeadlessSessione.Mostra(finestra);
            var host = finestra.FindControl<ContentControl>("PaginaCorrenteHost")!;
            var scorre = finestra.FindControl<ScrollViewer>("PaginaHostScroll")!;
            Assert.True(double.IsNaN(host.Height)); // alla dimensione minima normale non cambia nulla
            var prima = Area(host, finestra).Top;
            vm.TestoAvvisoInterrotto = "Salvataggio interrotto";
            vm.MostraAvvisoInterrotto = true;
            LayoutHeadlessSessione.Assesta(finestra);
            Assert.Equal(prima, Area(host, finestra).Top);
            vm.MostraAvvisoInterrotto = false;
            finestra.MinWidth = finestra.MinHeight = 100;
            finestra.Width = 911; finestra.Height = 464;
            for (var i = 0; i < 3; i++) LayoutHeadlessSessione.Assesta(finestra);
            Assert.True(host.Bounds.Height >= 680);
            Assert.True(scorre.Extent.Height > scorre.Viewport.Height);
        }
        finally { finestra.Hide(); }
    });

}
