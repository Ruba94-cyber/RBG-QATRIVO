using System.Diagnostics;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Feedback 2026-11-27 §4: servizio di somiglianza delle voci di catalogo.</summary>
public sealed class SomiglianzaVociCatalogoTests
{
    [Fact]
    public void Normalizzazione_SpaziMaiuscole_DuplicatoCerto()
    {
        var r = SomiglianzaVociCatalogoService.TrovaSimili("defensive 110", new[] { "DEFENSIVE110", "Dalia MY24" });
        var v = Assert.Single(r);
        Assert.Equal("DEFENSIVE110", v.Nome);
        Assert.True(v.DuplicatoCerto);
    }

    [Fact]
    public void Normalizzazione_AccentiEPunteggiatura_DuplicatoCerto()
    {
        Assert.Equal(SomiglianzaVociCatalogoService.Normalizza("Funzionalità-Diagnosi, Cómponente"), SomiglianzaVociCatalogoService.Normalizza("funzionalita diagnosi componente"));
        var r = SomiglianzaVociCatalogoService.TrovaSimili("Sicurezza attiva", new[] { "Sicurézza-Attiva" });
        Assert.True(Assert.Single(r).DuplicatoCerto);
    }

    [Theory]
    [InlineData("defensiv 110", "Defensive 110")]
    [InlineData("Lettura errrori", "Lettura errori")]
    [InlineData("Programazione centralina", "Programmazione centralina")]
    public void Refusi_SonoSuggeriti_NonComeDuplicatoCerto(string query, string voce)
    {
        var v = Assert.Single(SomiglianzaVociCatalogoService.TrovaSimili(query, new[] { voce }));
        Assert.False(v.DuplicatoCerto);
    }

    [Fact]
    public void ContenimentoParola_Suggerito()
    {
        Assert.Contains(SomiglianzaVociCatalogoService.TrovaSimili("Defensive", new[] { "Defensive 110 MY24" }), v => v.Nome == "Defensive 110 MY24");
        Assert.Contains(SomiglianzaVociCatalogoService.TrovaSimili("frenata emergenza", new[] { "Test frenata di emergenza" }), v => v.Nome == "Test frenata di emergenza");
    }

    [Theory]
    [InlineData("ABS", "ABC")]
    [InlineData("BCM1", "BCM2")]
    [InlineData("Dalia MY23", "Dalia MY24")]
    [InlineData("Diagnosi CAN", "Diagnosi LIN")]
    [InlineData("Motore", "Cambio automatico")]
    public void NessunFalsoPositivoEvidente(string query, string voce) =>
        Assert.Empty(SomiglianzaVociCatalogoService.TrovaSimili(query, new[] { voce }));

    [Fact]
    public void Massimo5_OrdinatiPerPunteggio()
    {
        var voci = Enumerable.Range(0, 20).Select(i => $"Defensive {i:00} variante").Append("DEFENSIVE").ToList();
        var r = SomiglianzaVociCatalogoService.TrovaSimili("defensive", voci);
        Assert.Equal(5, r.Count);
        Assert.Equal("DEFENSIVE", r[0].Nome);
        Assert.True(r.Zip(r.Skip(1)).All(p => p.First.Punteggio >= p.Second.Punteggio));
    }

    [Fact]
    public void CatalogoGrande_TempoInterattivo()
    {
        var voci = Enumerable.Range(0, 20000).Select(i => $"Funzionalita {i} modulo {(char)('A' + i % 26)}").ToList();
        SomiglianzaVociCatalogoService.TrovaSimili("funzionalita 1234 modulo", voci); // warm-up
        var sw = Stopwatch.StartNew();
        var r = SomiglianzaVociCatalogoService.TrovaSimili("Funzionalità 12345 modulo X", voci);
        sw.Stop();
        Assert.True(r.Count <= 5);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Ricerca su 20000 voci: {sw.ElapsedMilliseconds} ms");
    }
}

