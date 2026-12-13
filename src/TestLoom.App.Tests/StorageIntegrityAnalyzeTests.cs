using TestLoom.App.Services;

namespace TestLoom.App.Tests;

public class StorageIntegrityAnalyzeTests
{
    private static IntegrityFinding[] Of(IntegrityReport r, string code) => r.Findings.Where(f => f.Code == code).ToArray();

    [Fact]
    public void CartellaPulita_NonHaFindingSopraInfo()
    {
        using var t = new StorageIntegrityTestFolder();
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.DoesNotContain(r.Findings, f => f.Severity >= IntegritySeverity.Warning);
        Assert.Equal(2, r.Counters["testcases.test"]);
        Assert.Contains(r.Areas, a => a.Area == "testcases" && a.JsonValid == 2);
    }

    [Fact]
    public void JsonTroncatoEVuoto_VengonoClassificati_SenzaRiparazioneAutomatica()
    {
        using var t = new StorageIntegrityTestFolder();
        t.Write("testcases/X/testcase_T-AA-0003.json", "{\"Uid\":\"33333333-3333-3333-3333-333333333333\",\"Id\":\"T-AA-0003\",\"Veic");
        t.Write("testcases/X/testcase_T-AA-0004.json", "");
        t.Write("testcases/X/testcase_T-AA-0005.json", "{\"Uid\": nope}");
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.Single(Of(r, "JSON_TRUNCATED"));
        Assert.Single(Of(r, "JSON_EMPTY"));
        Assert.Single(Of(r, "JSON_INVALID"));
        Assert.All(r.Findings.Where(f => f.Code.StartsWith("JSON_")), f => Assert.False(f.IsSafeAuto));
        Assert.Equal(IntegritySeverity.Error, r.MaxSeverity);
    }

    [Fact]
    public void Tombstone_ContatoMaNonEErrore()
    {
        using var t = new StorageIntegrityTestFolder();
        t.Write("testcases/X/testcase_T-AA-0009.json", "{\"Uid\":\"99999999-9999-9999-9999-999999999999\",\"Id\":\"T-AA-0009\",\"_ditmDeleted\":true}");
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.Equal(1, r.Areas.Single(a => a.Area == "testcases").Tombstones);
        Assert.DoesNotContain(r.Findings, f => f.Severity >= IntegritySeverity.Warning);
    }

    [Fact]
    public void CopieDiConflitto_IdenticaSicura_DiversaRevisioneManuale()
    {
        using var t = new StorageIntegrityTestFolder();
        var orig = File.ReadAllText(t.P("testcases/X/testcase_T-AA-0001.json"));
        t.Write("testcases/X/testcase_T-AA-0001-DESKTOP-ABC.json", orig);
        t.Write("testcases/X/testcase_T-AA-0002-LAPTOP.json", "{\"Uid\":\"22222222-2222-2222-2222-222222222222\",\"Id\":\"T-AA-0002\",\"x\":1}");
        t.Write("nonconformita/nc_NC-0001 (1).json", File.ReadAllText(t.P("nonconformita/nc_NC-0001.json")));
        t.Write("segnalazioni/old conflict copy.json", "{}");
        var r = StorageIntegrityService.Analyze(t.Root);
        var c = Of(r, "CONFLICT_COPY");
        Assert.Equal(4, c.Length);
        Assert.True(c.Single(f => f.Path.EndsWith("T-AA-0001-DESKTOP-ABC.json")).IsSafeAuto);
        Assert.True(c.Single(f => f.Path.EndsWith("NC-0001 (1).json")).IsSafeAuto);
        Assert.False(c.Single(f => f.Path.EndsWith("T-AA-0002-LAPTOP.json")).IsSafeAuto);
        Assert.Equal(RepairKind.ManualReview, c.Single(f => f.Path.EndsWith("T-AA-0002-LAPTOP.json")).ProposedRepair.Kind);
        Assert.False(c.Single(f => f.Path.EndsWith("old conflict copy.json")).IsSafeAuto);
    }

    [Fact]
    public void IdLegittimiConTrattino_NonSonoConflitti()
    {
        using var t = new StorageIntegrityTestFolder();
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.Empty(Of(r, "CONFLICT_COPY"));
    }

