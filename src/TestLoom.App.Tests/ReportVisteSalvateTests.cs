using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>
/// Viste salvate della Matrice Report (feedback 2026-11-27, punto 1): personali in AppConfig.VisteSalvate["report-matrice"],
/// del team in <c>_ditm/ui/viste-report-condivise.json</c> (<see cref="VisteReportCondiviseService"/>). Copre round-trip dopo
/// riavvio, lettura da un secondo PC sulla stessa cartella, permessi autore/Master verificati dal servizio, concorrenza senza
/// perdite, file condiviso assente/corrotto/sola lettura, applicazione parziale e fallback della vista predefinita eliminata.
/// </summary>
public sealed class ReportVisteSalvateTests : IDisposable
{
    private const string NomeMaster = "Master Prova";
    private const string NomeStandard = "Operatore Prova";
    private const string NomeCollega = "Collega Prova";
    private const string NomeViewer = "Viewer Prova";
    private const string Pin = "1234";

    private readonly string _radice = Path.Combine(Path.GetTempPath(), "TestLoom_VisteReport_" + Guid.NewGuid().ToString("N"));
    private readonly List<AppState> _sessioni = new();

    private string Cartella => Path.Combine(_radice, "condiviso");
    private string PercorsoTeam => Path.Combine(Cartella, "_ditm", "ui", "viste-report-condivise.json");

    public ReportVisteSalvateTests() => CreaWorkspace();

    public void Dispose()
    {
        VisteReportCondiviseService.DentroIlLockTestHook = null;
        foreach (var s in _sessioni) { try { s.Dispose(); } catch { } }
        try { if (File.Exists(PercorsoTeam)) File.SetAttributes(PercorsoTeam, FileAttributes.Normal); } catch { }
        try { Directory.Delete(_radice, recursive: true); } catch { }
    }

    private AppState NuovaSessione(string pc)
    {
        var s = new AppState(new AppConfigService(Path.Combine(_radice, "pc-" + pc, "config.json")), runBackgroundMaintenance: false);
        _sessioni.Add(s);
        return s;
    }

    private void CreaWorkspace()
    {
        Directory.CreateDirectory(Cartella);
        var primo = NuovaSessione("seed");
        primo.InizializzaCartella(Cartella);
        primo.Master.Operatori.Save(new List<Operatore>
        {
            TestOperatori.Sigilla(new Operatore { Nome = NomeMaster, Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash(Pin) }),
            TestOperatori.Sigilla(new Operatore { Nome = NomeStandard, Ruolo = RuoloOperatore.Standard, PinHash = PinService.Hash(Pin) }),
            TestOperatori.Sigilla(new Operatore { Nome = NomeCollega, Ruolo = RuoloOperatore.Standard, PinHash = PinService.Hash(Pin) }),
            TestOperatori.Sigilla(new Operatore { Nome = NomeViewer, Ruolo = RuoloOperatore.Viewer, PinHash = PinService.Hash(Pin) }),
        });
        primo.Master.Veicoli.Save(new List<Veicolo> { new() { Nome = "Dalia A", GammaNome = "LCV" }, new() { Nome = "Dalia B", GammaNome = "LCV" } });
        primo.Master.Componente.Save(new List<Componente>
        {
            new() { Nome = "BCM", VeicoliAssociati = ["Dalia A", "Dalia B"] },
            new() { Nome = "EDC", VeicoliAssociati = ["Dalia A"] },
        });
        primo.Master.Funzionalita.Save(new List<Funzionalita> { new() { Nome = "Lettura guasto", Categorie = ["Diagnostica"] } });
        SalvaTest(primo, "T-A", "BCM", "Dalia A", Esito.Conforme);
        SalvaTest(primo, "T-B", "BCM", "Dalia B", Esito.NonConforme);
        SalvaTest(primo, "T-C", "EDC", "Dalia A", Esito.DaEseguire);
        primo.Dispose();
        _sessioni.Remove(primo);
    }

    private static void SalvaTest(AppState state, string id, string componente, string veicolo, Esito esito)
    {
        var tc = new TestCase { Id = id, Componente = new EcuSelection([componente]), Veicoli = [veicolo], Funzionalita = ["Lettura guasto"] };
        tc.Esecuzioni.Add(new Esecuzione
        {
            Data = new DateTime(2026, 1, 1).AddDays(id.Length),
            Condizioni = [new Condizione { Funzionalita = "Lettura guasto", Esito = esito, Componente = new EcuSelection([componente]) }],
        });
        state.TestCases.Save(tc, isNew: true);
    }

