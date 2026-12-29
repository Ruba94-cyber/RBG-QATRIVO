using System.Text;
using System.Text.RegularExpressions;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;
using static TestLoom.App.Tests.NavigazioneTestHelper;

namespace TestLoom.App.Tests;

/// <summary>Decisioni guidate: prima di scartare o eliminare dati l'utente legge cosa si perde e se puo' tornare indietro, e
/// quello che legge corrisponde a cio' che accade (copie nel cestino di recupero, ripristino possibile o no).</summary>
[Collection("Localization")]
public sealed class GuidaDecisioniTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_Guida_" + Guid.NewGuid().ToString("N"));
    private readonly string _localB = Path.Combine(Path.GetTempPath(), "TestLoom_GuidaB_" + Guid.NewGuid().ToString("N"));
    private readonly Func<string, string, string, string, Task<bool>>? _confirm = ConfirmService.Handler;
    private readonly string _lingua = LocalizationService.Instance.Lingua;
    private string? _titolo;
    private string? _messaggio;

    public GuidaDecisioniTests() => LocalizationService.Instance.Lingua = "it";

    public void Dispose()
    {
        ConfirmService.Handler = _confirm;
        LocalizationService.Instance.Lingua = _lingua;
        foreach (var path in new[] { _dir, _localB, FailedSaveDraftService.LocalDirectory(_dir) })
            if (Directory.Exists(path)) { try { Directory.Delete(path, true); } catch { } }
    }

    private void Rispondi(bool si) => ConfirmService.Handler = (t, m, _, _) => { _titolo = t; _messaggio = m; return Task.FromResult(si); };

    private AppState CreaStato()
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        var op = TestOperatori.Sigilla(new Operatore { Nome = "Op Master", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234") });
        state.Master.Operatori.Save(new List<Operatore> { op });
        Assert.True(state.ImpostaOperatore(op.Nome, "1234"));
        return state;
    }

    /// <summary>Questo PC salva Owner "Anna"; un secondo PC, partito dalla stessa base, salva "Bruno" (che resta sul file).</summary>
    private RecordFork CreaFork(AppState state)
    {
        state.NonConformita.Save(new NonConformita
        {
            Id = "NC-GUIDA-1", Owner = "Base", Descrizione = "KO", Severita = SeveritaAnomalia.Medium,
            StatoWorkflow = StatoAnomalia.Confermata, DataApertura = DateTime.Now
        });
        var path = state.NonConformita.FilePathOf(state.NonConformita.GetById("NC-GUIDA-1")!);
        var baseBytes = File.ReadAllBytes(path);
        var mia = state.NonConformita.GetById("NC-GUIDA-1")!.Clona();
        mia.Owner = "Anna";
        state.NonConformita.Save(mia, mia.RevisioneDati);
        File.WriteAllBytes(path, baseBytes);
        var repoB = new NonConformitaRepository(state.Paths) { RecordJournal = new DomainRecordJournalService(state.Paths, _localB, "PC-B-TEST") };
        repoB.RefreshPaths(new[] { path });
        var loro = repoB.GetById("NC-GUIDA-1")!.Clona();
        loro.Owner = "Bruno";
        repoB.Save(loro, loro.RevisioneDati);
        state.NonConformita.RefreshPaths(new[] { path });
        return Assert.Single(state.RecordJournal!.Refresh());
    }

    private static List<string> Scartate(AppState state) => DomainRecoveryService.GetAll(state.Paths).Where(r => r.VersioneScartata)
        .Select(r => Encoding.UTF8.GetString(Convert.FromBase64String(r.PayloadBase64))).ToList();

    [Fact]
    public async Task MantieniCorrente_DiceCosaSiPerde_EConservaLaVersioneScartata()
    {
        using var state = CreaStato();
        CreaFork(state);
        var vm = new ImpostazioniViewModel(state, () => { });
        Rispondi(true);

        await vm.MantieniVersioneCorrenteRecordForkCommand.ExecuteAsync(Assert.Single(vm.RecordForks));

        Assert.Matches("resta «Bruno», si perde «Anna»", _messaggio!);
        Assert.Contains(GuidaDecisioni.TitoloIndietro, _messaggio);
        Assert.Equal("Bruno", state.NonConformita.GetById("NC-GUIDA-1")!.Owner);
        Assert.Contains("Anna", Assert.Single(Scartate(state)));
        Assert.False(vm.HaDecisioniInSospeso);
    }

    [Fact]
    public async Task UsaQuestaVersione_DiceCosaSiPerde_EConservaLaVersioneSostituita()
    {
        using var state = CreaStato();
        var fork = CreaFork(state);
        var vm = new ImpostazioniViewModel(state, () => { });
        var ramo = Assert.Single(vm.RecordForks).Rami.Single(r => r.Branch.DeviceId == state.RecordJournal!.DeviceId);
        Rispondi(true);

        await vm.ApplicaRamoRecordForkCommand.ExecuteAsync(ramo);

        Assert.Matches("resta «Anna», si perde «Bruno»", _messaggio!);
        Assert.Equal("Anna", state.NonConformita.GetById("NC-GUIDA-1")!.Owner);
        Assert.Contains("Bruno", Assert.Single(Scartate(state)));
        Assert.Empty(state.RecordJournal!.OpenForks);
        Assert.Equal(2, fork.Branches.Count);
    }

    [Fact]
    public async Task ConfermaRifiutata_NonCambiaNulla()
    {
        using var state = CreaStato();
        CreaFork(state);
        var vm = new ImpostazioniViewModel(state, () => { });
        Rispondi(false);

        await vm.MantieniVersioneCorrenteRecordForkCommand.ExecuteAsync(Assert.Single(vm.RecordForks));

        Assert.NotNull(_messaggio);
        Assert.Single(state.RecordJournal!.OpenForks);
        Assert.Empty(DomainRecoveryService.GetAll(state.Paths));
        Assert.Equal(1, vm.NumeroDecisioniInSospeso);
        Assert.True(vm.MostraPassiGuidaConflitti);
    }

    [Fact]
    public async Task VersioneNonArrivata_NonVienePromessaNelCestino()
    {
        using var state = CreaStato();
        var fork = CreaFork(state);
        var locale = (string)typeof(DomainRecordJournalService).GetField("_localDirectory", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(state.RecordJournal)!;
        foreach (var dir in new[] { Path.Combine(locale, "payloads"), Path.Combine(state.Paths.Root, "_ditm", "conflicts", "records") })
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Assert.Equal(1, RecordForkResolutionService.VersioniNonArrivate(state, fork, null));
        var vm = new ImpostazioniViewModel(state, () => { });
        Rispondi(true);

        await vm.MantieniVersioneCorrenteRecordForkCommand.ExecuteAsync(Assert.Single(vm.RecordForks));

        Assert.Contains(GuidaDecisioni.ContenutoNonArrivato, _messaggio);
        Assert.Contains(GuidaDecisioni.AvvisoNonCopiate(1), _messaggio);
        Assert.Contains(GuidaDecisioni.AvvisoNonCopiate(1), vm.Messaggio);
        Assert.Empty(Scartate(state));
    }

    [Fact]
    public async Task RecordGiaEliminato_MantenereDiceCheRestaEliminato()
    {
        using var state = CreaStato();
        CreaFork(state);
        File.Delete(state.NonConformita.FilePathOf(state.NonConformita.GetById("NC-GUIDA-1")!));
        state.NonConformita.RefreshIndex();
        var vm = new ImpostazioniViewModel(state, () => { });
        Rispondi(false);

        await vm.MantieniVersioneCorrenteRecordForkCommand.ExecuteAsync(Assert.Single(vm.RecordForks));

        Assert.Contains("resta eliminato", _messaggio);
        Assert.DoesNotContain("torna modificabile", _messaggio);
        Assert.Contains("può premere «Ripristina»", _messaggio);
    }

    [Fact]
    public void TestiLunghi_NelCestinoInteri_ENelConfrontoDalPuntoDiverso()
    {
        var lungo = new string('a', 5000) + " FINE";
        var elenco = string.Join(",", Enumerable.Range(1, 60).Select(i => $"{{\"Nota\":\"voce{i}-{new string('b', 300)}-coda{i}\"}}"));
        var bytes = Encoding.UTF8.GetBytes($"{{\"Descrizione\":\"{lungo}\",\"Voci\":[{elenco}]}}");
        var testo = DomainRecoveryService.AnteprimaContenuto(new DomainRecoveryRecord
        {
            PayloadBase64 = Convert.ToBase64String(bytes), Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
        });
        Assert.Contains(" FINE", testo);
        Assert.Contains("-coda60", testo);

        Assert.Contains("PRIMO", GuidaDecisioni.Estratto(new string('x', 200) + " PRIMO", new string('x', 200) + " SECONDO"));
        Assert.Contains("SECONDO", GuidaDecisioni.Estratto(new string('x', 200) + " SECONDO", new string('x', 200) + " PRIMO"));
    }

    [Theory]
    [InlineData("R1", false)]
    [InlineData("TC-1", true)]
    [InlineData("CR-1 - Titolo", true)]
    public async Task Archivio_EliminazioneChiedeSempreConferma_EDiceSeSiRecupera(string etichetta, bool recuperabile)
    {
        using var state = CreaStato();
        state.Master.Requisiti.Save(new List<Requisito> { new() { Id = "R1", Archiviata = true } });
        state.TestCases.Save(new TestCase { Id = "TC-1" }, true);
        state.TestCases.SoftDelete(state.TestCases.GetById("TC-1")!, "Op Master");
        var cr = new ChangeRequest { Id = "CR-1", Titolo = "Titolo" };
        state.ChangeRequests.Save(cr);
        state.ChangeRequests.Archivia(cr, "Op Master");
        using var archivio = new ArchivioViewModel(state);
        Rispondi(false);

        await archivio.EliminaVoceDefinitivamenteCommand.ExecuteAsync(archivio.Voci.Single(v => v.Etichetta == etichetta));

        Assert.Contains(archivio.Voci, v => v.Etichetta == etichetta);
        Assert.Contains(recuperabile ? GuidaDecisioni.IndietroRecordEliminato : GuidaDecisioni.IndietroVoceCatalogo, _messaggio);

        // Confermando, il cestino di recupero contiene la copia solo dove il messaggio la promette.
        Rispondi(true);
        await archivio.EliminaVoceDefinitivamenteCommand.ExecuteAsync(archivio.Voci.Single(v => v.Etichetta == etichetta));
        Assert.DoesNotContain(archivio.Voci, v => v.Etichetta == etichetta);
        Assert.Equal(recuperabile ? 1 : 0, DomainRecoveryService.GetAll(state.Paths).Count);
    }

    [Fact]
    public async Task RiparaFile_ChiedeConferma_ESenzaConfermaNonTocca()
    {
        using var state = CreaStato();
        var file = Path.Combine(state.Paths.Root, "nonconformita", "NC-ROTTA.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{\"Id\":\"NC-ROTTA\",");
        var vm = new ImpostazioniViewModel(state, () => { });
        Rispondi(false);

        await vm.ProvaRiparaFileConProblemiCommand.ExecuteAsync(new FileConProblemi { Percorso = file, Errore = "x" });

        Assert.Contains("NC-ROTTA.json", _messaggio);
        Assert.Contains("Una non conformità", _messaggio);
        Assert.Equal("{\"Id\":\"NC-ROTTA\",", File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.bak"));
    }

    [Fact]
    public async Task NotificaDiConflitto_ApreLaSchedaConflitti_EAvvisoFileLaSchedaInfo()
    {
        using var state = CreaStato();
        var main = new MainViewModel(state);
        await NavigaAsync(main, "home");

        await main.ApriElementoNotificaCommand.ExecuteAsync(new NotificaApp { Tipo = "ConflittoSincronizzazione", ElementoId = "NC-1" });
        await AttendiCaricamentoAsync(main);
        var pagina = Assert.IsType<ImpostazioniViewModel>(main.CurrentPage);
        Assert.True(pagina.EGenerale);
        Assert.Equal(ImpostazioniViewModel.SchedaConflitti, pagina.SchedaGenerale);

        await main.VaiAiFileConProblemiCommand.ExecuteAsync(null);
        await AttendiCaricamentoAsync(main);
        Assert.Equal(ImpostazioniViewModel.SchedaInfo, Assert.IsType<ImpostazioniViewModel>(main.CurrentPage).SchedaGenerale);
    }

    [Fact]
    public async Task CestinoDiRecupero_VersioneScartata_SiPuoRileggereInFormaLeggibile()
    {
        using var state = CreaStato();
        CreaFork(state);
        Rispondi(true);
        var imp = new ImpostazioniViewModel(state, () => { });
        await imp.MantieniVersioneCorrenteRecordForkCommand.ExecuteAsync(Assert.Single(imp.RecordForks));

        using var vm = new RecoveryBinViewModel(state);
        var riga = Assert.Single(vm.Elementi);
        Assert.Null(riga.Contenuto);
        riga.MostraContenutoCommand.Execute(null);

        Assert.Contains("Anna", riga.Contenuto);
        Assert.DoesNotContain("{\"", riga.Contenuto);
        Assert.Contains("Versione scartata", riga.Spiegazione);
    }

    [Fact]
    public void CampiPersi_ElencaSoloLeDifferenze_ESegnalaIlNonConfrontabile()
    {
        byte[] B(string s) => Encoding.UTF8.GetBytes(s);
        var testo = GuidaDecisioni.CampiPersi(RecordMergeKind.Generico, B("{\"Nome\":\"Radar\",\"Note\":\"\"}"), B("{\"Nome\":\"Radar\",\"Note\":\"da rivedere\"}"));
        Assert.Contains("resta «(vuoto)», si perde «da rivedere»", testo);
        Assert.DoesNotContain("Radar", testo);
        Assert.Equal(GuidaDecisioni.NonConfrontabile, GuidaDecisioni.CampiPersi(RecordMergeKind.Generico, B("{"), B("{}")));
    }

    /// <summary>I testi delle decisioni non usano gergo tecnico, in nessuna lingua.</summary>
    [Theory]
    [InlineData("it")]
    [InlineData("en")]
    [InlineData("fr")]
    public void TestiDelleDecisioni_SenzaGergo(string lingua)
    {
        LocalizationService.Instance.Lingua = lingua;
        var chiavi = new[]
        {
            "ImpConflittiPostazioniNota", "ImpConflittiCataloghiNota", "ForkSyncDescrizione", "ForkSyncNessuno", "ForkRiepilogoFmt",
            "ForkAttesaParzialeFmt", "ForkParzialeConfermaTitolo", "ForkParzialeConfermaBodyFmt", "ForkParzialeSi", "ForkRecoveryMancanteFmt",
            "ForkRamoMancanteAssenteFmt", "ForkRamoMancanteNonValidoFmt", "RecordForkRiepilogoFmt", "RecordForkBloccatoMsg",
            "RecordForkAzioneEliminaTesto", "RecordForkAzioneSalvaTesto", "MasterConflittoAzioneEliminaTesto", "MasterConflittoAzioneUsaTesto",
            "MasterConflittoSceltaEliminataMsg", "MasterConflittoSceltaVersioneMsg", "MergeTitolo", "MergeIstruzioni", "MergeApplica",
            "MergeSoloMaster", "MergeAnnullato", "MergeMasterPronto", "NotificaConflittoTitolo", "NotificaConflittoBodyFmt",
            "SvuotaArchivioMessaggioConfermaFmt", "ArchivioEliminaNcAvvisoFmt", "EliminaAnomaliaConfermaBody", "NavRecovery"
        };
        foreach (var k in chiavi)
        {
            var testo = LocalizationService.Instance.Traduci(k);
            Assert.NotEqual(k, testo);
            Assert.False(Regex.IsMatch(testo, @"\b(fork|merge|journal|recovery-bin|overwrite|rami|branch(es)?|tombstone|workspace)\b", RegexOptions.IgnoreCase), $"{lingua}/{k}: {testo}");
        }
    }
}