    [Fact]
    public void FileTemporanei_VecchiSicuri_RecentiNo()
    {
        using var t = new StorageIntegrityTestFolder();
        t.Write("testcases/X/testcase_T-AA-0001.json.tmp1a2b3c4d", "{");
        t.Write("_ditm/.testloom-write-probe", "x");
        t.Write("nonconformita/nc_new.tmp", "{");
        t.MakeOld("testcases/X/testcase_T-AA-0001.json.tmp1a2b3c4d", TimeSpan.FromHours(5));
        t.MakeOld("_ditm/.testloom-write-probe", TimeSpan.FromHours(5));
        var r = StorageIntegrityService.Analyze(t.Root);
        var f = Of(r, "TEMP_FILE");
        Assert.Equal(3, f.Length);
        Assert.Equal(2, f.Count(x => x.IsSafeAuto));
        Assert.False(f.Single(x => x.Path.EndsWith("nc_new.tmp")).IsSafeAuto);
    }

    [Fact]
    public void MarkerV1_Scaduto_NonDimostrabile_RevisioneManuale()
    {
        using var t = new StorageIntegrityTestFolder();
        t.WriteMarker(Guid.NewGuid(), schema: 0);
        var r = StorageIntegrityService.Analyze(t.Root);
        var m = Assert.Single(Of(r, "MARKER_ORPHAN"));
        Assert.False(m.IsSafeAuto);
        Assert.Equal(RepairKind.ManualReview, m.ProposedRepair.Kind);
        Assert.Contains("v1", m.Description);
    }

    [Fact]
    public void MarkerV2_AbortitoDimostrato_EQuarantenabile_PartialECritico()
    {
        using var t = new StorageIntegrityTestFolder();
        var tcRel = "testcases/X/testcase_T-AA-0001.json";
        t.WriteMarker(Guid.NewGuid(), 2, "Active", new()
        {
            new() { RelativePath = tcRel, Existed = true, BeforeSha256 = t.Sha(tcRel), ExpectedSha256 = "FFFF" }
        });
        t.WriteMarker(Guid.NewGuid(), 2, "Active", new()
        {
            new() { RelativePath = tcRel, Existed = true, BeforeSha256 = t.Sha(tcRel), ExpectedSha256 = "FFFF" },
            new() { RelativePath = "testcases/X/testcase_T-AA-0002.json", Existed = true, BeforeSha256 = "0000", ExpectedSha256 = t.Sha("testcases/X/testcase_T-AA-0002.json") }
        });
        var r = StorageIntegrityService.Analyze(t.Root);
        var m = Of(r, "MARKER_ORPHAN");
        Assert.Equal(2, m.Length);
        Assert.Single(m, x => x.IsSafeAuto && x.ProposedRepair.Kind == RepairKind.RemoveMarker && x.Severity == IntegritySeverity.Warning);
        Assert.Single(m, x => !x.IsSafeAuto && x.Severity == IntegritySeverity.Critical);
    }

    [Fact]
    public void MarkerAttivoEntroLease_SoloInfo()
    {
        using var t = new StorageIntegrityTestFolder();
        var m = t.WriteMarker(Guid.NewGuid(), 2, "Active", new());
        m.HeartbeatUtc = DateTime.UtcNow;
        t.Write($"_ditm/transactions/{m.Id:N}.pending.json", System.Text.Json.JsonSerializer.Serialize(m, JsonIo.Options));
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.Equal(IntegritySeverity.Info, Assert.Single(Of(r, "MARKER_ACTIVE")).Severity);
        Assert.Empty(Of(r, "MARKER_ORPHAN"));
    }

    [Fact]
    public void MarkerConRicevutaNelLedger_EResiduoSicuro()
    {
        using var t = new StorageIntegrityTestFolder();
        var id = Guid.NewGuid();
        t.WriteMarker(id, 0);
        File.AppendAllText(t.P($"_ditm/transactions/committed/{StorageIntegrityTestFolder.Device}/current.ndjson"), StorageIntegrityTestFolder.Receipt(id) + "\n");
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.True(Assert.Single(Of(r, "MARKER_ORPHAN")).IsSafeAuto);
    }

    [Fact]
    public void CodaNdjsonTroncata_Current_Sicura_SegmentoNo()
    {
        using var t = new StorageIntegrityTestFolder();
        var cur = $"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/current.ndjson";
        File.AppendAllText(t.P(cur), "{\"SchemaVersion\":1,\"BatchId\":\"x\",\"DeviceSeq");
        t.Write($"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/segment-00000000000000000001-00000000000000000001-ab.ndjson",
            StorageIntegrityTestFolder.BatchLine(1) + "\n{\"trunc");
        var r = StorageIntegrityService.Analyze(t.Root);
        var tails = Of(r, "NDJSON_TAIL");
        Assert.Equal(2, tails.Length);
        Assert.True(tails.Single(f => f.Path.EndsWith("current.ndjson")).IsSafeAuto);
        Assert.Equal(RepairKind.TruncateTail, tails.Single(f => f.Path.EndsWith("current.ndjson")).ProposedRepair.Kind);
        Assert.False(tails.Single(f => f.Path.Contains("segment-")).IsSafeAuto);
    }

