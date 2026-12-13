using System.Text;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using Microsoft.Data.Sqlite;

namespace TestLoom.App.Tests;

/// <summary>Feedback 2026-11-30, sezione C: etichetta leggibile "TEST &lt;ID&gt; - &lt;titolo&gt;.txt" nelle cartelle
/// allegati/test/&lt;UID&gt;, indice _INDICE_ALLEGATI.csv e allegati su Test senza componente.</summary>
[Collection("Localization")]
public sealed class AllegatiEtichettaIndiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TestLoom_AllegatiEtichetta_" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _opened = new();
    private readonly Func<string, string, string, string, Task<bool>>? _handlerOriginale = ConfirmService.Handler;

    public void Dispose()
    {
        ConfirmService.Handler = _handlerOriginale;
        foreach (var item in _opened.AsEnumerable().Reverse()) { try { item.Dispose(); } catch { } }
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private DataPaths NuoviPaths()
    {
        var paths = new DataPaths(Path.Combine(_root, "solo-paths"));
        paths.EnsureStructure();
        return paths;
    }

    private string Sorgente(string nome, string contenuto)
    {
        var dir = Path.Combine(_root, "sorgenti", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var p = Path.Combine(dir, nome);
        File.WriteAllText(p, contenuto);
        return p;
    }

    private static string[] Etichette(string dir) =>
        Directory.EnumerateFiles(dir, "TEST *.txt").Select(Path.GetFileName).Cast<string>().OrderBy(n => n).ToArray();

    private AppState CreaStato(string suffisso)
    {
        var dataRoot = Path.Combine(_root, "data");
        var configPath = Path.Combine(_root, "local_" + suffisso, "config.json");
        if (!Directory.Exists(dataRoot))
        {
            Directory.CreateDirectory(dataRoot);
            var seedConfig = new AppConfigService(configPath);
            seedConfig.Save(new AppConfig { CartellaCondivisa = dataRoot, Lingua = "it", OperatoreAttivo = "Master Test" });
            using var seed = new AppState(seedConfig, runBackgroundMaintenance: false);
            var ops = seed.Master.Operatori.Load().ToList();
            ops.Add(TestOperatori.Sigilla(new Operatore { Nome = "Master Test", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Test" }));
            seed.Master.Operatori.Save(ops);
            SqliteConnection.ClearAllPools();
        }
        var config = new AppConfigService(configPath);
        config.Save(new AppConfig { CartellaCondivisa = dataRoot, Lingua = "it", OperatoreAttivo = "Master Test" });
        var state = new AppState(config, runBackgroundMaintenance: false);
        state.InizializzaCartella(dataRoot);
        state.ImpostaOperatore("Master Test", "1234");
        _opened.Add(state);
        return state;
    }

    [Fact]
    public async Task Etichetta_CreataAlPrimoAllegato_ConContenutoDescrittivo()
    {
        var paths = NuoviPaths();
        var tc = new TestCase { Id = "T-0001", DescrizioneBreve = "Lettura guasto: motore/freni?", Componente = "BCM", Veicoli = { "Dalia 24" } };

        Assert.False(Directory.Exists(paths.AllegatiDir(tc)));
        await AttachmentService.SalvaAsync(paths, tc, Sorgente("log.txt", "dati"), "Op");

        var dir = paths.AllegatiDir(tc);
        var nome = Assert.Single(Etichette(dir));
        Assert.Equal("TEST T-0001 - Lettura guasto_ motore_freni_.txt", nome);
        var testo = File.ReadAllText(Path.Combine(dir, nome));
        Assert.StartsWith(EtichettaAllegatiTestService.Intestazione, testo);
        Assert.Contains("ID: T-0001", testo);
        Assert.Contains("UID: " + tc.Uid.ToString("N"), testo);
        Assert.Contains("Componente: BCM", testo);
        Assert.Contains("Veicoli: Dalia 24", testo);
        Assert.Contains("Titolo: Lettura guasto: motore/freni?", testo);
        Assert.Contains("Aggiornato il: ", testo);
        // L'allegato vero resta l'unico elemento in TestCase.Allegati: l'etichetta non è un allegato.
        Assert.True(File.Exists(Path.Combine(dir, "log.txt")));
    }

    [Fact]
    public void Etichetta_NomeLungo_AccorciatoEValido()
    {
        var tc = new TestCase { Id = "T-0002", DescrizioneBreve = new string('x', 400) + "." };
        var nome = EtichettaAllegatiTestService.NomeEtichetta(tc)!;
        Assert.StartsWith("TEST T-0002 - ", nome);
        Assert.EndsWith(".txt", nome);
        Assert.True(nome.Length <= 124);
        Assert.Null(EtichettaAllegatiTestService.NomeEtichetta(new TestCase { Id = "" }));
    }

    [Fact]
    public void Etichetta_CambioIdETitolo_RinominaERimuoveLaVecchia_RiscriveSoloSeCambiaQualcosa()
    {
        var paths = NuoviPaths();
        var tc = new TestCase { Id = "T-0003", DescrizioneBreve = "Vecchio titolo" };
        Directory.CreateDirectory(paths.AllegatiDir(tc));
        var dir = paths.AllegatiDir(tc);

        Assert.True(EtichettaAllegatiTestService.Aggiorna(paths, tc, DateTime.Now));
        Assert.Equal(new[] { "TEST T-0003 - Vecchio titolo.txt" }, Etichette(dir));
        // Nessuna modifica descrittiva: nessuna riscrittura (niente traffico OneDrive a ogni salvataggio).
        Assert.False(EtichettaAllegatiTestService.Aggiorna(paths, tc, DateTime.Now.AddHours(1)));

        tc.Id = "T-0099";
        tc.DescrizioneBreve = "Nuovo titolo";
        Assert.True(EtichettaAllegatiTestService.Aggiorna(paths, tc, DateTime.Now));
        Assert.Equal(new[] { "TEST T-0099 - Nuovo titolo.txt" }, Etichette(dir));

        tc.Componente = "ECM";
        Assert.True(EtichettaAllegatiTestService.Aggiorna(paths, tc, DateTime.Now));
        Assert.Contains("Componente: ECM", File.ReadAllText(Path.Combine(dir, "TEST T-0099 - Nuovo titolo.txt")));
    }

    [Fact]
    public void Etichetta_MaiCancellatoNeSovrascrittoUnAllegatoUtenteChiamatoTEST()
    {
        var paths = NuoviPaths();
        var tc = new TestCase { Id = "T-0004", DescrizioneBreve = "Titolo" };
        var dir = paths.AllegatiDir(tc);
        Directory.CreateDirectory(dir);
        // 1) allegato utente con lo stesso nome che avrebbe l'etichetta;
        var omonimo = Path.Combine(dir, "TEST T-0004 - Titolo.txt");
        File.WriteAllText(omonimo, "report utente");
        // 2) allegato utente "TEST ..." qualunque;
        var utente = Path.Combine(dir, "TEST report finale.txt");
        File.WriteAllText(utente, "contenuto utente");
        // 3) file che imita l'intestazione TestLoom ma con un altro UID (es. copiato da un'altra cartella).
        var altroUid = Path.Combine(dir, "TEST T-0001 - Altro.txt");
        var altro = new TestCase { Id = "T-0001", DescrizioneBreve = "Altro" };
        File.WriteAllText(altroUid, EtichettaAllegatiTestService.Contenuto(altro, DateTime.Now));

        EtichettaAllegatiTestService.Aggiorna(paths, tc, DateTime.Now);
        tc.DescrizioneBreve = "Titolo cambiato";
        EtichettaAllegatiTestService.Aggiorna(paths, tc, DateTime.Now);

        Assert.Equal("report utente", File.ReadAllText(omonimo));
        Assert.Equal("contenuto utente", File.ReadAllText(utente));
        Assert.True(File.Exists(altroUid));
        Assert.True(File.Exists(Path.Combine(dir, "TEST T-0004 - Titolo cambiato.txt")));
        Assert.Equal(4, Directory.EnumerateFiles(dir).Count());
    }

    [Fact]
    public async Task Salvataggio_TestSenzaAllegati_NonCreaCartella_ConAllegati_ScriveEtichetta()
    {
        var state = CreaStato("A");
        var tc = new TestCase { Id = "T-SAVE-1", DescrizioneBreve = "Senza allegati", Componente = "BCM" };
        state.TestCases.Save(tc, isNew: true);
        Assert.False(Directory.Exists(state.Paths.AllegatiDir(tc)));

        var allegato = await AttachmentService.SalvaAsync(state.Paths, tc, Sorgente("a.txt", "x"), "Master Test");
        tc.Allegati.Add(allegato);
        tc.DescrizioneBreve = "Con allegati";
        state.TestCases.Save(tc, isNew: false);

        Assert.Equal(new[] { "TEST T-SAVE-1 - Con allegati.txt" }, Etichette(state.Paths.AllegatiDir(tc)));
    }

    [Fact]
    public void Salvataggio_ErroreScritturaEtichetta_NonBloccaIlSalvataggio()
    {
        var state = CreaStato("A");
        var tc = new TestCase { Id = "T-SAVE-2", DescrizioneBreve = "Bloccata", Componente = "BCM" };
        var dir = state.Paths.AllegatiDir(tc);
        Directory.CreateDirectory(dir);
        // Una cartella con il nome dell'etichetta rende impossibile scriverla (File.Move fallisce).
        Directory.CreateDirectory(Path.Combine(dir, "TEST T-SAVE-2 - Bloccata.txt"));

        state.TestCases.Save(tc, isNew: true);

        Assert.NotNull(state.TestCases.GetAll().FirstOrDefault(t => t.Id == "T-SAVE-2"));
        Assert.True(File.Exists(state.TestCases.PercorsoPer(tc)));
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp*"));
    }

    [Fact]
    public void BozzaScartata_CartellaConSoloEtichetta_VieneRimossa_MaNonSeCeUnFileUtente()
    {
        var paths = NuoviPaths();
        var tc = new TestCase { Id = "T-0005", DescrizioneBreve = "Bozza" };
        var dir = paths.AllegatiDir(tc);
        Directory.CreateDirectory(dir);
        EtichettaAllegatiTestService.Aggiorna(paths, tc, DateTime.Now);

        DraftAttachmentCleanupService.ReconcileAfterExplicitDiscard(paths, tc, authoritativeSnapshot: null);
        Assert.False(Directory.Exists(dir));

        Directory.CreateDirectory(dir);
        EtichettaAllegatiTestService.Aggiorna(paths, tc, DateTime.Now);
        File.WriteAllText(Path.Combine(dir, "TEST utente.txt"), "non toccare");
        DraftAttachmentCleanupService.ReconcileAfterExplicitDiscard(paths, tc, authoritativeSnapshot: null);
        Assert.True(File.Exists(Path.Combine(dir, "TEST utente.txt")));
        Assert.Single(Etichette(dir), n => n != "TEST utente.txt");
    }

    [Fact]
    public async Task Indice_CoerenteConCartelleETest()
    {
        var paths = NuoviPaths();
        var conAllegati = new TestCase { Id = "T-B", DescrizioneBreve = "Titolo; con \"virgolette\"", Componente = "BCM" };
        var formula = new TestCase { Id = "T-A", DescrizioneBreve = "=SOMMA(A1)" };
        var senzaAllegati = new TestCase { Id = "T-C", DescrizioneBreve = "Nessuno" };
        foreach (var tc in new[] { conAllegati, formula })
            tc.Allegati.Add(await AttachmentService.SalvaAsync(paths, tc, Sorgente("f.txt", tc.Id), "Op"));
        conAllegati.Allegati.Add(new Allegato { NomeFile = "archiviato.txt", Archiviata = true });
        // Cartella orfana (Test eliminato definitivamente): un file utente + una etichetta TestLoom dello stesso UID.
        var orfano = new TestCase { Id = "T-Z", DescrizioneBreve = "Orfano" };
        orfano.Allegati.Add(await AttachmentService.SalvaAsync(paths, orfano, Sorgente("o.txt", "o"), "Op"));
        Directory.CreateDirectory(Path.Combine(paths.AllegatiTestRootDir, "non-un-uid"));

        var esito = IndiceAllegatiTestService.Rigenera(paths, new[] { conAllegati, formula, senzaAllegati });

        Assert.True(esito.Riuscito, esito.Errore);
        Assert.Equal(3, esito.Righe);
        var righe = File.ReadAllLines(paths.IndiceAllegatiTestFile, Encoding.UTF8);
        Assert.Equal("ID;UID;Componente;Titolo;Cartella;Numero allegati", righe[0].TrimStart('﻿'));
        Assert.Equal($"T-A;{formula.Uid:N};;'=SOMMA(A1);{formula.Uid:N};1", righe[1]);
        Assert.Equal($"T-B;{conAllegati.Uid:N};BCM;\"Titolo; con \"\"virgolette\"\"\";{conAllegati.Uid:N};1", righe[2]);
        Assert.Equal($";{orfano.Uid:N};;(Test non trovato);{orfano.Uid:N};1", righe[3]);
        Assert.Equal(4, righe.Length);
        Assert.Empty(Directory.EnumerateFiles(paths.AllegatiTestRootDir, "*.tmp*"));
        Assert.Empty(Directory.EnumerateFiles(paths.AllegatiTestRootDir, "*.commitlock"));
    }

    [Fact]
    public async Task Indice_DueIstanzeConcorrentiSullaStessaCartella_CsvSempreCompleto()
    {
        var a = CreaStato("A");
        var b = CreaStato("B");
        for (var i = 0; i < 3; i++)
        {
            var tc = new TestCase { Id = $"T-CONC-{i}", DescrizioneBreve = $"Concorrenza {i}", Componente = "BCM" };
            tc.Allegati.Add(await AttachmentService.SalvaAsync(a.Paths, tc, Sorgente("c.txt", tc.Id), "Master Test"));
            a.TestCases.Save(tc, isNew: true);
        }
        b.RicaricaTutto();
        Assert.Equal(3, b.TestCases.GetAll().Count(t => t.Id.StartsWith("T-CONC-")));

        var esiti = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            var s = i % 2 == 0 ? a : b;
            return IndiceAllegatiTestService.Rigenera(s.Paths, s.TestCases.GetAll(true), TimeSpan.FromSeconds(10));
        })));

        // Sullo stesso PC il lock serializza: nessun errore, nessuna eccezione verso il chiamante.
        Assert.All(esiti, e => Assert.True(e.Riuscito, e.Errore));
        var righe = File.ReadAllLines(a.Paths.IndiceAllegatiTestFile, Encoding.UTF8);
        Assert.Equal(4, righe.Length);
        Assert.Equal(new[] { "T-CONC-0", "T-CONC-1", "T-CONC-2" }, righe.Skip(1).Select(r => r.Split(';')[0]));
        Assert.Empty(Directory.EnumerateFiles(a.Paths.AllegatiTestRootDir, "*.tmp*"));
    }

    [Fact]
    public void Indice_Rigenerazione_CreaEtichetteMancanti_ErroriContatiNonBloccanti()
    {
        var paths = NuoviPaths();
        // Cartelle preesistenti (Test non più salvati dalla 7.7.0): allegato presente, nessuna etichetta.
        var senzaEtichetta = new TestCase { Id = "T-L2-1", DescrizioneBreve = "Vecchia cartella" };
        Directory.CreateDirectory(paths.AllegatiDir(senzaEtichetta));
        File.WriteAllText(Path.Combine(paths.AllegatiDir(senzaEtichetta), "log.txt"), "x");
        var bloccato = new TestCase { Id = "T-L2-2", DescrizioneBreve = "Bloccata" };
        Directory.CreateDirectory(Path.Combine(paths.AllegatiDir(bloccato), "TEST T-L2-2 - Bloccata.txt"));
        var senzaCartella = new TestCase { Id = "T-L2-3", DescrizioneBreve = "Nessuna cartella" };

        var esito = IndiceAllegatiTestService.Rigenera(paths, new[] { senzaEtichetta, bloccato, senzaCartella });

        Assert.True(esito.Riuscito, esito.Errore);
        Assert.Equal(2, esito.Righe);
        Assert.Equal(1, esito.EtichetteScritte);
        Assert.Equal(1, esito.EtichetteNonScritte);
        Assert.Equal(new[] { "TEST T-L2-1 - Vecchia cartella.txt" }, Etichette(paths.AllegatiDir(senzaEtichetta)));
        Assert.False(Directory.Exists(paths.AllegatiDir(senzaCartella)));

        // Seconda rigenerazione: etichette già corrette, nessuna riscrittura.
        var secondo = IndiceAllegatiTestService.Rigenera(paths, new[] { senzaEtichetta, senzaCartella });
        Assert.True(secondo.Riuscito, secondo.Errore);
        Assert.Equal(0, secondo.EtichetteScritte);
    }

    [Fact]
    public void Indice_WorkspaceSenzaCartellaAllegati_EsitoFallitoSenzaEccezioni()
    {
        var paths = new DataPaths(Path.Combine(_root, "vuoto"));
        Directory.CreateDirectory(paths.Root);
        var esito = IndiceAllegatiTestService.Rigenera(paths, Array.Empty<TestCase>());
        Assert.False(esito.Riuscito);
        Assert.False(Directory.Exists(paths.AllegatiTestRootDir));
    }

    [Fact]
    public async Task AllegatoSuTestSenzaEcu_AggiuntoESalvato_ConEtichetta()
    {
        var dir = Path.Combine(_root, "editor");
        SeedDemoDataService.Genera(dir);
        var state = TestStateFactory.Create();
        state.InizializzaCartella(dir);
        _opened.Add(state);
        var op = TestOperatori.Sigilla(new Operatore { Nome = "Mario Rossi", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Test" });
        var ops = state.Master.Operatori.Load().ToList();
        ops.Add(op);
        state.Master.Operatori.Save(ops);
        state.ImpostaOperatore("Mario Rossi", "1234");
        var funz = state.Master.Funzionalita.Load().ToList();
        funz.Add(new Funzionalita { Nome = "Funz UnitLogger allegati", Ambito = AmbitoFunzionalita.UnitLogger });
        state.Master.Funzionalita.Save(funz);
        var vm = new TestCaseEditorViewModel(state, null, () => { }, _ => { });
        _opened.Add(vm);
        vm.SceglieTemplateCommand.Execute(vm.TemplatesDisponibili[0]);
        vm.VeicoloSelezionato = "Dalia 24";
        vm.TestCase.Descrizione = "Descrizione completa";
        vm.TestCase.DescrizioneBreve = "Senza componente";
        vm.AssegnatarioSelezionato = "Mario Rossi";
        vm.StatoLavoroSelezionato = StatoLavoroTest.Pianificato;
        vm.StrumentiOptions.First(o => o.Valore == "UnitLogger").Selezionato = true;
        ConfirmService.Handler = (_, _, _, _) => Task.FromResult(true);
        vm.NuovaFunzionalita = "Funz UnitLogger allegati";
        vm.AggiungiFunzionalitaCommand.Execute(null);

        Assert.Empty(vm.TestCase.Componente);
        Assert.False(vm.TestRichiedeEcu);
        Assert.Null(vm.PreparaPolarionTooltip);

        await vm.AggiungiAllegatoSicuro(Sorgente("evidenza.txt", "evidenza senza componente"));
        Assert.Empty(vm.ErroriValidazione);
        Assert.Single(vm.TestCase.Allegati);

        await vm.SalvaCommand.ExecuteAsync(null);
        Assert.Empty(vm.ErroriValidazione);
        var salvato = state.TestCases.GetAll().Single(t => t.Id == vm.TestCase.Id);
        Assert.Empty(salvato.Componente);
        var allegato = Assert.Single(salvato.Allegati);
        Assert.True(File.Exists(AttachmentService.PercorsoCompleto(state.Paths, salvato, allegato)));
        Assert.Equal(new[] { $"TEST {salvato.Id} - Senza componente.txt" }, Etichette(state.Paths.AllegatiDir(salvato)));
    }
}