    private AppState Accedi(string nome, string pc)
    {
        var s = NuovaSessione(pc);
        s.InizializzaCartella(Cartella);
        Assert.True(s.ImpostaOperatore(nome, Pin));
        return s;
    }

    /// <summary>Il catalogo reale usa «Programming»: la preselezione riconosceva solo «Programmazione» e toglieva quelle voci da matrice ed
    /// export. Inoltre chi azzera i filtri li ritrova azzerati alla riapertura.</summary>
    [Fact]
    public void PreselezioneCategorie_RiconosceProgramming_EAzzerarlaRestaAzzerata()
    {
        var s = Accedi(NomeMaster, "A");
        var lettura = s.Master.Funzionalita.Load().Single();
        lettura.Categorie = ["Diag. Base"];
        s.Master.Funzionalita.Save(new List<Funzionalita>
        {
            lettura, new() { Nome = "Attuatori", Categorie = ["Diag. Avanzata"] },
            new() { Nome = "Sostituzione componente", Categorie = ["Programming"] }, new() { Nome = "Avvio", Categorie = ["UnitLogger Base App"] },
        });
        foreach (var funzione in new[] { "Attuatori", "Sostituzione componente", "Avvio" })
        {
            var tc = new TestCase { Id = "T-" + funzione, Componente = new EcuSelection(["BCM"]), Veicoli = ["Dalia A"], Funzionalita = [funzione] };
            tc.Esecuzioni.Add(new Esecuzione { Data = new DateTime(2026, 1, 2), Condizioni = [new Condizione { Funzionalita = funzione, Esito = Esito.Conforme, Componente = new EcuSelection(["BCM"]) }] });
            s.TestCases.Save(tc, isNew: true);
        }
        static List<string> Scelte(ReportViewModel vm) =>
            vm.FiltriMatrice.Single(f => f.Dimensione.Id == DimensioniMatrice.CategoriaFunzionalita).Filtro.Selezionati.Order().ToList();
        using (var vm = new ReportViewModel(s, aggiornaInBackground: false))
        {
            Assert.Equal(new[] { "Diag. Avanzata", "Diag. Base", "Programming" }, Scelte(vm));
            vm.ReimpostaFiltriCommand.Execute(null);
            Assert.Empty(Scelte(vm));
        }
        using (var vm = new ReportViewModel(s, aggiornaInBackground: false))
        {
            Assert.Empty(Scelte(vm));
            vm.FiltriMatrice.Single(f => f.Dimensione.Id == DimensioniMatrice.CategoriaFunzionalita).Filtro.Opzioni.First(o => o.Valore == "Programming").Selezionato = true;
        }
        using (var vm = new ReportViewModel(s, aggiornaInBackground: false)) Assert.Equal(new[] { "Programming" }, Scelte(vm));
    }

    /// <summary>Filtro veicolo della pagina: un Test su due veicoli e una decisione manuale su un altro veicolo non portano dentro righe estranee.</summary>
    [Fact]
    public void FiltroVeicolo_TestSuDueVeicoliEDecisioneManuale_SoloIlVeicoloScelto()
    {
        var s = Accedi(NomeMaster, "A");
        var tc = new TestCase { Id = "T-AB", Componente = new EcuSelection(["BCM"]), Veicoli = ["Dalia A", "Dalia B"], Funzionalita = ["Lettura guasto"] };
        tc.Esecuzioni.Add(new Esecuzione { Data = new DateTime(2026, 2, 1), Condizioni = [new Condizione { Funzionalita = "Lettura guasto", Esito = Esito.Conforme, Componente = new EcuSelection(["BCM"]) }] });
        s.TestCases.Save(tc, isNew: true);
        s.Master.StatiFunzionalitaEcuVeicolo.Save(new List<StatoFunzionalitaEcuVeicolo>
        {
            new() { Funzionalita = "Lettura guasto", Componente = "BCM", Veicolo = "Dalia B", Esito = Esito.NonConforme, Operatore = NomeMaster, DataDecisione = new DateTime(2026, 3, 1) },
        });
        using var vm = new ReportViewModel(s, aggiornaInBackground: false);
        vm.AsseXMatrice = Dim(vm, DimensioniMatrice.Sottoveicolo);
        vm.AsseYMatrice = Dim(vm, DimensioniMatrice.Componente);
        vm.ReimpostaFiltriCommand.Execute(null);
        Assert.Equal(new[] { "Dalia A", "Dalia B" }, vm.ValoriOrdinabili(righe: false).Order());
        vm.FiltroVeicolo = "Dalia A";
        Assert.Equal(new[] { "Dalia A" }, vm.ValoriOrdinabili(righe: false));
        vm.FiltroVeicolo = null;
        Assert.Equal(new[] { "Dalia A", "Dalia B" }, vm.ValoriOrdinabili(righe: false).Order());
    }