    [Fact]
    public void RigaIntermediaNonValida_NonSiTronca()
    {
        using var t = new StorageIntegrityTestFolder();
        var cur = $"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/current.ndjson";
        t.Write(cur, StorageIntegrityTestFolder.BatchLine(1) + "\n{rotta\n" + StorageIntegrityTestFolder.BatchLine(3) + "\n{coda");
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.Single(Of(r, "NDJSON_BAD_LINE"));
        Assert.All(Of(r, "NDJSON_TAIL"), f => Assert.False(f.IsSafeAuto));
    }

    [Fact]
    public void LedgerMancante_Segnalato()
    {
        using var t = new StorageIntegrityTestFolder(withLedger: false);
        var r = StorageIntegrityService.Analyze(t.Root);
        var f = Assert.Single(Of(r, "LEDGER_DIR_MISSING"));
        Assert.Equal(IntegritySeverity.Error, f.Severity);
        Assert.False(f.IsSafeAuto);
    }

    [Fact]
    public void RiferimentoPendenteNcCrSegnalazione_Segnalato()
    {
        using var t = new StorageIntegrityTestFolder();
        t.Write("nonconformita/nc_NC-0002.json", "{\"Uid\":\"aaaaaaaa-0000-0000-0000-000000000002\",\"Id\":\"NC-0002\",\"TestCaseId\":\"T-ZZ-9999\"}");
        t.Write("change-requests/cr_CR-2026-0002.json", "{\"Uid\":\"bbbbbbbb-0000-0000-0000-000000000002\",\"Id\":\"CR-2026-0002\",\"Revisioni\":[{\"TestValidazioneId\":\"T-QQ-1\"}]}");
        t.Write("segnalazioni/segnalazione_" + "d".PadRight(32, 'd') + ".json", "{\"Uid\":\"dddddddd-dddd-dddd-dddd-dddddddddddd\",\"TestId\":\"T-AA-0001\",\"TestUid\":\"deadbeef-0000-0000-0000-000000000000\"}");
        var r = StorageIntegrityService.Analyze(t.Root);
        var d = Of(r, "DANGLING_REF");
        Assert.Equal(3, d.Length);
        Assert.Contains(d, f => f.Description.Contains("NC NC-0002") && f.Description.Contains("T-ZZ-9999"));
        Assert.All(d, f => Assert.False(f.IsSafeAuto));
    }

    [Fact]
    public void TestNelCestino_NonEPendente()
    {
        using var t = new StorageIntegrityTestFolder();
        t.Write("cestino/testcase_T-DEL-0001.json", "{\"Uid\":\"44444444-4444-4444-4444-444444444444\",\"Id\":\"T-DEL-0001\"}");
        t.Write("nonconformita/nc_NC-0003.json", "{\"Uid\":\"aaaaaaaa-0000-0000-0000-000000000003\",\"Id\":\"NC-0003\",\"TestCaseId\":\"T-DEL-0001\"}");
        Assert.Empty(Of(StorageIntegrityService.Analyze(t.Root), "DANGLING_REF"));
    }

    [Fact]
    public void UidDuplicati_Segnalati_SenzaRiparazione()
    {
        using var t = new StorageIntegrityTestFolder();
        t.AddTest("T-AA-0001", Guid.Parse("11111111-1111-1111-1111-111111111111"), componente: "Y");
        var r = StorageIntegrityService.Analyze(t.Root);
        var f = Assert.Single(Of(r, "DUP_UID"));
        Assert.False(f.IsSafeAuto);
    }

    [Fact]
    public void BucoNelJournalMaster_EContinuitaConCheckpoint()
    {
        using var t = new StorageIntegrityTestFolder();
        var cur = $"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/current.ndjson";
        t.Write(cur, StorageIntegrityTestFolder.BatchLine(1) + "\n" + StorageIntegrityTestFolder.BatchLine(4) + "\n");
        var r = StorageIntegrityService.Analyze(t.Root);
        var g = Assert.Single(Of(r, "JOURNAL_GAP"));
        Assert.Equal(IntegritySeverity.Critical, g.Severity);
        Assert.Contains("2-3", g.Description);
        // senza checkpoint che parte da 1 mancante: journal che inizia da 3
        t.Write(cur, StorageIntegrityTestFolder.BatchLine(3) + "\n");
        Assert.Contains("1-2", Assert.Single(Of(StorageIntegrityService.Analyze(t.Root), "JOURNAL_GAP")).Description);
    }

