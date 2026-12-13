using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>7.5.0: filtri Veicolo/componente dell'elenco requisiti. Stessa semantica (RequisitoApplicabilita.CorrispondeFiltro) nel
/// percorso in memoria (RicalcolaItemsAttivi) e nel percorso paginato SQLite (predicato json_each di LocalMasterIndexStore).</summary>
[Collection("Localization")]
public sealed class RequisitiFiltroVeicoloEcuTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_ReqFiltro_" + Guid.NewGuid().ToString("N"));
    private readonly Func<string, string, string, string, Task<bool>>? _confirmOriginale = ConfirmService.Handler;
    private readonly List<AppState> _stati = new();

    public void Dispose()
    {
        ConfirmService.Handler = _confirmOriginale;
        foreach (var s in _stati) { try { s.Dispose(); } catch { } }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } }
    }

    private static Requisito Extra(string id, string[]? sottoveicoli = null, params (string V, string E)[] coppie)
    {
        var r = new Requisito { Id = id, Testo = "Testo " + id, ModificatoDa = "Test" };
        RequisitoApplicabilita.ImpostaTipo(r, TipoRequisito.Extra);
        if (sottoveicoli != null) RequisitoApplicabilita.ImpostaSottoveicoli(r, sottoveicoli);
        if (coppie.Length > 0) r.VeicoliEcuD4D = coppie.Select(c => new RequisitoVeicoloEcu { Veicolo = c.V, Componente = c.E }).ToList();
        return r;
    }

    /// <summary>Catalogo di prova: sottoveicoli, coppie, entrambi, nessuno, Standard e la forma legacy stringa dei sottoveicoli.</summary>
    private static List<Requisito> Catalogo()
    {
        var legacy = JsonSerializer.Deserialize<Requisito>(
            "{\"Id\":\"D6\",\"Testo\":\"legacy\",\"Tipo\":\"Extra\",\"SottoveicoliD4D\":\"eDalia 24, Dalia 24\"}", JsonIo.Options)!;
        return new List<Requisito>
        {
            Extra("D1", new[] { "Dalia 24" }),
            Extra("D2", null, ("eDalia 24", "BCM")),
            Extra("D3", new[] { "Dalia 24", "eDalia 24" }, ("dalia 24", "ABS")),
            Extra("D4"),
            new() { Id = "S1", Testo = "standard", ModificatoDa = "Test" },
            Extra("D5", new[] { "Dalia 245" }, ("Dalia 245", "BCMX")),
            legacy,
        };
    }

    public static IEnumerable<object?[]> Filtri() => new[]
    {
        new object?[] { null, null },
        new object?[] { "Dalia 24", null },
        new object?[] { "eDalia 24", null },
        new object?[] { "DALIA 24", null },
        new object?[] { null, "BCM" },
        new object?[] { null, "abs" },
        new object?[] { "Dalia 24", "ABS" },
        new object?[] { "eDalia 24", "ABS" },
        new object?[] { "Inesistente", null },
    };

    [Theory]
    [MemberData(nameof(Filtri))]
    public void PredicatoSql_CoincideConCorrispondeFiltro(string? veicolo, string? componente)
    {
        var root = Path.Combine(_dir, "idx");
        var store = new LocalMasterIndexStore(Path.Combine(root, "shared"), Path.Combine(root, "local"));
        var reqs = Catalogo();
        foreach (var r in reqs) MasterEntityIdentityService.GetOrCreate(r);
        store.ReconcileCatalog("requisiti", reqs, x => x.Id, x => x.Archiviata, x => x.Id + " " + x.Testo, "fp1");

        var attesi = reqs.Where(r => RequisitoApplicabilita.CorrispondeFiltro(r, veicolo, componente)).Select(r => r.Id).OrderBy(x => x).ToArray();
        var sql = store.Query<Requisito>("requisiti", null, false, 0, 100, null, veicolo, componente).Select(h => h.Item.Id).OrderBy(x => x).ToArray();
        Assert.Equal(attesi, sql);
        // Anche combinato con il filtro Tipo e con la ricerca testuale (ramo FTS/LIKE).
        var sqlD4d = store.Query<Requisito>("requisiti", "Testo", false, 0, 100, TipoRequisito.Extra, veicolo, componente).Select(h => h.Item.Id).OrderBy(x => x).ToArray();
        Assert.Equal(reqs.Where(r => RequisitoApplicabilita.ED4D(r) && r.Testo.Contains("Testo") && RequisitoApplicabilita.CorrispondeFiltro(r, veicolo, componente))
            .Select(r => r.Id).OrderBy(x => x).ToArray(), sqlD4d);
    }

    [Fact]
    public void CorrispondeFiltro_SemanticaAttesa()
    {
        var reqs = Catalogo().ToDictionary(r => r.Id);
        Assert.True(RequisitoApplicabilita.CorrispondeFiltro(reqs["D1"], "dalia 24", null));   // sottoveicolo, senza maiuscole
        Assert.True(RequisitoApplicabilita.CorrispondeFiltro(reqs["D2"], "eDalia 24", "BCM")); // coppia
        Assert.False(RequisitoApplicabilita.CorrispondeFiltro(reqs["D4"], "Dalia 24", null));  // Extra senza riferimenti
        Assert.False(RequisitoApplicabilita.CorrispondeFiltro(reqs["S1"], "Dalia 24", null));  // Standard
        Assert.True(RequisitoApplicabilita.CorrispondeFiltro(reqs["D6"], "Dalia 24", null));   // forma legacy stringa
        Assert.False(RequisitoApplicabilita.CorrispondeFiltro(reqs["D5"], "Dalia 24", "BCM")); // nessuna corrispondenza parziale
        Assert.True(RequisitoApplicabilita.CorrispondeFiltro(reqs["S1"], null, " "));         // filtri vuoti = tutto
    }

    private AppState CreaStato(List<Requisito> requisiti)
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        _stati.Add(state);
        var op = TestOperatori.Sigilla(new Operatore { Nome = "Master Filtro", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Test" });
        var ops = state.Master.Operatori.Load().ToList(); ops.Add(op); state.Master.Operatori.Save(ops);
        Assert.True(state.ImpostaOperatore("Master Filtro", "1234"));
        state.Master.Veicoli.Save(new List<Veicolo> { new() { Nome = "Dalia 24" }, new() { Nome = "eDalia 24" }, new() { Nome = "Vecchio", Archiviata = true } });
        state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM" }, new() { Nome = "ABS" } });
        state.Master.Requisiti.Save(requisiti);
        ConfirmService.Handler = (_, _, _, _) => Task.FromResult(true);
        return state;
    }

    private static string[] Visibili(RequisitiViewModel vm) => vm.ItemsAttivi.Select(r => r.Id).OrderBy(x => x).ToArray();

    [Fact]
    public void ViewModel_PercorsoPaginato_FiltraVeicoloEcu_ERimuoviFiltriLiAzzera()
    {
        var state = CreaStato(Catalogo());
        var vm = new RequisitiViewModel(state, TipoRequisito.Extra);
        Assert.True(vm.UsaPaginazione);
        Assert.Equal(new[] { "D1", "D2", "D3", "D4", "D5", "D6" }, Visibili(vm));
        Assert.False(vm.HaFiltriAttivi);

        vm.FiltroVeicolo = "Dalia 24";
        Assert.Equal(new[] { "D1", "D3", "D6" }, Visibili(vm));
        Assert.True(vm.HaFiltriAttivi);
        vm.FiltroEcu = "ABS";
        Assert.Equal(new[] { "D3" }, Visibili(vm));

        vm.ReimpostaFiltriCommand.Execute(null);
        Assert.Null(vm.FiltroVeicolo);
        Assert.Null(vm.FiltroEcu);
        Assert.False(vm.HaFiltriAttivi);
        Assert.Equal(new[] { "D1", "D2", "D3", "D4", "D5", "D6" }, Visibili(vm));
    }

    /// <summary>Espone il ricalcolo in memoria (RicalcolaItemsAttivi -> IncludiNellaVista), cioe il percorso non paginato
    /// (cataloghi legacy / fallback dell'indice), su Items NON filtrati lato SQL.</summary>
    private sealed class RequisitiVmInMemoria(AppState state) : RequisitiViewModel(state, TipoRequisito.Extra)
    {
        public string[] VisibiliInMemoria()
        {
            if (SorgentePaginata is { } s) { s.FiltroVeicoloRequisito = null; s.FiltroEcuRequisito = null; }
            Assert.True(ApplicaFiltriAggiuntivi()); // ricarica la pagina SENZA filtri SQL: Items = tutto il catalogo
            Assert.Equal(6, Items.Count(r => RequisitoApplicabilita.ED4D(r)));
            RicalcolaItemsAttivi();                 // filtro applicato solo in memoria
            return ItemsAttivi.Select(r => r.Id).OrderBy(x => x).ToArray();
        }
    }

    [Fact]
    public void ViewModel_PercorsoInMemoria_FiltraVeicoloEcu_ConLeStesseRegoleDelPercorsoSql()
    {
        var state = CreaStato(Catalogo());
        var vm = new RequisitiVmInMemoria(state);

        foreach (var (veicolo, componente) in new[] { ((string?)null, "BCM"), ("eDalia 24", "BCM"), ("eDalia 24", (string?)null), ("Dalia 24", "ABS") })
        {
            vm.FiltroVeicolo = veicolo; vm.FiltroEcu = componente;
            var sql = Visibili(vm);
            Assert.Equal(sql, vm.VisibiliInMemoria());
            Assert.NotEmpty(sql);
        }
    }

    [Fact]
    public void ViewModel_InModifica_FiltroApplicato_ENuovoAzzeraIFiltri()
    {
        var state = CreaStato(Catalogo());
        var vm = new RequisitiViewModel(state, TipoRequisito.Extra);
        vm.IniziaModificaCommand.AttendiModifica();
        Assert.True(vm.InModifica);

        vm.FiltroEcu = "BCM";
        Assert.Equal(new[] { "D2" }, Visibili(vm));
        vm.FiltroVeicolo = "eDalia 24";
        Assert.Equal(new[] { "D2" }, Visibili(vm));
        vm.FiltroEcu = null;
        Assert.Equal(new[] { "D2", "D3", "D6" }, Visibili(vm));

        // "+ Nuovo" azzera i filtri, altrimenti la riga appena creata resterebbe invisibile.
        vm.NuovoCommand.Execute(null);
        Assert.False(vm.HaFiltriAttivi);
        Assert.Null(vm.FiltroVeicolo);
    }

    [Fact]
    public void ViewModel_OpzioniFiltro_TuttiInTesta_SoloAnagraficaAttiva()
    {
        var state = CreaStato(Catalogo());
        var vm = new RequisitiViewModel(state, TipoRequisito.Extra);
        Assert.Null(vm.OpzioniFiltroVeicolo[0].Valore);
        Assert.Equal(new[] { "Dalia 24", "eDalia 24" }, vm.OpzioniFiltroVeicolo.Skip(1).Select(o => o.Valore).ToArray());
        Assert.Null(vm.OpzioniFiltroEcu[0].Valore);
        Assert.Equal(new[] { "ABS", "BCM" }, vm.OpzioniFiltroEcu.Skip(1).Select(o => o.Valore).ToArray());
        Assert.Same(vm.OpzioniFiltroVeicolo[0], vm.FiltroVeicoloOpzione);

        vm.FiltroVeicoloOpzione = vm.OpzioniFiltroVeicolo[2];
        Assert.Equal("eDalia 24", vm.FiltroVeicolo);
        vm.FiltroVeicoloOpzione = vm.OpzioniFiltroVeicolo[0];
        Assert.Null(vm.FiltroVeicolo);
    }
}