/// <summary>Feedback 2026-11-27 §4: flusso VM della creazione guidata con dialog iniettato.</summary>
[Collection("Localization")]
public sealed class CreazioneGuidataEditorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_CreazioneGuidata_" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    /// <summary>Impronta di tutti i file della cartella condivisa (cataloghi, journal Phase D...): "verificato su file".</summary>
    private SortedDictionary<string, string> FotografiaFile() => new(
        Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(_dir, f), f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(LeggiCondiviso(f))), StringComparer.OrdinalIgnoreCase),
        StringComparer.OrdinalIgnoreCase);

    private static byte[] LeggiCondiviso(string f)
    {
        using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private AppState CreaStato()
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        state.Master.Operatori.Save(new List<Operatore> { TestOperatori.Sigilla(new() { Nome = "Op", Ruolo = RuoloOperatore.Standard, PinHash = PinService.Hash("1234") }) });
        Assert.True(state.ImpostaOperatore("Op", "1234"));
        return state;
    }

    private static TestCaseEditorViewModel NuovoVm(AppState state, Func<RichiestaCreazioneGuidata, EsitoCreazioneGuidata?> dialog, List<RichiestaCreazioneGuidata>? richieste = null)
    {
        var vm = new TestCaseEditorViewModel(state, testCaseId: null, tornaAllaLista: () => { }, navigaATest: _ => { });
        vm.CreazioneGuidataHandler = r => { richieste?.Add(r); return Task.FromResult(dialog(r)); };
        return vm;
    }

    [Fact]
    public async Task UsaQuesta_SelezionaLEsistente_SenzaCreare()
    {
        var state = CreaStato();
        state.Master.Veicoli.Save(new List<Veicolo> { new() { Nome = "DEFENSIVE110" } });
        var prima = FotografiaFile();
        var richieste = new List<RichiestaCreazioneGuidata>();
        var vm = NuovoVm(state, r => EsitoCreazioneGuidata.Usa(r.Simili[0].Nome), richieste);

        vm.NuovoVeicoloNome = "defensive 110";
        await vm.AggiungiVeicoloRapidoCommand.ExecuteAsync(null);

        var r = Assert.Single(richieste);
        Assert.True(Assert.Single(r.Simili).DuplicatoCerto);
        Assert.Equal(prima, FotografiaFile());
        Assert.Single(state.Master.Veicoli.Load());
        Assert.Contains("DEFENSIVE110", vm.TestCase.Veicoli);
        Assert.Equal("", vm.NuovoVeicoloNome);
    }

    [Fact]
    public async Task Annulla_NonScriveNulla_VerificatoSuFile()
    {
        var state = CreaStato();
        state.Master.Funzionalita.Save(new List<Funzionalita> { new() { Nome = "Diagnosi CAN" } });
        var prima = FotografiaFile();
        var vm = NuovoVm(state, _ => EsitoCreazioneGuidata.Annullato);

        vm.NuovaFunzionalitaCatalogoNome = "Diagnosi CAN bus";
        await vm.AggiungiFunzionalitaRapidaCommand.ExecuteAsync(null);
        vm.NuovaFunzionalitaCatalogoNome = "Altra funz";
        vm.CreazioneGuidataHandler = _ => Task.FromResult<EsitoCreazioneGuidata?>(null); // chiusura con X
        await vm.AggiungiFunzionalitaRapidaCommand.ExecuteAsync(null);

        Assert.Equal(prima, FotografiaFile());
        Assert.Empty(vm.TestCase.Funzionalita);
    }

    [Fact]
    public async Task CreaComunque_Funzionalita_ConEcuDelTest_EAudit()
    {
        var state = CreaStato();
        state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM" } });
        var richieste = new List<RichiestaCreazioneGuidata>();
        var vm = NuovoVm(state, r =>
        {
            var g = r.Gruppo(TestCaseEditorViewModel.GruppoEcu)!;
            Assert.True(g.Obbligatorio);
            Assert.Contains(g.Opzioni, o => o.Valore == "BCM" && o.Selezionata && o.DaContesto);
            Assert.True(r.Confermabile);
            return EsitoCreazioneGuidata.CreaNuova;
        }, richieste);
        vm.AggiungiEcuCommand.Execute("BCM");

        vm.NuovaFunzionalitaCatalogoNome = "Funz-Nuova";
        await vm.AggiungiFunzionalitaRapidaCommand.ExecuteAsync(null);

        var f = Assert.Single(state.Master.Funzionalita.Load(), x => x.Nome == "Funz-Nuova");
        Assert.False(f.TutteLeEcu);
        Assert.Equal(new[] { "BCM" }, f.EcuAssociate);
        Assert.Equal("Op", f.CreatoDa);
        var audit = Assert.Single(f.Changelog);
        Assert.Equal("Op", audit.Operatore);
        Assert.Contains("creata da test", audit.ValoreNuovo);
        Assert.Contains("BCM", audit.ValoreNuovo);
        Assert.Contains("Funz-Nuova", (IEnumerable<string>)vm.TestCase.Funzionalita);
    }

    [Fact]
    public void Funzionalita_SenzaEcuObbligatoria_NonConfermabile()
    {
        var g = new GruppoAssociazioni("Componente", "Componente", RegolaAssociazioni.AlmenoUna, new List<OpzioneAssociazione>
        {
            new() { Valore = GruppoAssociazioni.ValoreTutteLeEcu, Esclusiva = true },
            new() { Valore = "BCM", Selezionata = true },
        });
        var r = new RichiestaCreazioneGuidata { Gruppi = new[] { g } };
        Assert.True(r.Confermabile);
        g.Opzioni[0].Selezionata = true; // "Tutti i componenti" esclude le singole
        Assert.False(g.Opzioni[1].Selezionata);
        g.Opzioni[0].Selezionata = false;
        Assert.False(r.Confermabile);
    }

    [Fact]
    public async Task Veicolo_GammaObbligatoria_SenzaGammaNonCrea()
    {
        var state = CreaStato();
        state.Master.Gamma.Save(new List<Gamma> { new() { Nome = "LCV Diesel" }, new() { Nome = "HCV BEV" } });
        var prima = FotografiaFile();
        // Il dialog reale tiene "Crea" disabilitato; un esito CreaNuova senza le obbligatorie non deve comunque scrivere.
        var vm = NuovoVm(state, r => { Assert.False(r.Confermabile); return EsitoCreazioneGuidata.CreaNuova; });

        vm.NuovoVeicoloNome = "Dalia MY26";
        await vm.AggiungiVeicoloRapidoCommand.ExecuteAsync(null);

        Assert.Equal(prima, FotografiaFile());
        Assert.DoesNotContain(state.Master.Veicoli.Load(), v => v.Nome == "Dalia MY26");
    }

    [Fact]
    public async Task Veicolo_CreaConGammaScelta()
    {
        var state = CreaStato();
        state.Master.Gamma.Save(new List<Gamma> { new() { Nome = "LCV Diesel" }, new() { Nome = "HCV BEV" } });
        var vm = NuovoVm(state, r =>
        {
            var g = r.Gruppo(TestCaseEditorViewModel.GruppoGamma)!;
            Assert.Equal(RegolaAssociazioni.EsattamenteUna, g.Regola);
            g.Opzioni.Single(o => o.Valore == "HCV BEV").Selezionata = true;
            return EsitoCreazioneGuidata.CreaNuova;
        });

        vm.NuovoVeicoloNome = "Alpha MY26";
        await vm.AggiungiVeicoloRapidoCommand.ExecuteAsync(null);

        var v = Assert.Single(state.Master.Veicoli.Load(), x => x.Nome == "Alpha MY26");
        Assert.Equal("HCV BEV", v.GammaNome);
        Assert.Contains("Alpha MY26", vm.TestCase.Veicoli);
    }

    [Fact]
    public async Task Componente_CreaConVeicoliDelTestPrecompilati()
    {
        var state = CreaStato();
        state.Master.Veicoli.Save(new List<Veicolo> { new() { Nome = "Dalia" } });
        var vm = NuovoVm(state, _ => EsitoCreazioneGuidata.CreaNuova);
        vm.VeicoloSelezionato = "Dalia";

        vm.NuovoEcuNome = "EBS9";
        await vm.AggiungiEcuRapidoCommand.ExecuteAsync(null);

        var e = Assert.Single(state.Master.Componente.Load(), x => x.Nome == "EBS9");
        Assert.Equal(new[] { "Dalia" }, e.VeicoliAssociati);
        Assert.Contains("EBS9", (IEnumerable<string>)vm.TestCase.Componente);
    }

    [Fact]
    public async Task FallimentoScrittura_NessunaVoceParziale_CatalogoInvariato()
    {
        var state = CreaStato();
        state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM" } });
        var prima = FotografiaFile();
        var vm = NuovoVm(state, _ => EsitoCreazioneGuidata.CreaNuova);
        vm.NuovoEcuNome = "Componente-Guasto";

        // Guasto iniettato durante la scrittura del catalogo (stesso seam dei test di salvataggio atomico Phase D).
        var root = state.Paths.Root;
        PhaseDMasterRepositoryEngine<Componente>.FaultInjectionPerUid = (r, _) =>
        {
            if (string.Equals(r, root, StringComparison.OrdinalIgnoreCase)) throw new IOException("guasto iniettato");
        };
        try { await vm.AggiungiEcuRapidoCommand.ExecuteAsync(null); }
        finally { PhaseDMasterRepositoryEngine<Componente>.FaultInjectionPerUid = null; }
        Assert.Contains(vm.Avvisi, a => a.Contains("guasto iniettato"));

        Assert.Equal(prima, FotografiaFile());
        Assert.DoesNotContain(state.Master.Componente.Load(), e => e.Nome == "Componente-Guasto");
        Assert.DoesNotContain("Componente-Guasto", (IEnumerable<string>)vm.TestCase.Componente);
        Assert.Equal("Componente-Guasto", vm.NuovoEcuNome); // il testo resta per riprovare
    }

    [Fact]
    public async Task SenzaDialog_FlussoStoricoInvariato()
    {
        var state = CreaStato();
        var vm = new TestCaseEditorViewModel(state, testCaseId: null, tornaAllaLista: () => { }, navigaATest: _ => { });
        vm.NuovoVeicoloNome = "Veicolo-Storico";
        await vm.AggiungiVeicoloRapidoCommand.ExecuteAsync(null);
        Assert.Contains(state.Master.Veicoli.Load(), v => v.Nome == "Veicolo-Storico");
    }

    [Fact]
    public async Task NomeGiaACatalogo_NessunDialog_RiusoStorico()
    {
        var state = CreaStato();
        state.Master.Veicoli.Save(new List<Veicolo> { new() { Nome = "Dalia" } });
        var richieste = new List<RichiestaCreazioneGuidata>();
        var vm = NuovoVm(state, _ => EsitoCreazioneGuidata.Annullato, richieste);
        vm.NuovoVeicoloNome = "dalia";
        await vm.AggiungiVeicoloRapidoCommand.ExecuteAsync(null);
        Assert.Empty(richieste);
        Assert.Single(state.Master.Veicoli.Load());
    }
}