    [Fact]
    public void ShardCheckpointMancanteOAlterato_Critico()
    {
        using var t = new StorageIntegrityTestFolder();
        var dir = $"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/checkpoint";
        t.Write(dir + "/gen-a-shard-00.json.gz", "not really gzip");
        var manifest = new
        {
            SchemaVersion = 1, DeviceId = StorageIntegrityTestFolder.Device,
            Current = new
            {
                GenerationId = Guid.NewGuid(), CoveredThroughDeviceSequence = 0L, CreatedUtc = DateTime.UtcNow,
                Shards = new Dictionary<int, object>
                {
                    [0] = new { FileName = "gen-a-shard-00.json.gz", Sha256 = "00AA", Length = 5 },
                    [1] = new { FileName = "gen-a-shard-01.json.gz", Sha256 = "00BB", Length = 5 }
                }
            }
        };
        t.Write(dir + "/manifest.json", System.Text.Json.JsonSerializer.Serialize(manifest));
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.Single(Of(r, "CHECKPOINT_SHARD_HASH"));
        Assert.Single(Of(r, "CHECKPOINT_SHARD_MISSING"));
    }

    [Fact]
    public void RecoveryBinVecchio_Segnalato_ManifestVersioneIncompatibile()
    {
        using var t = new StorageIntegrityTestFolder();
        t.Write("recovery-bin/testcase/20250101/recovery_x.json", "{}");
        t.MakeOld("recovery-bin/testcase/20250101/recovery_x.json", TimeSpan.FromDays(90));
        t.Write("version-manifest.json", """{"ManifestSchema":1,"VersioneCorrente":"99.0.0","VersioneMinima":"99.0.0","SchemaDatiMassimo":99}""");
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.Single(Of(r, "RECOVERY_BIN_STALE"));
        Assert.Single(Of(r, "VERSION_SCHEMA_NEWER"));
        Assert.Single(Of(r, "VERSION_MINIMUM_ABOVE_TOOL"));
    }

    [Fact]
    public void Operatori_ContatiMaNessunSegretoNelReport()
    {
        using var t = new StorageIntegrityTestFolder();
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            Nome = "Mario Rossi", Ruolo = "Master", Disattivo = false, SigilloRuolo = "SEAL-SECRET-123",
            PinHash = "PINHASH-SECRET-456", PinCifrato = "PINCIPHER-789", RecoveryCodeHash = "RECOVERY-SECRET-000"
        });
        t.Write($"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/current.ndjson",
            StorageIntegrityTestFolder.BatchLine(1, "operatori", payload) + "\n");
        var r = StorageIntegrityService.Analyze(t.Root);
        Assert.Equal(1, r.Counters["operatori.attivi"]);
        Assert.Equal(1, r.Counters["operatori.master_attivi"]);
        Assert.Equal(1, r.Counters["operatori.con_pin"]);
        var all = IntegrityReportWriter.ToJson(r) + IntegrityReportWriter.ToMarkdown(r);
        foreach (var secret in new[] { "SEAL-SECRET", "PINHASH-SECRET", "PINCIPHER", "RECOVERY-SECRET", "Mario Rossi" })
            Assert.DoesNotContain(secret, all);
    }

    [Fact]
    public void OperatoriAssenti_Segnalati()
    {
        using var t = new StorageIntegrityTestFolder();
        t.Write($"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/current.ndjson", StorageIntegrityTestFolder.BatchLine(1) + "\n");
        Assert.Single(Of(StorageIntegrityService.Analyze(t.Root), "OPERATORS_MISSING"));
    }

    [Fact]
    public void Redactor_OscuraPinTokenESigilli_MantieneHashDiIntegrita()
    {
        var json = IntegrityRedactor.RedactJson("""{"PinHash":"abc","TokenOffuscato":"zzz","Sigillo":"s","Nome":"ok","Sha256":"KEEP","Nested":{"RecoveryCodeCifrato":"r"}}""");
        Assert.DoesNotContain("abc", json);
        Assert.DoesNotContain("zzz", json);
        Assert.DoesNotContain("\"r\"", json);
        Assert.Contains("KEEP", json);
        Assert.Contains("ok", json);
    }
}