    [Fact]
    public void ElenchiAnomalie_ConFiltro_SoloPertinenti_SenzaFiltro_Tutte()
    {
        var a = new TestCase { Id = "T-A", Veicoli = ["Dalia A"], Componente = new EcuSelection(["BCM"]) };
        var b = new TestCase { Id = "T-B", Veicoli = ["Dalia B"], Componente = new EcuSelection(["BCM"]) };
        var nc = new List<NonConformita>
        {
            new() { Id = "NC-A", TestCaseId = "T-A", TestUid = a.Uid },
            new() { Id = "NC-B", TestCaseId = "T-B", TestUid = b.Uid },
            new() { Id = "NC-PROVA-A", TestCaseId = "T-B", ProveCollegate = [new RiferimentoProva { TestId = "T-A" }] },
            new() { Id = "NC-LIBERA-B", VeicoliSegnalati = ["Dalia B"] },
            new() { Id = "NC-SENZA-AMBITO" },
        };
        var filtro = new ReportFilter();
        Assert.Equal(5, ReportService.NonConformitaPertinenti(nc, filtro, [a, b], [a, b]).Count);
        filtro.Veicoli.Add("Dalia A");
        Assert.Equal(new[] { "NC-A", "NC-PROVA-A", "NC-SENZA-AMBITO" },
            ReportService.NonConformitaPertinenti(nc, filtro, [a, b], [a]).Select(n => n.Id));
    }

    private static DimensioneMatriceOpzione Dim(ReportViewModel vm, string id) => vm.OpzioniDimensioniMatrice.First(d => d.Id == id);

    private static VoceVistaReport Voce(ReportViewModel vm, string nome, bool team) =>
        vm.VisteReport.Single(v => v.Nome == nome && v.DelTeam == team);

    /// <summary>Stato non predefinito su tutte le famiglie di contenuto: filtri, assi multi-campo, ordine, visualizzazione, layout.</summary>
    private static void ConfiguraStatoRicco(ReportViewModel vm)
    {
        vm.FiltroEcu = "BCM";
        vm.DataDaTesto = "01/01/2026";
        vm.AsseXMatrice = Dim(vm, DimensioniMatrice.Sottoveicolo);
        vm.AggiungiCampoMatrice(righe: false);
        vm.CampiXMatrice[1].Dimensione = Dim(vm, DimensioniMatrice.Componente);
        vm.AsseYMatrice = Dim(vm, DimensioniMatrice.Esito);
        vm.IndiceModalitaMatrice = 1; // Stato
        vm.NascondiDaEseguireMatrice = true;
        vm.FiltroStatiMatrice.Opzioni.First(o => o.Valore == nameof(StatoCellaMatrice.NonConforme)).Selezionato = true;
        vm.FiltriMatrice.First(f => f.Dimensione.Id == DimensioniMatrice.Funzionalita).Filtro.Opzioni.First().Selezionato = true;
        vm.OperatoreFiltroTempoOperazione = 1;
        vm.ImpostaOrdineAsse(righe: false, new[] { "Dalia B", "Dalia A" });
        vm.ImpostaDimensioniMatrice(larghezzaColonna: 150, altezzaRiga: 40);
        vm.ImpostaLarghezzaColonnaMatrice("Dalia B", 222);
    }

    private static void Sporca(ReportViewModel vm)
    {
        vm.ReimpostaFiltriCommand.Execute(null);
        vm.AsseXMatrice = Dim(vm, DimensioniMatrice.Template);
        vm.IndiceModalitaMatrice = 2;
        vm.NascondiDaEseguireMatrice = false;
        vm.ImpostaDimensioniMatrice(larghezzaColonna: 300);
    }

    private static Dictionary<string, string?> SenzaVersione(Dictionary<string, string?> v) =>
        v.Where(kv => kv.Key != "Versione").ToDictionary(kv => kv.Key, kv => kv.Value);

    // ------------------------------------------------------------ viste personali

