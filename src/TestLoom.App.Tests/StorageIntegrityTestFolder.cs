using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Cartella dati sintetica in una directory temporanea, per i test di StorageIntegrityService.</summary>
internal sealed class StorageIntegrityTestFolder : IDisposable
{
    public const string Device = "aaaabbbbccccddddeeeeffff00001111";
    public string Base { get; } = Path.Combine(Path.GetTempPath(), "testloom-integrity-" + Guid.NewGuid().ToString("N")[..10]);
    public string Root { get; }
    public string BackupDir => Path.Combine(Base, "backup");

    public StorageIntegrityTestFolder(bool withLedger = true)
    {
        Root = Path.Combine(Base, "TestLoom Data Folder");
        Directory.CreateDirectory(Root);
        Write("version-manifest.json", """{"ManifestSchema":1,"VersioneCorrente":"7.9.0","VersioneMinima":"7.9.0","SchemaDatiMassimo":12,"PacchettoRelativo":"u.zip","PubblicatoIl":"2026-12-10T14:54:36+01:00"}""");
        Write("accesso-config.json", """{"RevisioneDati":1,"SenzaPin":true}""");
        AddTest("T-AA-0001", Guid.Parse("11111111-1111-1111-1111-111111111111"));
        AddTest("T-AA-0002", Guid.Parse("22222222-2222-2222-2222-222222222222"));
        Write("nonconformita/nc_NC-0001.json", """{"Uid":"aaaaaaaa-0000-0000-0000-000000000001","Id":"NC-0001","TestCaseId":"T-AA-0001","ProveCollegate":[]}""");
        Write("change-requests/cr_CR-2026-0001.json", """{"Uid":"bbbbbbbb-0000-0000-0000-000000000001","Id":"CR-2026-0001","Revisioni":[{"Numero":1,"TestValidazioneId":"T-AA-0002"}]}""");
        Write("segnalazioni/segnalazione_" + "c".PadRight(32, 'c') + ".json", """{"Uid":"cccccccc-cccc-cccc-cccc-cccccccccccc","TestId":"T-AA-0001","TestUid":"11111111-1111-1111-1111-111111111111"}""");
        Write("allegati/test/abc/foto.png", "BINARY-ATTACHMENT-CONTENT-XYZ");
        // journal master-v2 (seq 1..3) + ledger
        var j = $"_ditm/master-v2/journal/{Device}/current.ndjson";
        Write(j, string.Join("\n", Enumerable.Range(1, 3).Select(i => i == 1 ? BatchLine(i, "operatori", OperatorPayload) : BatchLine(i))) + "\n");
        Write("_ditm/workspace-id.json", """{"WorkspaceId":"dc5f415e-e475-4461-a315-5094e429cca2"}""");
        if (withLedger)
            Write($"_ditm/transactions/committed/{Device}/current.ndjson", Receipt(Guid.NewGuid()) + "\n");
        else
            Directory.CreateDirectory(Path.Combine(Root, "_ditm", "transactions"));
    }

    public const string OperatorPayload = """{"Nome":"Admin","Ruolo":"Master","Disattivo":false,"SigilloRuolo":"S","PinHash":"","_ditmUid":"x"}""";

    public static string BatchLine(int seq, string catalog = "gamma", string payload = "{}") =>
        JsonSerializer.Serialize(new
        {
            SchemaVersion = 1, BatchId = Guid.NewGuid(), DeviceId = Device, DeviceSequence = seq, CreatedUtc = DateTime.UtcNow,
            Mutations = new[] { new { MutationId = Guid.NewGuid(), Catalog = catalog, EntityUid = Guid.NewGuid(), Operation = "Upsert", PayloadJson = payload, TimestampUtc = DateTime.UtcNow } }
        });

    public static string Receipt(Guid id) =>
        JsonSerializer.Serialize(new WorkflowTransactionCommitReceipt
        {
            Id = id, DeviceId = Device, Device = "PC1", StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow, Description = "t",
            Entries = { new WorkflowTransactionCommitEntry { RelativePath = "testcases/X/testcase_T-AA-0001.json", FinalSha256 = "AB" } }
        }, JsonIo.CompactOptions);

    public string P(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));

    public void Write(string rel, string content)
    {
        var p = P(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content, new UTF8Encoding(false));
    }

    public void AddTest(string id, Guid uid, string componente = "X") =>
        Write($"testcases/{componente}/testcase_{id}.json", JsonSerializer.Serialize(new { SchemaVersion = 11, Uid = uid, Id = id, Veicolo = "V" }));

    public string Sha(string rel) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(P(rel))));

    public void MakeOld(string rel, TimeSpan age) => File.SetLastWriteTimeUtc(P(rel), DateTime.UtcNow - age);

    public WorkflowTransactionMarker WriteMarker(Guid id, int schema, string? phase = null, List<WorkflowTransactionMarkerEntry>? entries = null,
        bool lease = true)
    {
        var m = new WorkflowTransactionMarker
        {
            Id = id, DeviceId = Device, StartedUtc = DateTime.UtcNow.AddHours(-3), Device = "PC1", Description = "save-test:T-AA-0001",
            HeartbeatUtc = lease ? DateTime.UtcNow.AddHours(-3) : null, LeaseSeconds = lease ? 180 : null,
            SchemaVersion = schema, Phase = phase, Entries = entries
        };
        Write($"_ditm/transactions/{id:N}.pending.json", JsonSerializer.Serialize(m, JsonIo.Options));
        return m;
    }

    /// <summary>Hash dell'intero albero (percorso + contenuto) per dimostrare che un'operazione non ha modificato nulla.</summary>
    public static string TreeHash(string root)
    {
        var sb = new StringBuilder();
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            sb.Append(Path.GetRelativePath(root, f).Replace('\\', '/')).Append('=').Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public void Dispose()
    {
        try { Directory.Delete(Base, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
