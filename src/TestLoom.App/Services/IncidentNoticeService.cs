using System.Text.Json;

namespace TestLoom.App.Services;

/// <summary>Salvataggio interrotto da un altro PC, mostrato come avviso NON bloccante (in attesa di risoluzione o risolto).</summary>
public sealed record AbandonedNotice(string Operator, string Machine, DateTime StartedUtc, bool Resolved, int RemainingMinutes, Guid Id = default);

/// <summary>Nota rivolta al PC che ha causato l'interruzione: cosa e' successo e cosa ha gia' fatto TestLoom.</summary>
/// <remarks>RequiresMaster, Steps (chiavi dei passi consigliati), Reason, DetailKey/DetailArgs provengono dalla nota scritta dal PC che ha risolto
/// (additivi: le note precedenti li lasciano ai default e mostrano il Detail italiano).</remarks>
public sealed record IncidentNotice(Guid Id, string Operator, string Machine, DateTime StartedUtc, DateTime ResolvedUtc,
    string Outcome, string Detail, bool Resolved, bool RequiresMaster = false, IReadOnlyList<string>? Steps = null,
    string Reason = "", string? DetailKey = null, IReadOnlyList<string>? DetailArgs = null);

/// <summary>
/// Letture di sola lettura delle note di incidente in _ditm/incident-notices/&lt;deviceId&gt; e dei segni locali di una transazione
/// interrotta (tx-*, prepare-*, bozze). "Letta" e' un'informazione LOCALE: il condiviso non viene mai modificato o cancellato.
/// </summary>
public static class IncidentNoticeService
{
    private sealed class ReadState { public List<Guid> Read { get; set; } = new(); }

    private static string ReadPath(string root, string? localBase = null) => Path.Combine(
        localBase ?? Path.Combine(WorkspaceLocalPaths.LocalApplicationDataRoot, "TestLoom", "incident-read"),
        WorkspaceLocalPaths.ComputeWorkspaceKey(root) + ".json");

    private static HashSet<Guid> Read(string root, string? localBase)
    {
        try
        {
            var p = ReadPath(root, localBase);
            return File.Exists(p) ? (JsonIo.TryRead<ReadState>(p, out _)?.Read ?? new()).ToHashSet() : new();
        }
        catch { return new(); }
    }

    public static bool IsRead(string root, Guid id, string? localBase = null) => Read(root, localBase).Contains(id);

    public static void MarkRead(string root, Guid id, string? localBase = null)
    {
        try
        {
            var set = Read(root, localBase);
            if (!set.Add(id)) return;
            var p = ReadPath(root, localBase);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            JsonIo.WriteAtomic(p, new ReadState { Read = set.ToList() });
        }
        catch (Exception ex) { CrashLogService.Registra("Nota incidente: marca come letta", ex); }
    }

