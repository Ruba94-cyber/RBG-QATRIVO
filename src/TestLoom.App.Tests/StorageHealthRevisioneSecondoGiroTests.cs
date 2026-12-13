using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// Revisione di secondo giro, punti 6 e 11: note di incidente con RequiresMaster/passi/dettagli localizzati (it/en/fr), baseline accettata solo con
/// OneDrive fermo e file chiave idratati, riga "richiede attenzione" per la coda locale.
/// </summary>
[Collection("SharedGuardStatics")]
public sealed class StorageHealthRevisioneSecondoGiroTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "TestLoom_HealthSG_" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _local;
    private readonly DataPaths _paths;
    private readonly List<StorageHealthService> _servizi = new();

    public StorageHealthRevisioneSecondoGiroTests()
    {
        _root = Path.Combine(_base, "shared"); _local = Path.Combine(_base, "local");
        Directory.CreateDirectory(_root); Directory.CreateDirectory(_local);
        _paths = new DataPaths(_root);
        _paths.EnsureStructure();
        SharedWorkflowTransactionGuard.Osservatore = new LockLeaseObservationTracker();
    }

    public void Dispose()
    {
        foreach (var s in _servizi) s.Dispose();
        OneDriveSyncGate.AzzeraTutto();
        SharedWorkflowTransactionGuard.Osservatore = new LockLeaseObservationTracker();
        try
        {
            foreach (var f in Directory.EnumerateFiles(_base, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_base, true);
        }
        catch { }
    }

    private StorageHealthService Crea(Func<StorageHealthSource?>? source = null)
    {
        var s = new StorageHealthService(source ?? (() => new StorageHealthSource(_root)),
            new StorageHealthOptions { LocalBaseDirectory = _local, CatalogRefresh = TimeSpan.Zero, MissingKeySpacing = TimeSpan.Zero, MissingKeyRecheckDelay = TimeSpan.Zero });
        _servizi.Add(s);
        return s;
    }

    private void ScriviChiavi()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(WorkspaceIdentityService.SharedIdFile(_paths))!);
        File.WriteAllText(_paths.VersionManifestFile, "{}");
        File.WriteAllText(WorkspaceIdentityService.SharedIdFile(_paths), JsonSerializer.Serialize(new { WorkspaceId = Guid.NewGuid() }));
        new MasterDataRepository<Operatore>(_paths.OperatoriFile).Save(new List<Operatore> { new() { Nome = "Admin", Ruolo = RuoloOperatore.Master } });
    }

    private async Task<StorageHealthService> ServizioNonVerificabile()
    {
        ScriviChiavi();
        var s = Crea();
        await s.RunAsync("test");
        File.Delete(WorkspaceIdentityService.SharedIdFile(_paths));
        for (var i = 0; i < 3; i++) await s.RunAsync("test");
        Assert.Equal(SharedRootCondition.NotVerifiable, s.Latest.RootCondition);
        return s;
    }

    // ------------------------------------------------------------------ punto 11

    [Fact]
    public async Task P11_Baseline_NonAccettataConOneDriveNonAllineato_AccettataQuandoIlGateSiScioglie()
    {
        var s = await ServizioNonVerificabile();
        OneDriveSyncGate.Blocca(_root, "sincronizzazione in corso");

        var rifiutata = await s.AcceptNewBaselineAsync("Mario", () => true);

        Assert.False(rifiutata.Accepted);
        Assert.Contains("sincronizzazione in corso", rifiutata.Message);
        Assert.Contains("OneDrive", rifiutata.Message);

        OneDriveSyncGate.Sblocca(_root);
        var accettata = await s.AcceptNewBaselineAsync("Mario", () => true);
        Assert.True(accettata.Accepted, accettata.Message);
    }

    [Fact]
    public async Task P11_Baseline_NonAccettataSeUnFileChiaveEUnPlaceholderNonIdratato()
    {
        var s = await ServizioNonVerificabile();
        File.SetAttributes(_paths.VersionManifestFile, FileAttributes.Offline);

        var rifiutata = await s.AcceptNewBaselineAsync("Mario", () => true);

        Assert.False(rifiutata.Accepted);
        Assert.Contains("version-manifest.json", rifiutata.Message);

        File.SetAttributes(_paths.VersionManifestFile, FileAttributes.Normal);
        Assert.True((await s.AcceptNewBaselineAsync("Mario", () => true)).Accepted);
    }

    [Fact]
    public async Task P11_MessaggiBaseline_SonoLocalizzati()
    {
        var s = await ServizioNonVerificabile();
        var loc = LocalizationService.Instance; var orig = loc.Lingua;
        try
        {
            loc.Lingua = "fr";
            var r = await s.AcceptNewBaselineAsync("Mario", () => false);
            Assert.Equal(loc.Traduci("SaluteBaselineSoloMaster"), r.Message);
            Assert.Contains("Master", r.Message);
            Assert.DoesNotContain("riservata", r.Message);
            loc.Lingua = "en";
            Assert.Equal("action reserved to a Master", (await s.AcceptNewBaselineAsync("Mario", () => false)).Message);
        }
        finally { loc.Lingua = orig; }
    }

    // ------------------------------------------------------------------ punto 6

    private static IncidentNotice NotaMaster() => new(Guid.NewGuid(), "Anna", "PC-ANNA", DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, "Partial",
        "stato misto: 1 file alla versione precedente, 1 allo stato finale, 0 diversi o illeggibili", true,
        RequiresMaster: true,
        Steps: ["KeepOpenUntilQueueEmpty", "DoNotShutDown", "RecoverDraft", "ContactMaster", "ExportDiagnostics"],
        Reason: "osservazione-immutata", DetailKey: "TxDetStatoMistoFmt", DetailArgs: ["1", "1", "0"]);

    [Theory]
    [InlineData("it", "stato misto: 1 file alla versione precedente", "Avvisa un Master")]
    [InlineData("en", "mixed state: 1 files at the previous version", "Tell a Master")]
    [InlineData("fr", "état mixte : 1 fichiers à la version précédente", "Prévenez un Master")]
    public void P6_GuidaIncidente_MostraPassiDettaglioEMasterNellaLinguaCorrente(string lingua, string dettaglio, string passoMaster)
    {
        var loc = LocalizationService.Instance; var orig = loc.Lingua;
        try
        {
            loc.Lingua = lingua;
            var snap = StorageHealthSnapshot.Unchecked with { IncidentNotices = [NotaMaster()] };

            var testo = StorageHealthText.IncidentGuide(snap);

            Assert.Contains(dettaglio, testo);
            Assert.Contains(passoMaster, testo);                                       // ContactMaster propagato e localizzato
            Assert.Contains(loc.Traduci("IncidenteRichiedeMaster"), testo);
            Assert.Contains(loc.Traduci("IncidenteMotivo_osservazione-immutata"), testo);
            Assert.DoesNotContain("IncidenteStep_", testo);                             // nessuna chiave grezza
            Assert.DoesNotContain("TxDet", testo);
            if (lingua != "it") Assert.DoesNotContain("stato misto", testo);            // niente italiano residuo
        }
        finally { loc.Lingua = orig; }
    }

    [Fact]
    public void P6_NotaSenzaChiaveEPassi_LegacyUsaIlDettaglioItalianoEIQuattroPassiGenerali()
    {
        var vecchia = new IncidentNotice(Guid.NewGuid(), "A", "B", DateTime.UtcNow, DateTime.UtcNow, "AbortedProven", "testo italiano originale", true);
        var snap = StorageHealthSnapshot.Unchecked with { IncidentNotices = [vecchia] };

        var testo = StorageHealthText.IncidentGuide(snap);

        Assert.Contains("testo italiano originale", testo);
        Assert.Contains(LocalizationService.Instance.Traduci("IncidenteGuida2Passo4"), testo);
        Assert.DoesNotContain(LocalizationService.Instance.Traduci("IncidenteRichiedeMaster"), testo);
    }

    [Fact]
    public void P6_ServizioNote_PropagaRequiresMasterPassiEDettaglioNelRecord()
    {
        var own = DeviceIdentityService.GetOrCreate();
        var id = Guid.NewGuid();
        var dir = Path.Combine(_root, "_ditm", "incident-notices", IncidentNoticeService.SafeDeviceDir(own));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, $"{id:N}.json"), JsonSerializer.SerializeToUtf8Bytes(new IncidentNoticeFile
        {
            Id = id, DeviceId = own, OperatorName = "Anna", MachineName = "PC-ANNA", StartedUtc = DateTime.UtcNow, ResolvedUtc = DateTime.UtcNow,
            Outcome = "Partial", Detail = "x", Reason = "prova", RequiresMaster = true,
            RecommendedSteps = ["DoNotShutDown", "ContactMaster"], DetailKey = "TxDetStatoMistoFmt", DetailArgs = ["2", "1", "0"]
        }, JsonIo.Options));

        var n = Assert.Single(IncidentNoticeService.UnreadForThisDevice(_root, Path.Combine(_local, "incident-read")));

        Assert.True(n.RequiresMaster);                                  // prima del fix scartato dal record
        Assert.Equal(["DoNotShutDown", "ContactMaster"], n.Steps);
        Assert.Equal("TxDetStatoMistoFmt", n.DetailKey);
        Assert.Equal(["2", "1", "0"], n.DetailArgs);
        Assert.Equal("prova", n.Reason);
    }

    [Fact]
    public void P6_StatoMistoNonRipristinabile_ScriveLaNotaConChiaveDiLocalizzazioneEMaster()
    {
        using var env = new ChaosEnv(961, 1);
        env.SeedForeignLedger();
        var id = ChaosCrashTests.Fabricate(env, "afterCapture2");
        env.MakeOwnerForeign(id, 30);
        var marker = env.ReadMarker(id);
        foreach (var e in marker.Entries!) e.BeforeImageBase64 = null;     // nessuna before-image: non ripristinabile
        env.WriteMarker(marker);

        env.DriveGuardUntilClear(125);

        var nota = Path.Combine(env.Root, "_ditm", "incident-notices", IncidentNoticeService.SafeDeviceDir(ChaosEnv.Foreign), $"{id:N}.json");
        var n = JsonSerializer.Deserialize<IncidentNoticeFile>(File.ReadAllBytes(nota), JsonIo.Options)!;
        Assert.True(n.RequiresMaster);
        Assert.Contains("ContactMaster", n.RecommendedSteps);
        Assert.Equal("TxDetNonRipristinabileMaster", n.DetailKey);
        Assert.False(string.IsNullOrWhiteSpace(n.Reason));
    }

    [Fact]
    public void P6_TuttiIPassiLeEtichetteEiDettagli_HannoLeTreLingue_ConSegnapostoCoerenti()
    {
        var chiavi = new List<string>();
        foreach (var passo in new[] { "KeepOpenUntilQueueEmpty", "DoNotShutDown", "RecoverDraft", "ContactMaster", "ExportDiagnostics" }) chiavi.Add("IncidenteStep_" + passo);
        foreach (var esito in Enum.GetNames<ForeignTransactionOutcome>()) chiavi.Add("IncidenteEsito_" + esito);
        chiavi.AddRange(["IncidenteMotivo_prova", "IncidenteMotivo_osservazione-immutata", "IncidenteMotivo_ripristino-before-image",
            "TxDetChiusaDalProprietarioFmt", "TxDetSenzaProve", "TxDetNessunFile", "TxDetAbortedProvenFmt", "TxDetAppliedFullyFmt", "TxDetStatoMistoFmt",
            "TxDetRipristinatiFmt", "TxDetNonRipristinabileMaster", "TxRinvioSyncFmt", "TxRinvioMarkerRecenteFmt", "TxSyncHandshake", "TxSyncPendenteFmt",
            "TxSyncCodaFmt", "TxMarkerAttesaIdratazione", "TxMarkerPlaceholder", "SaluteDiagRipristinaTx", "TxRipChiuso", "TxRipMarkerVivo",
            "SaluteBaselineSoloMaster", "SaluteBaselineSyncNonAllineataFmt", "SaluteBaselineNonIdratatiFmt", "SessioneScadutaServeOnline",
            "SaluteModificheAttenzione", "SaluteModificheAttenzioneFmt"]);
        var loc = LocalizationService.Instance; var orig = loc.Lingua;
        try
        {
            foreach (var k in chiavi)
            {
                var pronti = new Dictionary<string, string>();
                foreach (var l in new[] { "it", "en", "fr" })
                {
                    loc.Lingua = l;
                    var t = loc.Traduci(k);
                    Assert.False(string.IsNullOrWhiteSpace(t), $"{k} [{l}] mancante");
                    Assert.NotEqual(k, t);
                    pronti[l] = t;
                }
                for (var i = 0; i < 4; i++)
                    Assert.True(pronti["it"].Contains("{" + i + "}") == pronti["en"].Contains("{" + i + "}") &&
                                pronti["it"].Contains("{" + i + "}") == pronti["fr"].Contains("{" + i + "}"), $"{k}: segnaposto {{{i}}} incoerente");
            }
        }
        finally { loc.Lingua = orig; }
    }

    // ------------------------------------------------------------------ punto 7 (health)

    [Fact]
    public async Task P7_Health_ContaLeModificheCheRichiedonoAttenzione_ELeMostraNelleRighe()
    {
        var s = Crea(() => new StorageHealthSource(_root, PendingChangesNeedingAttention: () => 3));
        var snap = await s.RunAsync("test");

        Assert.Equal(3, snap.PendingChangesNeedAttention);
        Assert.Contains(StorageHealthText.Rows(snap), r => r.Label == LocalizationService.Instance.Traduci("SaluteModificheAttenzione") && r.Value.Contains("3"));
    }
}
