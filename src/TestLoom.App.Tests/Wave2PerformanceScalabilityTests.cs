using System.Globalization;
using Avalonia.Media;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

public class Wave2PerformanceScalabilityTests : IDisposable
{
    private readonly string _dir;

    public Wave2PerformanceScalabilityTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "TestLoomWave2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Converters_RestituisconoStessaIstanzaBrushImmutabile()
    {
        void VerificaSame(Avalonia.Data.Converters.IValueConverter conv, object? val, object? param = null)
        {
            var b1 = conv.Convert(val, typeof(IBrush), param, CultureInfo.InvariantCulture);
            var b2 = conv.Convert(val, typeof(IBrush), param, CultureInfo.InvariantCulture);
            Assert.Same(b1, b2);
            if (b1 is IBrush brush && !ReferenceEquals(brush, Brushes.Transparent) && !ReferenceEquals(brush, Brushes.White))
                Assert.IsAssignableFrom<IImmutableBrush>(brush);
        }

        VerificaSame(SchedaAttivaSfondoConverter.Instance, 1, "1");
        VerificaSame(SchedaAttivaTestoConverter.Instance, 0, "1");
        VerificaSame(EsitoColorConverter.Instance, Esito.Conforme);
        VerificaSame(EsitoTextColorConverter.Instance, Esito.NonConforme);
        VerificaSame(ColoreEvidenziazioneBrushConverter.Instance, ColoreEvidenziazione.Giallo);
        VerificaSame(StatoWorkingUnitColorConverter.Instance, StatoManualeWorkingUnit.Ok);
        VerificaSame(StatoWorkingUnitTextColorConverter.Instance, StatoManualeWorkingUnit.Problemi);
        VerificaSame(BoolToSyncColorConverter.Instance, true);
        VerificaSame(BoolToSyncTextColorConverter.Instance, false);
        VerificaSame(CellaNonApplicabileBrushConverter.Instance, true);

        var cella = new CellaMatriceReport { ModalitaStato = true, Stati = new StatiMatrice(1, 0, 0, 0, 0, 0) };
        VerificaSame(CellaStatoPennelloConverter.Instance, cella, "sfondo");
        VerificaSame(CellaStatoPennelloConverter.Instance, cella, "testo");
        var cellaDefault = new CellaMatriceReport { ModalitaStato = false };
        VerificaSame(CellaStatoPennelloConverter.Instance, cellaDefault, "testo");
    }

    [Fact]
    public void EtichettaRipetizioneConverter_SingoloPasso_GestisceEdgeCase()
    {
        var root = new Condizione { Uid = Guid.NewGuid(), Funzionalita = "ABS" };
        var retry2 = new Condizione { Uid = Guid.NewGuid(), OperazioneOrigineUid = root.Uid, Funzionalita = "ABS" };
        var altra = new Condizione { Uid = Guid.NewGuid(), Funzionalita = "BCM" };
        var retry3 = new Condizione { Uid = Guid.NewGuid(), OperazioneOrigineUid = root.Uid, Funzionalita = "ABS" };
        var lista = new[] { root, retry2, altra, retry3 };

        var res2 = EtichettaRipetizioneConverter.Instance.Convert(new object?[] { retry2, lista }, typeof(string), null, CultureInfo.InvariantCulture) as string;
        var res3 = EtichettaRipetizioneConverter.Instance.Convert(new object?[] { retry3, lista }, typeof(string), null, CultureInfo.InvariantCulture) as string;
        Assert.NotNull(res2);
        Assert.NotNull(res3);
        Assert.Contains("ABS", res2);
        Assert.Contains("2", res2);
        Assert.Contains("3", res3);

        // Root non prima nella lista e Guid.Empty non devono confondersi con altri elementi vuoti.
        var emptyA = new Condizione { Uid = Guid.Empty, OperazioneOrigineUid = root.Uid };
        var emptyB = new Condizione { Uid = Guid.Empty, OperazioneOrigineUid = root.Uid };
        var ordineInverso = new[] { retry2, emptyA, root, emptyB };
        var resInv = EtichettaRipetizioneConverter.Instance.Convert(new object?[] { retry2, ordineInverso }, typeof(string), null, CultureInfo.InvariantCulture) as string;
        Assert.NotNull(resInv);
        Assert.Contains("ABS", resInv);
        Assert.Contains("1", resInv);

        // Root mancante: fallback numerico senza eccezioni.
        var soloRetry = new[] { retry2, retry3 };
        var resOrfano = EtichettaRipetizioneConverter.Instance.Convert(new object?[] { retry3, soloRetry }, typeof(string), null, CultureInfo.InvariantCulture) as string;
        Assert.NotNull(resOrfano);
        Assert.Contains("2", resOrfano);
    }

    [Fact]
    public void PolarionGridLifecycleConverter_TtlEstesoEInvalidatePulito()
    {
        Assert.True(PolarionGridLifecycleConverter.PositiveCacheTtl >= TimeSpan.FromSeconds(60));
        Assert.True(PolarionGridLifecycleConverter.SettingsCacheTtl >= TimeSpan.FromSeconds(60));
        PolarionGridLifecycleConverter.EvictCacheIfNeeded(DateTimeOffset.UtcNow);
        PolarionGridLifecycleConverter.Invalidate();
    }

