using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TestLoom.App.Services;

public enum IntegritySeverity { Info = 0, Warning = 1, Error = 2, Critical = 3 }

public enum RepairKind { None, Quarantine, RemoveMarker, TruncateTail, RestoreFromBackup, ManualReview }

/// <summary>Riparazione proposta per un finding. Non viene mai eseguita da <see cref="StorageIntegrityService.Analyze"/>.</summary>
public sealed record ProposedRepair(RepairKind Kind, string Description);

public sealed class IntegrityFinding
{
    /// <summary>Identificatore deterministico (codice + percorso): stabile tra due analisi dello stesso stato.</summary>
    public string Id { get; set; } = "";
    public string Code { get; set; } = "";
    public IntegritySeverity Severity { get; set; }
    public string Area { get; set; } = "";
    /// <summary>Percorso relativo alla radice, con separatore '/'.</summary>
    public string Path { get; set; } = "";
    public string Description { get; set; } = "";
    public ProposedRepair ProposedRepair { get; set; } = new(RepairKind.None, "");
    /// <summary>True solo per riparazioni non distruttive e dimostrabilmente sicure: sono le uniche eseguite da Apply.</summary>
    public bool IsSafeAuto { get; set; }
    /// <summary>Dati tecnici per il piano (hash, offset, id marker). Mai segreti.</summary>
    public Dictionary<string, string> Evidence { get; set; } = new();
}

public sealed class AreaStats
{
    public string Area { get; set; } = "";
    public int Files { get; set; }
    public long Bytes { get; set; }
    public int JsonFiles { get; set; }
    public int JsonValid { get; set; }
    public int JsonEmpty { get; set; }
    public int JsonTruncated { get; set; }
    public int JsonInvalid { get; set; }
    public int Tombstones { get; set; }
    public int NdjsonFiles { get; set; }
    public int TempFiles { get; set; }
    public int ConflictCopies { get; set; }
}

public sealed class IntegrityReport
{
    public int SchemaVersion { get; set; } = 1;
    public string Root { get; set; } = "";
    public DateTime GeneratedUtc { get; set; }
    public string ToolVersion { get; set; } = "";
    public string? WorkspaceId { get; set; }
    public List<AreaStats> Areas { get; set; } = new();
    public List<IntegrityFinding> Findings { get; set; } = new();
    /// <summary>Contatori di dominio (test, NC, CR, segnalazioni, operatori...). Solo numeri/etichette, nessun segreto.</summary>
    public Dictionary<string, int> Counters { get; set; } = new();
    public Dictionary<string, string> Notes { get; set; } = new();

    [JsonIgnore]
    public IntegritySeverity MaxSeverity => Findings.Count == 0 ? IntegritySeverity.Info : Findings.Max(f => f.Severity);
    [JsonIgnore]
    public int SafeAutoCount => Findings.Count(f => f.IsSafeAuto);
}

