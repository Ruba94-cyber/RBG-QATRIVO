using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// Due postazioni aggiungono ciascuna una revisione allo stesso Test: l'unione automatica le tiene entrambe in ordine di data,
/// ma report/export leggono solo l'ultima. Il caso va segnalato (marcatore dentro il Test, quindi persistente e visibile da ogni
/// PC) e si propone di unirle in una nuova revisione con l'unione delle operazioni; lo storico resta immutato.
/// </summary>
[Collection("ConflictResolverUi")]
public sealed class RevisioniConcorrentiMergeTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Unspecified);
    private static readonly Guid TestUid = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TestLoom_RevConc_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        ConflictResolverUi.UnioneRevisioniHandler = null;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) { try { Directory.Delete(_root, true); } catch { } }
    }

    // ------------------------------------------------------------------ rilevamento e persistenza

    [Fact]
    public void UnioneDiDueRevisioniConcorrenti_SegnalaIlCaso_ESopravviveAlSalvataggio()
    {
        var unito = Unisci(Base(), ConRevisione(Base(), 1, "Anna", Op("F1", Esito.Conforme)),
            ConRevisione(Base(), 2, "Bruno", Op("F2", Esito.NonConforme)));

        var riletto = Rileggi(unito);

        var piano = Assert.Single(RevisioniConcorrenti.Aperte(riletto));
        Assert.Equal("Anna", piano.Precedente.Operatore);
        Assert.Equal("Bruno", piano.Corrente.Operatore);
        // F1 eseguita solo da Anna, F2 solo da Bruno: l'unica operazione che sparisce dai report e' F1.
        Assert.Equal("F1", Assert.Single(piano.Righe, r => r.Tipo == TipoRigaUnione.SoloPrecedente).Precedente!.Funzionalita);
    }

    [Fact]
    public void CopiaSemplicementeArretrata_NonEConcorrenza()
    {
        var avanti = ConRevisione(Base(), 1, "Anna", Op("F1", Esito.Conforme));

        var unito = Unisci(Base(), avanti, Base());

        Assert.Empty(RevisioniConcorrenti.Leggi(unito));
        Assert.Empty(RevisioniConcorrenti.Aperte(unito));
    }

    [Fact]
    public void RevisioniConcorrentiCheNonPerdonoNulla_NonAvvisano()
    {
        var unito = Unisci(Base(), ConRevisione(Base(), 1, "Anna", Op("F1", Esito.Conforme), Op("F2", Esito.DaEseguire)),
            ConRevisione(Base(), 2, "Bruno", Op("F1", Esito.Conforme), Op("F2", Esito.Conforme)));

        Assert.Single(RevisioniConcorrenti.Leggi(unito));
        Assert.Empty(RevisioniConcorrenti.Aperte(unito));
    }

    [Fact]
    public void RisolutoDaUnLato_RestaRisoltoDopoUnaSecondaUnione()
    {
        var unito = Concorrente();
        var vecchiaCopia = Rileggi(unito);
        Applica(unito);

        var riunito = Unisci(Base(), unito, vecchiaCopia);

        Assert.True(Assert.Single(RevisioniConcorrenti.Leggi(riunito)).Risolta);
        Assert.Empty(RevisioniConcorrenti.Aperte(riunito));
    }

    [Fact]
    public void RisoluzioneForkATreVie_NonPerdeIlMarcatore()
    {
        var conMarcatore = Concorrente();
        var senza = Rileggi(conMarcatore);
        senza.ExtensionData!.Remove(RevisioniConcorrenti.StampKey);

        var merge = TestCaseThreeWayMerge.Prepara(Base(), conMarcatore, senza);

        Assert.DoesNotContain(merge.Campi, c => c.Nome == RevisioniConcorrenti.StampKey);
        var risolto = merge.CreaVersioneRisolta(merge.Conflitti.ToDictionary(c => c.Nome, _ => SceltaMerge.Loro), "Master");
        Assert.Single(RevisioniConcorrenti.Leggi(risolto));
    }

    [Fact]
    public void UnaRevisioneSuccessivaConLeOperazioniDaEseguire_LasciaLAvviso()
    {
        var test = Concorrente();
        var nuova = Revisione(9, "Carla", test.Esecuzioni[^1].Condizioni.Select(c => Op(c.Funzionalita, Esito.DaEseguire)).ToArray());
        nuova.Iterazione = test.Esecuzioni.Count + 1;
        test.Esecuzioni.Add(nuova);

        Assert.Single(RevisioniConcorrenti.Aperte(test));
    }

    // ------------------------------------------------------------------ unione

    [Fact]
    public void Applica_CreaUnaNuovaRevisioneConLUnione_SenzaToccareLoStorico()
    {
        var test = Concorrente();
        var storico = Json(test.Esecuzioni);

        var nuova = Applica(test);

        Assert.Equal(storico, Json(test.Esecuzioni.Take(test.Esecuzioni.Count - 1).ToList()));
        Assert.Same(nuova, test.Esecuzioni[^1]);
        Assert.Equal(test.Esecuzioni.Count, nuova.Iterazione);
        Assert.Equal("Carla", nuova.Operatore);
        Assert.Equal(new[] { "F1", "F2" }, nuova.Condizioni.Select(c => c.Funzionalita).OrderBy(x => x));
        Assert.Equal(Esito.NonConforme, nuova.Esito);
        Assert.Empty(RevisioniConcorrenti.Aperte(test));
    }

    [Fact]
    public void Applica_StessaOperazioneModificataDaEntrambi_PredefinitaLaPiuRecente_MaSiPuoScegliere()
    {
        var comune = Guid.NewGuid();
        Func<TestCase> crea = () => Unisci(Base(), ConRevisione(Base(), 1, "Anna", Op("F1", Esito.Conforme, uid: comune)),
            ConRevisione(Base(), 2, "Bruno", Op("F1", Esito.NonConforme, uid: comune)));

        var predefinito = crea();
        var riga = Assert.Single(Assert.Single(RevisioniConcorrenti.Aperte(predefinito)).Righe);
        Assert.Equal(TipoRigaUnione.DaScegliere, riga.Tipo);
        Assert.Equal(SceltaOperazione.Corrente, riga.Predefinita);
        Assert.False(riga.PuoTenereEntrambe);
        Assert.Equal(Esito.NonConforme, Assert.Single(Applica(predefinito).Condizioni).Esito);

        var scelto = crea();
        var nuova = Applica(scelto, new() { [riga.Chiave] = SceltaOperazione.Precedente });
        Assert.Equal(Esito.Conforme, Assert.Single(nuova.Condizioni).Esito);
    }

    [Fact]
    public void Applica_NonContaDueVolteLeOperazioniPerOperatore()
    {
        foreach (var conRiconoscimento in new[] { true, false })
        {
            var a = ConRevisione(Base(), 1, "Anna", Op("F1", Esito.Conforme));
            var b = ConRevisione(Base(), 2, "Bruno", Op("F2", Esito.Conforme));
            if (conRiconoscimento)
            {
                OperationalSemantics.RiconosciEsecuzioni(a);
                OperationalSemantics.RiconosciEsecuzioni(b);
            }
            var test = Unisci(Base(), a, b);
            var prima = Lavoro(test);

            Applica(test);
            OperationalSemantics.RiconosciEsecuzioni(test);

            Assert.Equal(prima, Lavoro(Rileggi(test)));
            Assert.Equal(new[] { "Anna:1", "Bruno:1" }, prima);
        }
    }

    [Fact]
    public void Applica_OperazioniDistinteDaTenereEntrambe_RestanoDueEffettive()
    {
        var test = Unisci(Base(), ConRevisione(Base(), 1, "Anna", Op("F1", Esito.Conforme, nota: "chiave ON")),
            ConRevisione(Base(), 2, "Bruno", Op("F1", Esito.NonConforme, nota: "chiave OFF")));
        var riga = Assert.Single(Assert.Single(RevisioniConcorrenti.Aperte(test)).Righe);
        Assert.True(riga.PuoTenereEntrambe);

        var nuova = Applica(test, new() { [riga.Chiave] = SceltaOperazione.Entrambe });

        Assert.Equal(2, nuova.CondizioniEffettive.Count);
        Assert.Equal(2, nuova.Condizioni.Select(c => c.Uid).Distinct().Count());
        Assert.Equal(new[] { "Anna:1", "Bruno:1" }, Lavoro(test));
    }

    [Fact]
    public void Applica_TentativoVecchioDellaStessaOperazione_NonDiventaQuelloEffettivo()
    {
        var radice = Guid.NewGuid();
        var ripetuta = Op("F1", Esito.Conforme);
        ripetuta.OperazioneOrigineUid = radice;
        var test = Unisci(Base(), ConRevisione(Base(), 1, "Anna", Op("F1", Esito.NonConforme, uid: radice), ripetuta),
            ConRevisione(Base(), 2, "Bruno", Op("F1", Esito.DaEseguire, uid: radice)));

        var nuova = Applica(test);

        Assert.Equal(Esito.Conforme, Assert.Single(nuova.CondizioniEffettive).Esito);
    }

    [Fact]
    public void Applica_ProveDiAnomalieETicketRestanoValidi()
    {
        var provata = Op("F1", Esito.NonConforme);
        provata.SegnalazioneUid = Guid.NewGuid();
        var a = ConRevisione(Base(), 1, "Anna", provata);
        a.TicketCollegati.Add(new TicketRif { OperazioniUid = new() { provata.Uid } });
        var test = Unisci(Base(), a, ConRevisione(Base(), 2, "Bruno", Op("F2", Esito.Conforme)));
        var revProva = test.Esecuzioni.Single(e => e.Condizioni.Any(c => c.Uid == provata.Uid)).Iterazione;

        var nuova = Applica(test);

        var prova = new RiferimentoProva { TestId = test.Id, TestUid = test.Uid, EsecuzioneIterazione = revProva, CondizioneUid = provata.Uid };
        Assert.Equal(revProva, AnomaliaWorkflowService.RisolviProva(test, prova)!.Value.Esecuzione.Iterazione);
        var copia = Assert.Single(nuova.Condizioni, c => c.Uid == provata.Uid);
        Assert.Equal(provata.SegnalazioneUid, copia.SegnalazioneUid);
    }

    // ------------------------------------------------------------------ salvataggio e concorrenza

    [Fact]
    public void Salva_PersisteEdESeguibileUnaVoltaSola()
    {
        var repository = Repository();
        var test = Concorrente();
        repository.Save(test, isNew: true);
        var attuale = repository.GetByUid(TestUid)!;
        var piano = Assert.Single(RevisioniConcorrenti.Aperte(attuale));

        var salvato = RevisioniConcorrenti.Salva(repository, attuale, piano, new Dictionary<Guid, SceltaOperazione>(), "Carla");

        Assert.Equal(4, repository.LoadCurrent(salvato)!.Esecuzioni.Count);
        Assert.Empty(RevisioniConcorrenti.Aperte(repository.LoadCurrent(salvato)!));
        Assert.Throws<ConflittoRevisioneException>(() =>
            RevisioniConcorrenti.Salva(repository, salvato, piano, new Dictionary<Guid, SceltaOperazione>(), "Carla"));
        Assert.Equal(4, repository.LoadCurrent(salvato)!.Esecuzioni.Count);
    }

    [Fact]
    public void Salva_TestCambiatoDaUnaltraPostazione_NonScriveNulla()
    {
        var repository = Repository();
        var test = Concorrente();
        repository.Save(test, isNew: true);
        var attuale = repository.GetByUid(TestUid)!;
        var piano = Assert.Single(RevisioniConcorrenti.Aperte(attuale));
        var altro = repository.CopiaPerModifica(attuale);
        altro.DescrizioneBreve = "modificato altrove";
        repository.Save(altro, isNew: false, revisioneAttesa: altro.RevisioneDati);
        var revisioni = repository.LoadCurrent(altro)!.Esecuzioni.Count;

        Assert.Throws<ConflittoRevisioneException>(() =>
            RevisioniConcorrenti.Salva(repository, attuale, piano, new Dictionary<Guid, SceltaOperazione>(), "Carla"));

        Assert.Equal(revisioni, repository.LoadCurrent(altro)!.Esecuzioni.Count);
    }

    [Fact]
    public async Task Proponi_AnnullataNonScrive_ConfermataUnisce()
    {
        var repository = Repository();
        var test = Concorrente();
        repository.Save(test, isNew: true);
        var attuale = repository.GetByUid(TestUid)!;
        Assert.NotNull(RevisioniConcorrenti.Avviso(attuale));

        ConflictResolverUi.UnioneRevisioniHandler = _ => Task.FromResult<IReadOnlyDictionary<Guid, SceltaOperazione>?>(null);
        Assert.Null(await RevisioniConcorrenti.ProponiAsync(repository, new LockService("pc-a"), attuale, "Carla"));
        Assert.Equal(3, repository.LoadCurrent(attuale)!.Esecuzioni.Count);

        ConflictResolverUi.UnioneRevisioniHandler = _ => Task.FromResult<IReadOnlyDictionary<Guid, SceltaOperazione>?>(new Dictionary<Guid, SceltaOperazione>());
        var salvato = await RevisioniConcorrenti.ProponiAsync(repository, new LockService("pc-a"), attuale, "Carla");
        Assert.Equal(4, repository.LoadCurrent(salvato!)!.Esecuzioni.Count);
        Assert.Null(RevisioniConcorrenti.Avviso(salvato!));
    }

    // ------------------------------------------------------------------ salvataggio su versione superata (editor)

    [Theory]
    [InlineData(false)] // la mia: nuova iterazione
    [InlineData(true)]  // la mia: esito modificato nella REV corrente (il salvataggio normale l'avrebbe appesa)
    public void SalvataggioSuVersioneSuperata_EntrambiHannoAggiunto_UnisceERegistraLaCoppia(bool inPlace)
    {
        var (repository, vista, loro) = ScenarioSalvataggio();
        var mia = Rileggi(vista);
        if (inPlace) mia.Esecuzioni[0].Condizioni[0].Esito = Esito.Conforme;
        else ConRevisione(mia, 1, "Anna", Op("F1", Esito.Conforme));
        mia.ModificatoDa = "Anna";

        var merge = TestCaseThreeWayMerge.Prepara(vista, mia, loro, unisciRevisioni: true);
        Assert.Empty(merge.Conflitti);
        var risolto = merge.CreaVersioneRisolta(new Dictionary<string, SceltaMerge>(), "Anna");
        repository.Save(risolto, isNew: false, revisioneAttesa: loro.RevisioneDati);

        var salvato = repository.LoadCurrent(risolto)!;
        Assert.Equal(3, salvato.Esecuzioni.Count);
        Assert.Equal(Json(loro.Esecuzioni), Json(salvato.Esecuzioni.Take(2).ToList()));
        Assert.Equal(new[] { 1, 2, 3 }, salvato.Esecuzioni.Select(e => e.Iterazione));
        Assert.Equal("Anna", salvato.Esecuzioni[^1].Operatore);
        Assert.Equal("F2", Assert.Single(Assert.Single(RevisioniConcorrenti.Aperte(salvato)).Righe, r => r.Tipo == TipoRigaUnione.SoloPrecedente).Precedente!.Funzionalita);
    }

    [Fact]
    public void SalvataggioSuVersioneSuperata_UnSoloLatoHaAggiunto_ComportamentoInvariato()
    {
        var (_, vista, loro) = ScenarioSalvataggio();
        var mia = Rileggi(vista);
        mia.Descrizione = "solo testata";
        var soloMia = ConRevisione(Rileggi(vista), 1, "Anna", Op("F1", Esito.Conforme));

        foreach (var (m, l) in new[] { (mia, loro), (soloMia, vista) })
        {
            var prima = TestCaseThreeWayMerge.Prepara(vista, m, l);
            var dopo = TestCaseThreeWayMerge.Prepara(vista, m, l, unisciRevisioni: true);
            Assert.Equal(prima.Conflitti.Select(c => c.Nome), dopo.Conflitti.Select(c => c.Nome));
            var risolto = dopo.CreaVersioneRisolta(dopo.Conflitti.ToDictionary(c => c.Nome, _ => SceltaMerge.Mia), "Anna");
            Assert.Equal(Json(prima.CreaVersioneRisolta(prima.Conflitti.ToDictionary(c => c.Nome, _ => SceltaMerge.Mia), "Anna").Esecuzioni), Json(risolto.Esecuzioni));
            Assert.Empty(RevisioniConcorrenti.Leggi(risolto));
        }
    }

    [Fact]
    public void SalvataggioSuVersioneSuperata_SoloVinModificatoSulPosto_RestaUnaScelta()
    {
        var (_, vista, loro) = ScenarioSalvataggio();
        var mia = Rileggi(vista);
        mia.Esecuzioni[0].Matricola = "Matricola-2";

        var merge = TestCaseThreeWayMerge.Prepara(vista, mia, loro, unisciRevisioni: true);

        Assert.Contains(merge.Conflitti, c => c.Nome == nameof(TestCase.Esecuzioni));
    }

    [Fact]
    public void SenzaRichiestaDiUnione_LeRevisioniRestanoInConflitto()
    {
        // Il merge automatico dei fork non unisce da solo: il caso resta al Master.
        var (_, vista, loro) = ScenarioSalvataggio();
        var mia = ConRevisione(Rileggi(vista), 1, "Anna", Op("F1", Esito.Conforme));

        Assert.Contains(TestCaseThreeWayMerge.Prepara(vista, mia, loro).Conflitti, c => c.Nome == nameof(TestCase.Esecuzioni));
    }

    // ------------------------------------------------------------------ lock di modifica

    [Fact]
    public async Task Proponi_TestInModificaDaUnAltroUtente_RifiutaSenzaScrivere()
    {
        var repository = Repository();
        repository.Save(Concorrente(), isNew: true);
        var attuale = repository.GetByUid(TestUid)!;
        var percorso = repository.FilePathOf(attuale);
        var altro = new LockService("pc-altro");
        Assert.True(altro.TryAcquire(percorso, "Dario").Acquisito);
        var chiesto = false;
        ConflictResolverUi.UnioneRevisioniHandler = _ =>
        {
            chiesto = true;
            return Task.FromResult<IReadOnlyDictionary<Guid, SceltaOperazione>?>(new Dictionary<Guid, SceltaOperazione>());
        };

        var errore = await Assert.ThrowsAsync<TestInModificaException>(() =>
            RevisioniConcorrenti.ProponiAsync(repository, new LockService("pc-a"), attuale, "Carla"));

        Assert.Equal("Dario", errore.Operatore);
        Assert.False(chiesto);
        Assert.Equal(3, repository.LoadCurrent(attuale)!.Esecuzioni.Count);
        Assert.Equal("Dario", altro.GetActiveLock(percorso)!.Operatore);
    }

    [Fact]
    public async Task Proponi_TieneIlLockDuranteLaScelta_ELoRilascia_SenzaToccareUnLockGiaProprio()
    {
        var repository = Repository();
        repository.Save(Concorrente(), isNew: true);
        var attuale = repository.GetByUid(TestUid)!;
        var percorso = repository.FilePathOf(attuale);
        var locks = new LockService("pc-a");
        ConflictResolverUi.UnioneRevisioniHandler = _ =>
        {
            Assert.True(locks.IsOwnedByThisSession(percorso));
            return Task.FromResult<IReadOnlyDictionary<Guid, SceltaOperazione>?>(null);
        };
        Assert.Null(await RevisioniConcorrenti.ProponiAsync(repository, locks, attuale, "Carla"));
        Assert.Null(locks.GetActiveLock(percorso));

        // Editor in modifica: il lock e' gia' suo e resta suo.
        Assert.True(locks.TryAcquire(percorso, "Carla").Acquisito);
        Assert.Null(await RevisioniConcorrenti.ProponiAsync(repository, locks, attuale, "Carla", lockGiaPosseduto: true));
        Assert.True(locks.IsOwnedByThisSession(percorso));
    }

    /// <summary>L'editor apre il Test (REV 1 con F1 Da eseguire); un altro PC salva intanto la REV 2 con F2 eseguita.</summary>
    private (TestCaseRepository Repository, TestCase Vista, TestCase Loro) ScenarioSalvataggio()
    {
        var repository = Repository();
        var iniziale = Base();
        iniziale.Esecuzioni[0].Condizioni.Add(Op("F1", Esito.DaEseguire));
        repository.Save(iniziale, isNew: true);
        var vista = repository.LoadCurrent(iniziale)!;
        var altra = ConRevisione(Rileggi(vista), 2, "Bruno", Op("F2", Esito.Conforme));
        repository.Save(altra, isNew: false, revisioneAttesa: vista.RevisioneDati);
        return (repository, vista, repository.LoadCurrent(altra)!);
    }

    // ------------------------------------------------------------------ helper

    private TestCaseRepository Repository()
    {
        var paths = new DataPaths(Path.Combine(_root, "shared"));
        paths.EnsureStructure();
        return new TestCaseRepository(paths, new LocalTestIndexStore(paths.Root, Path.Combine(_root, "local")), deviceIdOverride: "pc-a");
    }

    private static TestCase Base()
    {
        var tc = new TestCase { Id = "T-BD-0001", Uid = TestUid, Componente = new EcuSelection(new[] { "BCM" }), CreatoDa = "x", ModificatoDa = "x" };
        var rev = Revisione(0, "Zeno");
        rev.Iterazione = 1;
        tc.Esecuzioni.Add(rev);
        return tc;
    }

    private static Condizione Op(string funzionalita, Esito esito, Guid? uid = null, string nota = "") =>
        new() { Uid = uid ?? Guid.NewGuid(), Funzionalita = funzionalita, Esito = esito, Nota = nota, Componente = new EcuSelection(new[] { "BCM" }) };

    private static Esecuzione Revisione(int giorno, string operatore, params Condizione[] operazioni)
    {
        var e = new Esecuzione { Data = T0.AddDays(giorno), Operatore = operatore, Matricola = "Matricola" };
        e.Condizioni.AddRange(operazioni);
        e.SincronizzaEsito();
        return e;
    }

    private static TestCase ConRevisione(TestCase test, int giorno, string operatore, params Condizione[] operazioni)
    {
        var rev = Revisione(giorno, operatore, operazioni);
        rev.Iterazione = test.Esecuzioni.Count + 1;
        test.Esecuzioni.Add(rev);
        return test;
    }

    /// <summary>Unione vera, tramite lo stesso motore della schermata dei conflitti. La base serve solo a rendere leggibile il test.</summary>
    private static TestCase Unisci(TestCase _, TestCase mia, TestCase altra)
    {
        // La REV comune deve essere identica nelle due copie.
        altra.Esecuzioni[0] = JsonSerializer.Deserialize<Esecuzione>(JsonSerializer.Serialize(mia.Esecuzioni[0], JsonIo.Options), JsonIo.Options)!;
        var prep = RecordMergeEngine.Prepare(RecordMergeKind.TestCase, Bytes(mia), Bytes(altra));
        var scelte = RecordMergeChoices.Tutti(RecordFieldChoice.Mia, prep.Plan!);
        return (TestCase)prep.Plan!.Build(scelte, "Master").Model!;
    }

    private static TestCase Concorrente() => Unisci(Base(), ConRevisione(Base(), 1, "Anna", Op("F1", Esito.Conforme)),
        ConRevisione(Base(), 2, "Bruno", Op("F2", Esito.NonConforme)));

    private static Esecuzione Applica(TestCase test, Dictionary<Guid, SceltaOperazione>? scelte = null) =>
        RevisioniConcorrenti.Applica(test, Assert.Single(RevisioniConcorrenti.Aperte(test)), scelte ?? new(), "Carla", T0.AddDays(20));

    private static byte[] Bytes(TestCase tc) => JsonSerializer.SerializeToUtf8Bytes(tc, JsonIo.Options);
    private static TestCase Rileggi(TestCase tc) => JsonSerializer.Deserialize<TestCase>(Bytes(tc), JsonIo.Options)!;
    private static string Json(object o) => JsonSerializer.Serialize(o, JsonIo.CompactOptions);

    private static string[] Lavoro(TestCase test) => OperationalSemantics.EnumerateOperatorWork(test)
        .GroupBy(x => x.Operatore).Select(g => $"{g.Key}:{g.Sum(x => x.Units)}").OrderBy(x => x).ToArray();
}