    [Fact]
    public void TestCaseENonConformita_RefreshIndex_RiusaInvariateEAggiornaModificate()
    {
        using var state = TestStateFactory.Create();
        state.InizializzaCartella(_dir);

        var tc = new TestCase { Id = "TC-REUSE-1", Componente = "BCM", Descrizione = "Test riuso" };
        state.TestCases.Save(tc, isNew: true);
        var primaTc = state.TestCases.GetAll().Single(t => t.Id == "TC-REUSE-1");

        state.TestCases.RefreshIndex();
        var dopoTc = state.TestCases.GetAll().Single(t => t.Id == "TC-REUSE-1");
        Assert.Same(primaTc, dopoTc);

        var tcMod = state.TestCases.GetAll().Single(t => t.Id == "TC-REUSE-1");
        tcMod.Descrizione = "Test modificato";
        state.TestCases.Save(tcMod, isNew: false);
        state.TestCases.RefreshIndex();
        var aggiornatoTc = state.TestCases.GetAll().Single(t => t.Id == "TC-REUSE-1");
        Assert.Equal("Test modificato", aggiornatoTc.Descrizione);

        var nc = new NonConformita { Id = "NC-REUSE-1", Descrizione = "NC riuso", TestUid = tc.Uid, TestCaseId = tc.Id };
        state.NonConformita.Save(nc);
        var primaNc = state.NonConformita.PeekAllReadOnly().Single(n => n.Id == "NC-REUSE-1");

        state.NonConformita.RefreshIndex();
        var dopoNc = state.NonConformita.PeekAllReadOnly().Single(n => n.Id == "NC-REUSE-1");
        Assert.Same(primaNc, dopoNc);

        var ncMod = state.NonConformita.GetAll().Single(n => n.Id == "NC-REUSE-1");
        ncMod.Descrizione = "NC modificata";
        state.NonConformita.Save(ncMod, ncMod.RevisioneDati);
        state.NonConformita.RefreshIndex();
        var aggiornatoNc = state.NonConformita.PeekAllReadOnly().Single(n => n.Id == "NC-REUSE-1");
        Assert.Equal("NC modificata", aggiornatoNc.Descrizione);
    }

    [Fact]
    public async Task TestCaseRepository_LettureConcorrentiDuranteScritture_PrivateCacheSenzaErrori()
    {
        using var state = TestStateFactory.Create();
        state.InizializzaCartella(_dir);
        for (var i = 0; i < 10; i++)
            state.TestCases.Save(new TestCase { Id = $"TC-CONC-{i}", Componente = "ECM", Descrizione = $"Item {i}" }, isNew: true);

        using var cts = new CancellationTokenSource();
        var lettore = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var count = state.TestCases.GetAll().Count;
                Assert.True(count >= 10);
            }
        });

        for (var i = 10; i < 25; i++)
            state.TestCases.Save(new TestCase { Id = $"TC-CONC-{i}", Componente = "ECM", Descrizione = $"Item {i}" }, isNew: true);

        cts.Cancel();
        await lettore;
        Assert.Equal(25, state.TestCases.GetAll().Count);
    }

    [Fact]
    public void GlobalSearchETestCaseList_DisposePulitoEIdempotente()
    {
        using var state = TestStateFactory.Create();
        state.InizializzaCartella(_dir);
        state.TestCases.Save(new TestCase { Id = "TC-SEARCH-1", Componente = "BCM", Descrizione = "Ricerca" }, isNew: true);

        var search = new GlobalSearchViewModel(state, _ => { }, debounceMs: 50);
        search.Query = "TC-SEARCH";
        search.Dispose();
        search.Dispose(); // idempotente
        search.Query = "TC-SEARCH-1"; // post-dispose: non deve avviare nuove ricerche
        Assert.Empty(search.Risultati);
        state.RicaricaTutto();

        var list = new TestCaseListViewModel(state, _ => { });
        list.FiltroTestoDigitato = "xyz";
        list.Dispose();
        list.Dispose(); // idempotente
    }

    [Fact]
    public void ReportViewModel_FiltroTempoSincronoSenzaBackgroundEDisposePulito()
    {
        using var state = TestStateFactory.Create();
        state.InizializzaCartella(_dir);

        using (var vmSync = new ReportViewModel(state, aggiornaInBackground: false))
        {
            vmSync.TestoFiltroTempoOperazione = "10";
            Assert.Equal("10", ViewStateService.Leggi(state, "Report.FiltroTempoOperazione.Minuti"));
        }

        using (var vmBg = new ReportViewModel(state, aggiornaInBackground: true))
        {
            vmBg.TestoFiltroTempoOperazione = "2";
            vmBg.TestoFiltroTempoOperazione = "25";
            // Finché il debounce non scade non scrive sincronamente sul thread UI.
            Assert.Equal("10", ViewStateService.Leggi(state, "Report.FiltroTempoOperazione.Minuti"));
        }
    }
}
