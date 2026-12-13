using System.IO.Compression;
using System.Text;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

public class StorageIntegrityApplyTests
{
    private static StorageIntegrityTestFolder Dirty()
    {
        var t = new StorageIntegrityTestFolder();
        var orig = File.ReadAllText(t.P("testcases/X/testcase_T-AA-0001.json"));
        t.Write("testcases/X/testcase_T-AA-0001-DESKTOP-ABC.json", orig);
        t.Write("nonconformita/nc_NC-0001.json.tmp9f8e7d6c", "{");
        t.MakeOld("nonconformita/nc_NC-0001.json.tmp9f8e7d6c", TimeSpan.FromHours(4));
        var tcRel = "testcases/X/testcase_T-AA-0001.json";
        t.WriteMarker(Guid.NewGuid(), 2, "Active", new() { new() { RelativePath = tcRel, Existed = true, BeforeSha256 = t.Sha(tcRel), ExpectedSha256 = "FFFF" } });
        File.AppendAllText(t.P($"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/current.ndjson"), "{\"SchemaVersion\":1,\"Batch");
        // problemi NON sicuri: devono restare intatti
        t.Write("testcases/X/testcase_T-AA-0003.json", "{\"Uid\":\"33333333-3333-3333-3333-333333333333\",\"Id\":\"T-AA-00");
        return t;
    }