    public static string SafeDeviceDir(string deviceId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(deviceId.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    /// <summary>Note non ancora lette indirizzate a questo PC (DeviceId). Al piu' 20; errori di lettura ignorati.</summary>
    public static IReadOnlyList<IncidentNotice> UnreadForThisDevice(string root, string? localBase = null)
    {
        var result = new List<IncidentNotice>();
        try
        {
            var dir = Path.Combine(root, "_ditm", "incident-notices", SafeDeviceDir(DeviceIdentityService.GetOrCreate()));
            if (!Directory.Exists(dir)) return result;
            var read = Read(root, localBase);
            foreach (var f in Directory.EnumerateFiles(dir, "*.json").Take(50))
            {
                try
                {
                    var n = JsonSerializer.Deserialize<IncidentNoticeFile>(JsonIo.ReadAllBytesShared(f), JsonIo.Options);
                    if (n == null || n.Id == Guid.Empty || read.Contains(n.Id)) continue;
                    result.Add(new IncidentNotice(n.Id, n.OperatorName ?? "", n.MachineName ?? "", n.StartedUtc, n.ResolvedUtc, n.Outcome, n.Detail, true,
                        n.RequiresMaster, (n.RecommendedSteps ?? new()).ToList(), n.Reason ?? "", n.DetailKey, (n.DetailArgs ?? new()).ToList()));
                }
                catch { /* nota illeggibile o in consegna parziale: al prossimo giro */ }
            }
        }
        catch { }
        return result.OrderByDescending(n => n.ResolvedUtc).Take(20).ToList();
    }

    /// <summary>Transazioni locali rimaste su disco (tx-* / prepare-*) di questo PC. Zero se una transazione e' attiva nel processo.</summary>
    public static int LocalTransactionLeftovers(string root)
    {
        try
        {
            if (WorkflowTransactionService.IsActiveAnywhere) return 0;
            var dir = WorkflowTransactionService.WorkspaceDirectory(root);
            if (!Directory.Exists(dir)) return 0;
            return Directory.EnumerateDirectories(dir, "tx-*").Concat(Directory.EnumerateDirectories(dir, "prepare-*")).Count(Interrotta);
        }
        catch { return 0; }

        // Un salvataggio puo' iniziare o finire durante l'elenco: vivo in questo processo, o gia' chiuso (cartella sparita), non e' un residuo.
        static bool Interrotta(string cartella)
        {
            var nome = Path.GetFileName(cartella);
            return !(Guid.TryParseExact(nome[(nome.IndexOf('-') + 1)..], "N", out var id) && WorkflowTransactionService.IsLiveLocally(id)) &&
                   Directory.Exists(cartella);
        }
    }

    /// <summary>Note di risoluzione recenti (ultime 24 h, max 3) scritte nella quarantena da qualunque PC: per l'avviso "risolto automaticamente".</summary>
    public static Guid IdDaNomeFile(string nomeFile)
    {
        var h = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(nomeFile.ToLowerInvariant()));
        return new Guid(h);
    }

    public static IReadOnlyList<AbandonedNotice> RecentlyResolved(string root, string ownDeviceId, string? localBase = null)
    {
        var list = new List<AbandonedNotice>();
        try
        {
            var dir = Path.Combine(root, "_ditm", "quarantine", "transactions");
            if (!Directory.Exists(dir)) return list;
            var files = Directory.EnumerateFiles(dir, "*.json").Select(f => new FileInfo(f))
                .Where(f => DateTime.UtcNow - f.LastWriteTimeUtc < TimeSpan.FromHours(24))
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(3);
            foreach (var f in files)
            {
                try
                {
                    using var doc = JsonDocument.Parse(JsonIo.ReadAllBytesShared(f.FullName));
                    if (!doc.RootElement.TryGetProperty("Marker", out var m)) continue;
                    var idNota = IdDaNomeFile(f.Name);
                    if (IsRead(root, idNota, localBase)) continue; // "Ho capito" su questo PC: l'avviso non torna
                    string Str(string n) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    if (string.Equals(Str("DeviceId"), ownDeviceId, StringComparison.OrdinalIgnoreCase)) continue;
                    var machine = Str("MachineName"); if (machine.Length == 0) machine = Str("Device");
                    var started = m.TryGetProperty("StartedUtc", out var s) && s.TryGetDateTime(out var d) ? d : default;
                    list.Add(new AbandonedNotice(Str("OperatorName"), machine, started, true, 0, idNota));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    /// <summary>Attesa residua massima stimata prima dello sblocco automatico senza prova, in minuti (almeno 1).</summary>
    public static int EstimateRemainingMinutes(TransactionMarkerInfo m)
    {
        var safe = m.Verdict is "ClosedByOwner" or "AbortedProven" or "AppliedFully";
        if (safe) return 1;
        var grace = m.HeartbeatUtc == null ? SharedWorkflowTransactionGuard.GraziaMarkerSenzaLease : SharedWorkflowTransactionGuard.GraziaProvaMancante;
        return Math.Max(1, (int)Math.Ceiling(grace.TotalMinutes));
    }
}