    [Fact]
    public void VistaPersonale_RiapertaDopoRiavvio_RipristinaStatoIdentico()
    {
        var sessione = Accedi(NomeStandard, "A");
        var vm = new ReportViewModel(sessione);
        ConfiguraStatoRicco(vm);
        var attesa = SenzaVersione(vm.CatturaVistaReport());
        var righeAttese = vm.RigheMatrice.Select(r => r.Riga).ToList();
        var colonneAttese = vm.ColonneMatrice.ToList();
        Assert.NotEmpty(righeAttese);
        vm.SalvaVistaReportPersonale("Mia vista");
        Sporca(vm);
        Assert.NotEqual(attesa, SenzaVersione(vm.CatturaVistaReport()));
        sessione.Dispose();

        // Riavvio: nuova sessione, ultima selezione = stato "sporco"; la vista si ritrova e si riapplica identica.
        var riavvio = new ReportViewModel(Accedi(NomeStandard, "A"));
        var voce = Voce(riavvio, "Mia vista", team: false);
        riavvio.VistaReportSelezionata = voce;

        Assert.Equal(attesa, SenzaVersione(riavvio.CatturaVistaReport()));
        Assert.Null(riavvio.AvvisoVistaReport);
        Assert.Equal(new[] { DimensioniMatrice.Sottoveicolo, DimensioniMatrice.Componente }, riavvio.CampiXMatrice.Select(c => c.Dimensione.Id));
        Assert.Equal(ModalitaCellaMatrice.Stato, riavvio.ModalitaMatrice);
        Assert.Equal(150, riavvio.LarghezzaCellaMatrice);
        Assert.Equal(222, riavvio.LarghezzaPerColonnaMatrice("Dalia B"));
        Assert.Equal("BCM", riavvio.FiltroEcu);
        Assert.Equal(righeAttese, riavvio.RigheMatrice.Select(r => r.Riga));
        Assert.Equal(colonneAttese, riavvio.ColonneMatrice);
    }

    [Fact]
    public void VistaPersonale_CinqueCampiPerAsse_RiapertaIntera()
    {
        // Feedback 2026-11-30: nessun limite di campi per asse anche nelle viste salvate (prima troncate a tre).
        var vm = new ReportViewModel(Accedi(NomeStandard, "A"));
        while (vm.CampiXMatrice.Count < 5) vm.AggiungiCampoMatrice(righe: false);
        while (vm.CampiYMatrice.Count < 5) vm.AggiungiCampoMatrice(righe: true);
        var campiX = vm.CampiXMatrice.Select(c => c.Dimensione.Id).ToList();
        var campiY = vm.CampiYMatrice.Select(c => c.Dimensione.Id).ToList();
        vm.SalvaVistaReportPersonale("Cinque campi");
        while (vm.CampiXMatrice.Count > 1) vm.RimuoviCampoMatrice(vm.CampiXMatrice[^1]);
        while (vm.CampiYMatrice.Count > 1) vm.RimuoviCampoMatrice(vm.CampiYMatrice[^1]);

        Assert.Empty(vm.ApplicaVistaReport(Voce(vm, "Cinque campi", team: false)));

        Assert.Equal(campiX, vm.CampiXMatrice.Select(c => c.Dimensione.Id));
        Assert.Equal(campiY, vm.CampiYMatrice.Select(c => c.Dimensione.Id));
        Assert.Null(vm.AvvisoVistaReport);
    }