public sealed class IntegrityOptions
{
    public DateTime? NowUtc { get; set; }
    /// <summary>Un file temporaneo più recente di questo potrebbe essere una scrittura in corso: non è mai riparazione automatica.</summary>
    public TimeSpan TempMinAge { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>Soglia di età per un marker senza lease.</summary>
    public TimeSpan MarkerMinAge { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan RecoveryBinStaleAge { get; set; } = TimeSpan.FromDays(30);
    public bool VerifyCheckpointShards { get; set; } = true;
    internal DateTime Now => NowUtc ?? DateTime.UtcNow;
}

public sealed class RepairAction
{
    public string FindingId { get; set; } = "";
    public RepairKind Kind { get; set; }
    public string RelativePath { get; set; } = "";
    public string ExpectedSha256 { get; set; } = "";
    public Dictionary<string, string> Evidence { get; set; } = new();
    public string Description { get; set; } = "";
}

public sealed class RepairPlan
{
    public string Root { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    /// <summary>SHA-256 deterministico delle sole azioni sicure. Serve a vincolare `apply` a un dry-run già visto.</summary>
    public string PlanHash { get; set; } = "";
    public List<RepairAction> Actions { get; set; } = new();
    public List<IntegrityFinding> ManualReview { get; set; } = new();
}

public enum RepairStatus { Applied, AlreadyDone, Skipped, Failed }

public sealed class RepairOperation
{
    public DateTime Utc { get; set; }
    public string FindingId { get; set; } = "";
    public RepairKind Kind { get; set; }
    public RepairStatus Status { get; set; }
    public string Path { get; set; } = "";
    public string? BeforeSha256 { get; set; }
    public string? AfterSha256 { get; set; }
    public string? Destination { get; set; }
    public string Detail { get; set; } = "";
}

public sealed class RepairResult
{
    public bool NoOp { get; set; }
    public string? BackupZip { get; set; }
    public string? BackupManifest { get; set; }
    public string? RecoveryDir { get; set; }
    public string? OperationsLog { get; set; }
    public List<RepairOperation> Operations { get; set; } = new();
    public int Applied => Operations.Count(o => o.Status == RepairStatus.Applied);
    public int AlreadyDone => Operations.Count(o => o.Status == RepairStatus.AlreadyDone);
    public int Skipped => Operations.Count(o => o.Status == RepairStatus.Skipped);
    public int Failed => Operations.Count(o => o.Status == RepairStatus.Failed);
}

/// <summary>Rimozione di PIN, recovery code, sigilli e token da qualunque testo/JSON destinato a report o diagnostica.</summary>
public static class IntegrityRedactor
{
    public const string Mask = "[REDATTO]";
    private static readonly Regex SecretKey = new(
        "pin|recovery|sigillo|password|token|secret|apikey|api_key|hash|cifrat|chiave",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsSecretKey(string name) => SecretKey.IsMatch(name);

    public static string RedactJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                WriteRedacted(doc.RootElement, w);
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (JsonException)
        {
            return Mask;
        }
    }

    private static void WriteRedacted(JsonElement e, Utf8JsonWriter w)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject())
                {
                    w.WritePropertyName(p.Name);
                    // Gli hash di integrità non sono segreti (checkpoint manifest, ledger): si oscurano solo i nomi chiaramente sensibili.
                    if (IsSecretKey(p.Name) && !p.Name.Contains("Sha256", StringComparison.OrdinalIgnoreCase) &&
                        p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        w.WriteStringValue(Mask);
                    else WriteRedacted(p.Value, w);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var i in e.EnumerateArray()) WriteRedacted(i, w);
                w.WriteEndArray();
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }
}

public static class IntegrityReportWriter
{
    private static readonly JsonSerializerOptions JsonOpt = new(JsonIo.Options) { WriteIndented = true };

    public static string ToJson(IntegrityReport report) => JsonSerializer.Serialize(report, JsonOpt);

    public static string ToMarkdown(IntegrityReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# TestLoom - Rapporto di integrità dello storage");
        sb.AppendLine();
        sb.AppendLine($"- Cartella analizzata: `{r.Root}`");
        sb.AppendLine($"- Generato (UTC): {r.GeneratedUtc:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- Versione strumento: {r.ToolVersion}");
        if (r.WorkspaceId != null) sb.AppendLine($"- Workspace: {r.WorkspaceId}");
        sb.AppendLine("- Modalità: sola lettura (nessun file modificato)");
        sb.AppendLine();
        sb.AppendLine("## Riepilogo");
        sb.AppendLine();
        foreach (var g in r.Findings.GroupBy(f => f.Severity).OrderByDescending(g => g.Key))
            sb.AppendLine($"- {g.Key}: {g.Count()}");
        sb.AppendLine($"- Riparazioni sicure automatiche disponibili: {r.SafeAutoCount}");
        sb.AppendLine($"- Finding totali: {r.Findings.Count}");
        sb.AppendLine();
        sb.AppendLine("## Contatori");
        sb.AppendLine();
        foreach (var kv in r.Counters.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.AppendLine($"- {kv.Key}: {kv.Value}");
        foreach (var kv in r.Notes.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.AppendLine($"- {kv.Key}: {kv.Value}");
        sb.AppendLine();
        sb.AppendLine("## Aree");
        sb.AppendLine();
        sb.AppendLine("| Area | File | Byte | JSON | Validi | Vuoti | Troncati | Non validi | Tombstone | NDJSON | Temp | Conflitti |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var a in r.Areas.OrderBy(a => a.Area, StringComparer.Ordinal))
            sb.AppendLine($"| {a.Area} | {a.Files} | {a.Bytes} | {a.JsonFiles} | {a.JsonValid} | {a.JsonEmpty} | {a.JsonTruncated} | {a.JsonInvalid} | {a.Tombstones} | {a.NdjsonFiles} | {a.TempFiles} | {a.ConflictCopies} |");
        sb.AppendLine();
        sb.AppendLine("## Finding");
        foreach (var grp in r.Findings.GroupBy(f => f.Code).OrderByDescending(g => g.Max(f => f.Severity)).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.AppendLine();
            sb.AppendLine($"### {grp.Key} ({grp.Count()}) - massima gravità {grp.Max(f => f.Severity)}");
            sb.AppendLine();
            foreach (var f in grp.OrderByDescending(f => f.Severity).ThenBy(f => f.Path, StringComparer.Ordinal).Take(40))
            {
                sb.AppendLine($"- [{f.Severity}] `{f.Path}` ({f.Area}) - {f.Description}");
                sb.AppendLine($"  - Riparazione: {f.ProposedRepair.Kind}{(f.IsSafeAuto ? " (sicura/automatica)" : "")} - {f.ProposedRepair.Description} [{f.Id}]");
            }
            if (grp.Count() > 40) sb.AppendLine($"- ... altri {grp.Count() - 40} finding dello stesso tipo (vedi report.json)");
        }
        return sb.ToString();
    }

    public static void Write(IntegrityReport report, string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "report.json"), ToJson(report), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "report.md"), ToMarkdown(report), new UTF8Encoding(false));
    }
}
