using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Feedback 2026-11-30 (B2): creazione guidata estesa alle opzioni del catalogo UnitLogger aggiunte dall'import log
/// (AggiungiOpzioniCatalogoUdt) e ai guasti manuali fuori elenco. Usa questa = nessuna scrittura di catalogo; Annulla = nulla
/// cambia; Crea = flusso storico.</summary>
[Collection("Localization")]
public sealed class CreazioneGuidataEstesaUdtTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_GuidataUdt_" + Guid.NewGuid().ToString("N"));
    private readonly Func<string, string, string, string, Task<bool>>? _confirmOriginale = ConfirmService.Handler;

    public void Dispose()
    {
        ConfirmService.Handler = _confirmOriginale;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private TestCaseEditorViewModel CreaEditor(out AppState state, out Condizione operazione,
        Func<RichiestaCreazioneGuidata, EsitoCreazioneGuidata?> dialog, List<RichiestaCreazioneGuidata> richieste)
    {
        SeedDemoDataService.Genera(_dir);
        state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        var ops = state.Master.Operatori.Load().ToList();
        ops.Add(TestOperatori.Crea("Mario Rossi", RuoloOperatore.Master));
        state.Master.Operatori.Save(ops);
        Assert.True(state.ImpostaOperatore("Mario Rossi", "1234"));
        ConfirmService.Handler = (_, _, _, _) => Task.FromResult(true);
        var strumenti = state.Master.Strumenti.Load();
        strumenti.Single(s => s.Nome == "UnitLogger").Campi = new List<DefinizioneCampoStrumento>
        {
            new() { Nome = "Menu UnitLogger", Ambito = TipoAmbitoCampo.PerOperazione, Tipo = TipoCampoStrumento.Lista, OpzioniLista = { "Diagnosi", "Lettura errori" } },
            new() { Nome = "Submenu UnitLogger", Ambito = TipoAmbitoCampo.PerOperazione, Tipo = TipoCampoStrumento.Lista, OpzioniLista = { "Programmazione" } },
        };
        state.Master.Strumenti.Save(strumenti);
        var vm = new TestCaseEditorViewModel(state, testCaseId: null, tornaAllaLista: () => { }, navigaATest: _ => { });
        vm.CreazioneGuidataHandler = r => { richieste.Add(r); return Task.FromResult(dialog(r)); };
        vm.SceglieTemplateCommand.Execute(vm.TemplatesDisponibili[0]);
        vm.StrumentiOptions.Single(s => s.Valore == "UnitLogger").Selezionato = true;
        operazione = vm.RevisioneCorrente!.Condizioni[0];
        return vm;
    }

    private static List<string> OpzioniMenu(AppState state) =>
        state.Master.Strumenti.Load().Single(s => s.Nome == "UnitLogger").Campi.Single(c => c.Nome == "Menu UnitLogger").OpzioniLista.ToList();

}

[Collection("Localization")]
public sealed class CreazioneGuidataEstesaDtcTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_GuidataDtc_" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private TestCaseEditorViewModel CreaEditor(Func<RichiestaCreazioneGuidata, EsitoCreazioneGuidata?> dialog, List<RichiestaCreazioneGuidata> richieste)
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        var master = TestOperatori.Sigilla(new Operatore { Nome = "Master Prova", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234") });
        state.Master.Operatori.Save(new List<Operatore> { master });
        Assert.True(state.ImpostaOperatore(master.Nome, "1234"));
        var req = new Requisito { Id = "D1", Testo = "t", Guasto = new List<DtcRequisito> { new() { Codice = "P0100-87", Componente = "ECM" } } };
        RequisitoApplicabilita.ImpostaTipo(req, TipoRequisito.Extra);
        state.Master.Requisiti.Save(new List<Requisito> { req });
        state.Master.Strumenti.Save(new List<StrumentoDiagnostico> { new() { Nome = "Guasto Injection" } });
        var tc = new TestCase { Id = "T-1", Componente = new EcuSelection(new[] { "ECM" }), Veicolo = "V", Veicoli = { "V" }, Funzionalita = { "F1" } };
        tc.RequisitoId.Add("D1");
        tc.StrumentiUsati.Add("Guasto Injection");
        tc.Esecuzioni.Add(new Esecuzione { Iterazione = 1, Data = DateTime.Now, Esito = Esito.DaEseguire, Matricola = "x" });
        state.TestCases.Save(tc, true);
        var vm = new TestCaseEditorViewModel(state, "T-1", () => { }, _ => { });
        vm.CreazioneGuidataHandler = r => { richieste.Add(r); return Task.FromResult(dialog(r)); };
        vm.DtcInsEcu = "ECM";
        return vm;
    }

    private static List<Condizione> OpsDtc(TestCaseEditorViewModel vm) => vm.RevisioneCorrente!.Condizioni.Where(c => c.RiguardaDtc).ToList();

    [Fact]
    public async Task UsaQuesta_AggiungeIlDtcDellElencoConIlSuoRequisito()
    {
        var richieste = new List<RichiestaCreazioneGuidata>();
        var vm = CreaEditor(r => EsitoCreazioneGuidata.Usa(r.Simili[0].Nome), richieste);
        vm.DtcInsCodiceManuale = "P010087";

        await vm.AggiungiDtcCommand.ExecuteAsync(null);

        var r = Assert.Single(richieste);
        Assert.Equal(TipoVoceCatalogo.Guasto, r.Tipo);
        Assert.True(Assert.Single(r.Simili).DuplicatoCerto);
        Assert.Null(vm.DtcInsErrore);
        var ops = OpsDtc(vm);
        Assert.Equal(2, ops.Count);
        Assert.All(ops, o => { Assert.Equal("P0100-87", o.Guasto); Assert.Equal("D1", o.DtcRequisitoId); });
    }

    [Fact]
    public async Task Annulla_NessunaOperazioneAggiunta()
    {
        var richieste = new List<RichiestaCreazioneGuidata>();
        var vm = CreaEditor(_ => EsitoCreazioneGuidata.Annullato, richieste);
        vm.DtcInsCodiceManuale = "P010087";

        await vm.AggiungiDtcCommand.ExecuteAsync(null);

        Assert.Single(richieste);
        Assert.Empty(OpsDtc(vm));
        Assert.Equal("P010087", vm.DtcInsCodiceManuale); // il testo resta per correggerlo
    }

    [Fact]
    public async Task Crea_AggiuntaManualeStorica()
    {
        var richieste = new List<RichiestaCreazioneGuidata>();
        var vm = CreaEditor(_ => EsitoCreazioneGuidata.CreaNuova, richieste);
        vm.DtcInsCodiceManuale = "P010087";

        await vm.AggiungiDtcCommand.ExecuteAsync(null);

        Assert.Single(richieste);
        Assert.All(OpsDtc(vm), o => { Assert.Equal("P010087", o.Guasto); Assert.Null(o.DtcRequisitoId); });
        Assert.Equal(2, OpsDtc(vm).Count);
    }

    [Fact]
    public async Task SenzaSimili_NessunDialog()
    {
        var richieste = new List<RichiestaCreazioneGuidata>();
        var vm = CreaEditor(_ => EsitoCreazioneGuidata.Annullato, richieste);
        vm.DtcInsCodiceManuale = "U3000";

        await vm.AggiungiDtcCommand.ExecuteAsync(null);

        Assert.Empty(richieste);
        Assert.Equal(2, OpsDtc(vm).Count);
    }
}