    [Fact]
    public void VistaPersonale_ConfigPrecedenteSenzaVisteReport_SiLeggeSenzaModifiche()
    {
        // config.json di una versione precedente: VisteSalvate di altre pagine, nessuna chiave report-matrice.
        var configDir = Path.Combine(_radice, "pc-legacy");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "config.json"), JsonSerializer.Serialize(new
        {
            CartellaCondivisa = Cartella,
            VisteSalvate = new Dictionary<string, object> { ["test-list"] = new[] { new { Nome = "Vecchia", Valori = new Dictionary<string, string?> { ["Componente"] = "BCM" } } } },
        }));
        var s = new AppState(new AppConfigService(Path.Combine(configDir, "config.json")), runBackgroundMaintenance: false);
        _sessioni.Add(s);
        s.InizializzaCartella(Cartella);
        Assert.True(s.ImpostaOperatore(NomeStandard, Pin));

        var vm = new ReportViewModel(s);

        Assert.Empty(vm.VisteReport);
        Assert.Equal("Vecchia", s.Config.VisteSalvate["test-list"].Single().Nome);
        vm.SalvaVistaReportPersonale("Nuova");
        Assert.Single(s.Config.VisteSalvate[ReportViewModel.ChiaveVisteSalvateReport]);
        Assert.Single(s.Config.VisteSalvate["test-list"]);
    }

    // ------------------------------------------------------------ viste del team

    [Fact]
    public void Pubblica_SecondoPc_VedeLaVistaNelleVisteDelTeam()
    {
        var pcA = new ReportViewModel(Accedi(NomeStandard, "A"));
        ConfiguraStatoRicco(pcA);
        pcA.SalvaVistaReportPersonale("Copertura BCM");
        var attesa = SenzaVersione(pcA.CatturaVistaReport());
        var pubblicata = pcA.PubblicaVistaNelTeam("Copertura BCM team");
        Assert.NotNull(pubblicata);
        // Copia, non spostamento: la personale resta.
        Assert.Single(pcA.VisteReport, v => !v.DelTeam && v.Nome == "Copertura BCM");

        var pcB = new ReportViewModel(Accedi(NomeCollega, "B"));
        var voce = Voce(pcB, "Copertura BCM team", team: true);
        Assert.Equal(NomeStandard, voce.Condivisa!.Autore);
        Assert.True(voce.Condivisa.CreataIl > DateTime.UtcNow.AddMinutes(-5));
        Assert.Equal(voce.Condivisa.CreataIl, voce.Condivisa.ModificataIl);

        pcB.VistaReportSelezionata = voce;
        Assert.Equal(attesa, SenzaVersione(pcB.CatturaVistaReport()));
    }

    [Fact]
    public void Permessi_NonAutoreNonMaster_NonModificaNeElimina_AutoreEMasterSi()
    {
        var autore = Accedi(NomeStandard, "A");
        var vmAutore = new ReportViewModel(autore);
        var vista = vmAutore.PubblicaVistaNelTeam("Condivisa")!;

        // Collega Standard: comandi disabilitati e rifiuto lato servizio.
        var collega = Accedi(NomeCollega, "B");
        var vmCollega = new ReportViewModel(collega);
        vmCollega.VistaReportSelezionata = Voce(vmCollega, "Condivisa", team: true);
        Assert.False(vmCollega.PuoModificareVistaReportSelezionata);
        Assert.False(vmCollega.EliminaVistaReportCommand.CanExecute(null));
        Assert.False(vmCollega.AggiornaVistaReportTeamCommand.CanExecute(null));
        var contenutoPrima = File.ReadAllText(PercorsoTeam);
        Assert.Throws<UnauthorizedAccessException>(() => VisteReportCondiviseService.Elimina(collega, vista.Id));
        Assert.Throws<UnauthorizedAccessException>(() => VisteReportCondiviseService.Aggiorna(collega, vista.Id, new Dictionary<string, string?>()));
        Assert.False(vmCollega.EliminaVista(Voce(vmCollega, "Condivisa", team: true)));
        Assert.False(vmCollega.AggiornaVistaReportTeamSelezionata());
        Assert.NotNull(vmCollega.ErroreVisteTeam);
        Assert.Equal(contenutoPrima, File.ReadAllText(PercorsoTeam));

        // Viewer: non pubblica.
        var viewer = Accedi(NomeViewer, "C");
        Assert.Throws<UnauthorizedAccessException>(() => VisteReportCondiviseService.Pubblica(viewer, "x", new Dictionary<string, string?>()));
        Assert.False(new ReportViewModel(viewer).PubblicaVistaReportCommand.CanExecute(null));

        // Autore: aggiorna (ModificataIl avanza, CreataIl e autore restano).
        vmAutore.CaricaVisteReport();
        vmAutore.VistaReportSelezionata = Voce(vmAutore, "Condivisa", team: true);
        Assert.True(vmAutore.PuoModificareVistaReportSelezionata);
        vmAutore.FiltroEcu = "EDC";
        Assert.True(vmAutore.AggiornaVistaReportTeamSelezionata());
        var aggiornata = VisteReportCondiviseService.Leggi(autore.Paths).Viste.Single();
        Assert.Equal("EDC", aggiornata.Valori["Componente"]);
        Assert.Equal(vista.CreataIl, aggiornata.CreataIl);
        Assert.True(aggiornata.ModificataIl >= vista.ModificataIl);
        Assert.Equal(NomeStandard, aggiornata.Autore);

        // Master: elimina la vista di un altro.
        var master = Accedi(NomeMaster, "D");
        var vmMaster = new ReportViewModel(master);
        vmMaster.VistaReportSelezionata = Voce(vmMaster, "Condivisa", team: true);
        Assert.True(vmMaster.EliminaVistaReportCommand.CanExecute(null));
        Assert.True(vmMaster.EliminaVista(Voce(vmMaster, "Condivisa", team: true)));
        Assert.Empty(VisteReportCondiviseService.Leggi(master.Paths).Viste);
    }

    [Fact]
    public void Concorrenza_DuePcPubblicanoInsieme_NessunaVistaPersa()
    {
        var pcA = Accedi(NomeStandard, "A");
        var pcB = Accedi(NomeCollega, "B");
        const int perPc = 15;
        using var via = new Barrier(2);
        void Pubblica(AppState s, string prefisso)
        {
            via.SignalAndWait();
            for (var i = 0; i < perPc; i++)
                VisteReportCondiviseService.Pubblica(s, $"{prefisso}-{i}", new Dictionary<string, string?> { ["Componente"] = prefisso },
                    timeoutLock: TimeSpan.FromSeconds(30));
        }

        Task.WaitAll(Task.Run(() => Pubblica(pcA, "A")), Task.Run(() => Pubblica(pcB, "B")));

        var viste = VisteReportCondiviseService.Leggi(pcA.Paths).Viste;
        Assert.Equal(2 * perPc, viste.Count);
        Assert.Equal(2 * perPc, viste.Select(v => v.Id).Distinct().Count());
        Assert.Equal(perPc, viste.Count(v => v.Autore == NomeStandard));
        Assert.Equal(perPc, viste.Count(v => v.Autore == NomeCollega));
    }

    [Fact]
    public void Concorrenza_FileCambiatoDaAltroPcDuranteLaScrittura_LaModificaSiRipeteSenzaPerdite()
    {
        var pcA = Accedi(NomeStandard, "A");
        VisteReportCondiviseService.Pubblica(pcA, "Esistente", new Dictionary<string, string?>());
        var estranea = new VistaReportCondivisa
        {
            Id = Guid.NewGuid(), Nome = "Arrivata via sync", Autore = NomeCollega,
            CreataIl = DateTime.UtcNow, ModificataIl = DateTime.UtcNow,
        };
        var iniezioni = 0;
        VisteReportCondiviseService.DentroIlLockTestHook = percorso =>
        {
            if (iniezioni++ > 0) return;
            // Un altro PC sincronizza la sua versione mentre questa operazione ha gia' letto il file.
            var doc = JsonSerializer.Deserialize<VisteReportDocumento>(File.ReadAllText(percorso))!;
            doc.Viste.Add(estranea);
            doc.Revisione++;
            File.WriteAllText(percorso, JsonSerializer.Serialize(doc));
        };

        VisteReportCondiviseService.Pubblica(pcA, "Nuova", new Dictionary<string, string?>());

        var nomi = VisteReportCondiviseService.Leggi(pcA.Paths).Viste.Select(v => v.Nome).OrderBy(n => n).ToList();
        Assert.Equal(new[] { "Arrivata via sync", "Esistente", "Nuova" }, nomi);
        Assert.True(iniezioni >= 2, "la modifica deve essere stata ripetuta sulla versione nuova");
    }

    [Fact]
    public void Pubblica_VociIncompleteEProprietaSconosciute_SopravvivonoAllaRiscrittura()
    {
        var pcA = Accedi(NomeStandard, "A");
        var idFutura = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(PercorsoTeam)!);
        File.WriteAllText(PercorsoTeam, $$"""
        {
          "Schema": 1, "Revisione": 3, "AggiornatoDa": "", "AggiornatoUtc": "2026-11-01T00:00:00Z",
          "CampoFuturo": { "x": 1 },
          "Viste": [
            { "Id": "00000000-0000-0000-0000-000000000000", "Nome": "Scritta a metà" },
            { "Id": "{{idFutura}}", "Nome": "", "Autore": "Altro" },
            { "Id": "{{Guid.NewGuid()}}", "Nome": "Versione futura", "Autore": "{{NomeCollega}}", "Valori": { "Componente": "BCM" }, "Colore": "blu" }
          ]
        }
        """);

        // Solo la voce completa e' mostrata.
        Assert.Equal(new[] { "Versione futura" }, VisteReportCondiviseService.Leggi(pcA.Paths).Viste.Select(v => v.Nome));

        VisteReportCondiviseService.Pubblica(pcA, "Nuova", new Dictionary<string, string?>());

        using var doc = JsonDocument.Parse(File.ReadAllText(PercorsoTeam));
        var radice = doc.RootElement;
        Assert.Equal(1, radice.GetProperty("CampoFuturo").GetProperty("x").GetInt32());
        var viste = radice.GetProperty("Viste").EnumerateArray().ToList();
        Assert.Equal(4, viste.Count);
        Assert.Contains(viste, v => v.GetProperty("Nome").GetString() == "Scritta a metà");
        Assert.Contains(viste, v => v.GetProperty("Id").GetGuid() == idFutura);
        Assert.Equal("blu", viste.Single(v => v.GetProperty("Nome").GetString() == "Versione futura").GetProperty("Colore").GetString());
        Assert.Equal(new[] { "Nuova", "Versione futura" },
            VisteReportCondiviseService.Leggi(pcA.Paths).Viste.Select(v => v.Nome).OrderBy(n => n));
    }

    // ------------------------------------------------------------ file condiviso non disponibile

    [Fact]
    public void FileCondivisoAssente_NessunErrore_PersonaliUtilizzabili()
    {
        var vm = new ReportViewModel(Accedi(NomeStandard, "A"));
        Assert.False(File.Exists(PercorsoTeam));
        Assert.Null(vm.ErroreVisteTeam);
        vm.SalvaVistaReportPersonale("P");
        Assert.Single(vm.VisteReport);
    }

    [Fact]
    public void FileCondivisoCorrotto_ErroreNonBloccante_PersonaliUtilizzabili_FileNonSovrascritto()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PercorsoTeam)!);
        File.WriteAllText(PercorsoTeam, "{ non e' JSON");

        var vm = new ReportViewModel(Accedi(NomeStandard, "A"));

        Assert.True(vm.HaErroreVisteTeam);
        vm.FiltroEcu = "EDC";
        vm.SalvaVistaReportPersonale("Personale");
        vm.FiltroEcu = "BCM";
        vm.VistaReportSelezionata = null;
        vm.VistaReportSelezionata = Voce(vm, "Personale", team: false);
        Assert.Equal("EDC", vm.FiltroEcu);
        Assert.Null(vm.PubblicaVistaNelTeam("Team"));
        Assert.True(vm.HaErroreVisteTeam);
        Assert.Equal("{ non e' JSON", File.ReadAllText(PercorsoTeam));
    }

    [Fact]
    public void WorkspaceSolaLettura_PubblicazioneRifiutata_PersonaliUtilizzabili()
    {
        var sessione = Accedi(NomeStandard, "A");
        var vm = new ReportViewModel(sessione);
        WorkspaceReadOnlyService.SetEnabled(Cartella, true);
        try
        {
            Assert.Null(vm.PubblicaVistaNelTeam("Team"));
            Assert.True(vm.HaErroreVisteTeam);
            Assert.False(File.Exists(PercorsoTeam));
            vm.SalvaVistaReportPersonale("Personale");
            Assert.Single(vm.VisteReport, v => !v.DelTeam);
        }
        finally { WorkspaceReadOnlyService.SetEnabled(Cartella, false); }
    }

    [Fact]
    public void FileCondivisoSolaLettura_LetturaFunziona_ScritturaFallisceSenzaEccezioniInPagina()
    {
        var sessione = Accedi(NomeStandard, "A");
        VisteReportCondiviseService.Pubblica(sessione, "Esistente", new Dictionary<string, string?> { ["Componente"] = "BCM" });
        File.SetAttributes(PercorsoTeam, FileAttributes.ReadOnly);

        var vm = new ReportViewModel(sessione);
        Assert.Single(vm.VisteReport, v => v.DelTeam && v.Nome == "Esistente");
        Assert.Null(vm.PubblicaVistaNelTeam("Altra"));
        Assert.True(vm.HaErroreVisteTeam);
        vm.SalvaVistaReportPersonale("Personale");
        Assert.Contains(vm.VisteReport, v => !v.DelTeam && v.Nome == "Personale");
    }

    // ------------------------------------------------------------ applicazione parziale e predefinita

    [Fact]
    public void VistaConCampiEValoriNonPiuEsistenti_ApplicataInParteConAvviso()
    {
        var vm = new ReportViewModel(Accedi(NomeStandard, "A"));
        var valori = new Dictionary<string, string?>
        {
            ["CampiX"] = JsonSerializer.Serialize(new[] { DimensioniMatrice.CampoCustomPrefix + "campo_rimosso", "dimensione-futura" }),
            ["CampiY"] = JsonSerializer.Serialize(new[] { DimensioniMatrice.Esito }),
            ["Componente"] = "Componente_DISMESSA",
            ["Template"] = Guid.NewGuid().ToString(),
            ["Custom.campo_rimosso"] = "x",
            ["FiltroMatrice.dimensione-futura"] = "y",
            ["FiltroMatrice." + DimensioniMatrice.Funzionalita] = "Lettura guasto\u001FFunzione rimossa",
            ["Modalita"] = "ModalitaFutura",
            ["Layout"] = "{ non valido",
            ["Ordine." + DimensioniMatrice.Esito] = "[non json",
        };

        var mancanti = vm.ApplicaVistaReport(new VoceVistaReport { Nome = "Vecchia", Valori = valori });

        Assert.NotEmpty(mancanti);
        Assert.True(vm.HaAvvisoVistaReport);
        Assert.Empty(vm.CampiXMatrice);
        Assert.Equal(new[] { DimensioniMatrice.Esito }, vm.CampiYMatrice.Select(c => c.Dimensione.Id));
        Assert.Null(vm.FiltroEcu);
        Assert.Equal(new[] { "Lettura guasto" }, vm.FiltriMatrice.First(f => f.Dimensione.Id == DimensioniMatrice.Funzionalita).Filtro.Selezionati);
        Assert.Equal(ModalitaCellaMatrice.Percentuale, vm.ModalitaMatrice);
        Assert.Contains(mancanti, m => m.Contains("Componente_DISMESSA"));
        Assert.Contains(mancanti, m => m.Contains("Funzione rimossa"));
        Assert.Contains(mancanti, m => m.Contains("campo_rimosso"));
        Assert.NotEmpty(vm.RigheMatrice);
    }

    [Fact]
    public void VistaSenzaNessunCampoEsistente_AssiCorrentiRestano()
    {
        var vm = new ReportViewModel(Accedi(NomeStandard, "A"));
        var prima = vm.CampiXMatrice.Concat(vm.CampiYMatrice).Select(c => c.Dimensione.Id).ToList();
        vm.ApplicaVistaReport(new VoceVistaReport
        {
            Nome = "Vuota",
            Valori = new Dictionary<string, string?> { ["CampiX"] = "[\"sparita\"]", ["CampiY"] = "[]" },
        });
        Assert.Equal(prima, vm.CampiXMatrice.Concat(vm.CampiYMatrice).Select(c => c.Dimensione.Id));
        Assert.True(vm.HaAvvisoVistaReport);
    }

    [Fact]
    public void VistaPredefinitaPersonale_ApplicataAllApertura()
    {
        var vm = new ReportViewModel(Accedi(NomeStandard, "A"));
        vm.FiltroEcu = "EDC";
        vm.IndiceModalitaMatrice = 1;
        vm.SalvaVistaReportPersonale("Avvio");
        vm.ImpostaVistaReportPredefinita(Voce(vm, "Avvio", team: false));
        Assert.True(vm.VistaReportSelezionataEPredefinita);
        vm.FiltroEcu = "BCM";
        vm.IndiceModalitaMatrice = 0;
        _sessioni.Last().Dispose();

        var riaperto = new ReportViewModel(Accedi(NomeStandard, "A"));

        Assert.Equal("EDC", riaperto.FiltroEcu);
        Assert.Equal(ModalitaCellaMatrice.Stato, riaperto.ModalitaMatrice);
        Assert.Equal("Avvio", riaperto.VistaReportSelezionata?.Nome);
        // La preferenza e' per operatore: un collega sullo stesso PC non la eredita.
        var collega = new ReportViewModel(Accedi(NomeCollega, "A"));
        Assert.Null(collega.VistaReportSelezionata);
    }

    [Fact]
    public void VistaPredefinitaDelTeamEliminata_FallbackSilenziosoAllUltimaSelezione()
    {
        var autore = Accedi(NomeStandard, "A");
        var vm = new ReportViewModel(autore);
        vm.FiltroEcu = "EDC";
        var pubblicata = vm.PubblicaVistaNelTeam("Team avvio")!;
        vm.ImpostaVistaReportPredefinita(Voce(vm, "Team avvio", team: true));
        vm.FiltroEcu = "BCM"; // ultima selezione automatica
        autore.Dispose();

        // Un Master elimina la vista da un altro PC.
        VisteReportCondiviseService.Elimina(Accedi(NomeMaster, "B"), pubblicata.Id);

        var riaperto = new ReportViewModel(Accedi(NomeStandard, "A"));

        Assert.Equal("BCM", riaperto.FiltroEcu);
        Assert.Null(riaperto.VistaReportSelezionata);
        Assert.Null(riaperto.AvvisoVistaReport);
        Assert.Null(riaperto.ErroreVisteTeam);
        Assert.DoesNotContain(riaperto.VisteReport, v => v.DelTeam);
    }

    [Fact]
    public void EliminaVistaPersonalePredefinita_TogliePreferenza()
    {
        var vm = new ReportViewModel(Accedi(NomeStandard, "A"));
        vm.SalvaVistaReportPersonale("Temporanea");
        var voce = Voce(vm, "Temporanea", team: false);
        vm.ImpostaVistaReportPredefinita(voce);
        Assert.NotNull(vm.LeggiChiavePredefinita());

        Assert.True(vm.EliminaVista(voce));

        Assert.Null(vm.LeggiChiavePredefinita());
        Assert.Empty(vm.VisteReport);
    }
}