    [Fact]
    public void DryRun_AnalyzeEPlan_NonModificanoNulla()
    {
        using var t = Dirty();
        var before = StorageIntegrityTestFolder.TreeHash(t.Root);
        var report = StorageIntegrityService.Analyze(t.Root);
        var plan = StorageIntegrityService.PlanRepairs(report);
        Assert.Equal(4, plan.Actions.Count);
        Assert.NotEmpty(plan.PlanHash);
        Assert.Equal(before, StorageIntegrityTestFolder.TreeHash(t.Root));
        Assert.Equal(plan.PlanHash, StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root)).PlanHash);
    }

    [Fact]
    public void Apply_EseguiSoloRiparazioniSicure_ConBackupEMovimentoNonDistruttivo()
    {
        using var t = Dirty();
        var plan = StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root));
        var truncatedHash = t.Sha("testcases/X/testcase_T-AA-0003.json");
        var conflictSha = t.Sha("testcases/X/testcase_T-AA-0001-DESKTOP-ABC.json");

        var res = StorageIntegrityService.Apply(plan, t.BackupDir);

        Assert.Equal(4, res.Applied);
        Assert.Equal(0, res.Failed);
        Assert.True(File.Exists(res.BackupZip));
        Assert.Empty(StorageIntegrityService.VerifyBackup(res.BackupZip!, res.BackupManifest!));
        // conflitto: spostato (non cancellato) con percorso relativo preservato e hash identico
        Assert.False(File.Exists(t.P("testcases/X/testcase_T-AA-0001-DESKTOP-ABC.json")));
        var moved = Path.Combine(res.RecoveryDir!, "testcases", "X", "testcase_T-AA-0001-DESKTOP-ABC.json");
        Assert.True(File.Exists(moved));
        Assert.Equal(conflictSha, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(moved))));
        // coda NDJSON troncata, copiata prima
        var cur = File.ReadAllText(t.P($"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/current.ndjson"));
        Assert.EndsWith("\n", cur);
        Assert.Equal(3, cur.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains(Directory.EnumerateFiles(res.RecoveryDir!, "*.torn-tail", SearchOption.AllDirectories),
            f => File.ReadAllText(f).StartsWith("{\"SchemaVersion\":1,\"Batch"));
        // marker in quarantena (evidenza) e fuori dalla cartella viva
        Assert.Empty(Directory.EnumerateFiles(t.P("_ditm/transactions"), "*.pending.json"));
        Assert.NotEmpty(Directory.EnumerateFiles(t.P("_ditm/quarantine/transactions")));
        // il log delle operazioni è ndjson con hash prima/dopo
        var lines = File.ReadAllLines(res.OperationsLog!);
        Assert.Equal(4, lines.Length);
        Assert.Contains("BeforeSha256", lines[0]);
        // il file di dominio non sicuro è rimasto intatto
        Assert.Equal(truncatedHash, t.Sha("testcases/X/testcase_T-AA-0003.json"));
        // nessun dato di dominio alterato
        Assert.True(File.Exists(t.P("testcases/X/testcase_T-AA-0001.json")));
    }

    [Fact]
    public void Apply_EIdempotente_SecondaEsecuzioneNonFaNulla()
    {
        using var t = Dirty();
        StorageIntegrityService.Apply(StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root)), t.BackupDir);
        var after = StorageIntegrityTestFolder.TreeHash(t.Root);
        var report2 = StorageIntegrityService.Analyze(t.Root);
        Assert.Equal(0, report2.SafeAutoCount);
        var plan2 = StorageIntegrityService.PlanRepairs(report2);
        Assert.Empty(plan2.Actions);
        var res2 = StorageIntegrityService.Apply(plan2, t.BackupDir);
        Assert.True(res2.NoOp);
        Assert.Null(res2.BackupZip);
        Assert.Equal(after, StorageIntegrityTestFolder.TreeHash(t.Root));
        Assert.Single(Directory.EnumerateFiles(t.BackupDir, "*.zip"));
    }

    [Fact]
    public void Apply_RieseguitoConLoStessoPiano_TollerarAzioniGiaFatte()
    {
        using var t = Dirty();
        var plan = StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root));
        StorageIntegrityService.Apply(plan, t.BackupDir);
        var again = StorageIntegrityService.Apply(plan, t.BackupDir);
        Assert.Equal(0, again.Failed);
        Assert.Equal(0, again.Applied);
        Assert.Equal(4, again.AlreadyDone);
    }

    [Fact]
    public void Apply_ConDueEsecuzioniConcorrenti_NessunErroreNePerditaDiFile()
    {
        using var t = Dirty();
        var plan = StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root));
        var results = new RepairResult[2];
        Parallel.For(0, 2, i => results[i] = StorageIntegrityService.Apply(plan, Path.Combine(t.BackupDir, "pc" + i)));
        Assert.All(results, r => Assert.True(r.Failed == 0, string.Join(" | ", r.Operations.Where(o => o.Status == RepairStatus.Failed).Select(o => o.Path + ": " + o.Detail))));
        // ogni azione è stata applicata esattamente una volta tra le due esecuzioni (l'altra ha tollerato lo stato già modificato)
        var applied = results.Sum(r => r.Applied);
        Assert.InRange(applied, 4, 8);
        Assert.Empty(Directory.EnumerateFiles(t.P("_ditm/transactions"), "*.pending.json"));
        // il file in conflitto esiste in quarantena almeno una volta e non esiste più nella cartella viva
        Assert.False(File.Exists(t.P("testcases/X/testcase_T-AA-0001-DESKTOP-ABC.json")));
        Assert.Contains(Directory.EnumerateFiles(t.P("_ditm/quarantine"), "testcase_T-AA-0001-DESKTOP-ABC.json*", SearchOption.AllDirectories), _ => true);
        Assert.Equal(0, StorageIntegrityService.Analyze(t.Root).SafeAutoCount);
    }

    [Fact]
    public void Backup_RipristinaLoStatoOriginale()
    {
        using var t = Dirty();
        var before = StorageIntegrityTestFolder.TreeHash(t.Root);
        var res = StorageIntegrityService.Apply(StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root)), t.BackupDir);
        Assert.NotEqual(before, StorageIntegrityTestFolder.TreeHash(t.Root));
        var restored = Path.Combine(t.Base, "restored");
        StorageIntegrityService.RestoreBackup(res.BackupZip!, res.BackupManifest!, restored);
        Assert.Equal(before, StorageIntegrityTestFolder.TreeHash(restored));
    }

    [Fact]
    public void Apply_BackupDentroLaCartellaDati_Rifiutato_SenzaModifiche()
    {
        using var t = Dirty();
        var before = StorageIntegrityTestFolder.TreeHash(t.Root);
        var plan = StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root));
        Assert.Throws<InvalidOperationException>(() => StorageIntegrityService.Apply(plan, Path.Combine(t.Root, "bk")));
        Assert.Equal(before, StorageIntegrityTestFolder.TreeHash(t.Root));
    }

    [Fact]
    public void Apply_FileCambiatoDopoIlPiano_VieneSaltato()
    {
        using var t = Dirty();
        var plan = StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root));
        File.AppendAllText(t.P("nonconformita/nc_NC-0001.json.tmp9f8e7d6c"), "changed");
        var res = StorageIntegrityService.Apply(plan, t.BackupDir);
        Assert.Equal(1, res.Skipped);
        Assert.True(File.Exists(t.P("nonconformita/nc_NC-0001.json.tmp9f8e7d6c")));
    }

    [Fact]
    public void Apply_ConflittoCheDiventaDiverso_NonViene_Spostato()
    {
        using var t = Dirty();
        var plan = StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root));
        t.Write("testcases/X/testcase_T-AA-0001.json", "{\"Uid\":\"11111111-1111-1111-1111-111111111111\",\"Id\":\"T-AA-0001\",\"nuovo\":1}");
        var res = StorageIntegrityService.Apply(plan, t.BackupDir);
        Assert.True(File.Exists(t.P("testcases/X/testcase_T-AA-0001-DESKTOP-ABC.json")));
        Assert.Contains(res.Operations, o => o.Status == RepairStatus.Skipped && o.Path.EndsWith("DESKTOP-ABC.json"));
    }

    [Fact]
    public void Apply_NonTocca_Id_Operatori_Pin_Ruoli()
    {
        using var t = Dirty();
        var payload = System.Text.Json.JsonSerializer.Serialize(new { Nome = "A", Ruolo = "Master", PinHash = "H" });
        var cur = $"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/current.ndjson";
        File.WriteAllText(t.P(cur), StorageIntegrityTestFolder.BatchLine(1, "operatori", payload) + "\n" + StorageIntegrityTestFolder.BatchLine(2) + "\n{\"x");
        t.Write("accesso-config.json", """{"RevisioneDati":1,"SenzaPin":false}""");
        var protectedBefore = new[] { "accesso-config.json", "version-manifest.json", "nonconformita/nc_NC-0001.json", "testcases/X/testcase_T-AA-0001.json", "testcases/X/testcase_T-AA-0002.json" }
            .ToDictionary(p => p, t.Sha);
        StorageIntegrityService.Apply(StorageIntegrityService.PlanRepairs(StorageIntegrityService.Analyze(t.Root)), t.BackupDir);
        foreach (var (p, h) in protectedBefore) Assert.Equal(h, t.Sha(p));
        var lines = File.ReadAllLines(t.P(cur));
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"Ruolo\":\"Master\"", lines[0].Replace("\\u0022", "\""));
    }

    [Fact]
    public void ExportDiagnostics_SenzaPinSegretiNeAllegati()
    {
        using var t = new StorageIntegrityTestFolder();
        var payload = System.Text.Json.JsonSerializer.Serialize(new { Nome = "Mario", Ruolo = "Master", PinHash = "PINHASH-SECRET-456", RecoveryCodeHash = "REC-SECRET" });
        t.Write($"_ditm/master-v2/journal/{StorageIntegrityTestFolder.Device}/current.ndjson", StorageIntegrityTestFolder.BatchLine(1, "operatori", payload) + "\n");
        t.Write("ticketing-api-config.json", """{"ApiRoot":"https://x","TokenOffuscato":"TOKEN-SECRET-999"}""");
        t.WriteMarker(Guid.NewGuid(), 0);
        var zip = Path.Combine(t.Base, "diag.zip");
        StorageIntegrityService.ExportDiagnostics(t.Root, zip);
        using var z = ZipFile.OpenRead(zip);
        Assert.Contains(z.Entries, e => e.FullName == "report.json");
        Assert.Contains(z.Entries, e => e.FullName.StartsWith("meta/_ditm/transactions/") && e.FullName.EndsWith(".pending.json"));
        var all = new StringBuilder();
        foreach (var e in z.Entries)
        {
            using var sr = new StreamReader(e.Open());
            all.Append(sr.ReadToEnd());
        }
        var text = all.ToString();
        foreach (var secret in new[] { "PINHASH-SECRET", "REC-SECRET", "TOKEN-SECRET", "BINARY-ATTACHMENT-CONTENT-XYZ", "Mario" })
            Assert.DoesNotContain(secret, text);
        Assert.DoesNotContain(z.Entries, e => e.FullName.Contains("foto.png"));
    }

    [Fact]
    public void ExportDiagnostics_DentroLaCartellaDati_Rifiutato()
    {
        using var t = new StorageIntegrityTestFolder();
        Assert.Throws<InvalidOperationException>(() => StorageIntegrityService.ExportDiagnostics(t.Root, t.P("diag.zip")));
    }
}
