using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Analisi e riparazione offline della cartella dati condivisa TestLoom.
///
/// <see cref="Analyze"/> è SOLO LETTURA. <see cref="PlanRepairs"/> non tocca il disco. <see cref="Apply"/> esegue
/// esclusivamente riparazioni non distruttive (spostamento in _ditm/quarantine/recovery-*, quarantena di marker scaduti
/// dimostrabilmente innocui, troncamento della sola riga finale incompleta di un NDJSON dopo averla copiata) e SEMPRE dopo
/// un backup zip verificato con manifest SHA-256. Non modifica mai id, operatori, PIN, ruoli o associazioni.
/// </summary>
public static class StorageIntegrityService
{
    public const string ToolVersion = "1.0";

    private static readonly Regex EntityConflict = new(
        @"^(testcase_[A-Za-z0-9]+-[A-Za-z0-9]+-\d+|nc_NC-\d+|cr_CR-\d{4}-\d+|segnalazione_[0-9a-f]{32})(?<suffix>(?:-[A-Za-z0-9_]{2,40}| \(\d+\)| \([^)]{1,40}\)).*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NumberedCopy = new(@" \(\d+\)$", RegexOptions.Compiled);

    // ------------------------------------------------------------------------------------------------------------
    // ANALYZE
    // ------------------------------------------------------------------------------------------------------------

    public static IntegrityReport Analyze(string root, IntegrityOptions? options = null)
    {
        options ??= new IntegrityOptions();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException($"Cartella dati non trovata: {root}");
        root = Path.GetFullPath(root);
        var ctx = new Ctx(root, options);
        ctx.Report.Root = root;
        ctx.Report.GeneratedUtc = options.Now;
        ctx.Report.ToolVersion = ToolVersion;

        ScanFiles(ctx);
        CheckDomainReferences(ctx);
        CheckMarkers(ctx);
        CheckLedger(ctx);
        CheckMasterJournals(ctx);
        CheckOperators(ctx);
        CheckRecoveryBin(ctx);
        CheckVersionManifest(ctx);

        ctx.Report.Areas = ctx.Areas.Values.OrderBy(a => a.Area, StringComparer.Ordinal).ToList();
        ctx.Report.Findings = ctx.Report.Findings
            .OrderByDescending(f => f.Severity).ThenBy(f => f.Code, StringComparer.Ordinal).ThenBy(f => f.Path, StringComparer.Ordinal)
            .ToList();
        return ctx.Report;
    }

    private sealed class Ctx
    {
        public Ctx(string root, IntegrityOptions o) { Root = root; Options = o; }
        public string Root { get; }
        public IntegrityOptions Options { get; }
        public IntegrityReport Report { get; } = new();
        public Dictionary<string, AreaStats> Areas { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FindingIds { get; } = new(StringComparer.Ordinal);

        // fatti di dominio per i controlli incrociati
        public Dictionary<string, List<string>> TestUids { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> TestIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> KnownTestUids { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> KnownTestIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Path, string Kind, string? Id, string? Uid, List<(string? TestId, string? TestUid)> Refs)> Referrers { get; } = new();
        public Dictionary<string, List<string>> OtherUids { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int MaxTestSchema;

        public AreaStats Area(string name)
        {
            if (!Areas.TryGetValue(name, out var a)) Areas[name] = a = new AreaStats { Area = name };
            return a;
        }

        public IntegrityFinding Add(string code, IntegritySeverity sev, string area, string rel, string description,
            RepairKind kind = RepairKind.None, string repairText = "", bool safe = false, Dictionary<string, string>? evidence = null)
        {
            var id = "F-" + code + "-" + Hex(SHA256.HashData(Encoding.UTF8.GetBytes(code + "|" + rel)))[..10];
            var n = 1;
            var unique = id;
            while (!FindingIds.Add(unique)) unique = id + "-" + (++n);
            var f = new IntegrityFinding
            {
                Id = unique, Code = code, Severity = sev, Area = area, Path = rel, Description = description,
                ProposedRepair = new ProposedRepair(kind, repairText), IsSafeAuto = safe, Evidence = evidence ?? new()
            };
            Report.Findings.Add(f);
            return f;
        }
    }

    internal static string Hex(byte[] b) => Convert.ToHexString(b);
    internal static string Rel(string root, string full) => Path.GetRelativePath(root, full).Replace('\\', '/');
    internal static string Full(string root, string rel) => Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));

    internal static string AreaOf(string rel)
    {
        var parts = rel.Split('/');
        if (parts.Length == 1) return "root-config";
        var first = parts[0];
        if (first.Equals("_ditm", StringComparison.OrdinalIgnoreCase))
            return parts.Length == 2 ? "_ditm/root" : "_ditm/" + parts[1].ToLowerInvariant();
        if (first.StartsWith("ticketing-", StringComparison.OrdinalIgnoreCase)) return "ticketing";
        return first.ToLowerInvariant() switch
        {
            "testcases" => "testcases",
            "nonconformita" => "nonconformita",
            "change-requests" => "change-requests",
            "segnalazioni" => "segnalazioni",
            "notifiche" => "notifiche",
            "allegati" => "allegati",
            "cestino" => "cestino",
            "recovery-bin" => "recovery-bin",
            "report" => "report",
            "unitlogger-import-memoria" => "unitlogger-import-memoria",
            "backup" => "backup-legacy",
            _ => "altro"
        };
    }

    private enum JsonState { Valid, Empty, Truncated, Invalid, Tombstone }

    private static JsonState ClassifyJson(byte[] bytes, out JsonDocument? doc)
    {
        doc = null;
        var span = bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) span = span[3..];
        var allBlank = true;
        foreach (var b in span) if (b != 0 && b != (byte)' ' && b != (byte)'\r' && b != (byte)'\n' && b != (byte)'\t') { allBlank = false; break; }
        if (allBlank) return JsonState.Empty;
        try
        {
            doc = JsonDocument.Parse(span.ToArray(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(WorkflowTransactionVisibilityService.DeletedProperty, out var del) &&
                del.ValueKind == JsonValueKind.True)
                return JsonState.Tombstone;
            return JsonState.Valid;
        }
        catch (JsonException)
        {
            var i = span.Length - 1;
            while (i >= 0 && (span[i] is 0 or (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')) i--;
            return i >= 0 && (span[i] == (byte)'}' || span[i] == (byte)']') ? JsonState.Invalid : JsonState.Truncated;
        }
    }

    private static bool IsTempName(string name) =>
        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
        Regex.IsMatch(name, @"\.tmp[0-9a-f]{4,12}$", RegexOptions.IgnoreCase) ||
        name.StartsWith(".testloom-write-probe", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("~$", StringComparison.Ordinal);

    private static bool TryGetConflictCanonical(string full, string fileName, out string canonical, out bool explicitName)
    {
        canonical = "";
        explicitName = false;
        var dir = Path.GetDirectoryName(full)!;
        if (full.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && ConflictCopyClassifier.TryGetCanonicalPath(full, out canonical))
        {
            explicitName = true;
            return true;
        }
        var ext = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var m = EntityConflict.Match(stem);
        if (m.Success)
        {
            explicitName = true;
            canonical = Path.Combine(dir, m.Groups[1].Value + ext);
            return true;
        }
        if (NumberedCopy.IsMatch(stem))
        {
            explicitName = true;
            canonical = Path.Combine(dir, NumberedCopy.Replace(stem, "") + ext);
            return true;
        }
        if (stem.Contains("conflict", StringComparison.OrdinalIgnoreCase) && !stem.StartsWith("conflict_", StringComparison.OrdinalIgnoreCase))
        {
            explicitName = true;
            canonical = "";
            return true;
        }
        return false;
    }

    private static void ScanFiles(Ctx ctx)
    {
        var root = ctx.Root;
        var stack = new Stack<string>();
        stack.Push(root);
        var markerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(dir);
                dirs = Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ctx.Add("DIR_UNREADABLE", IntegritySeverity.Error, AreaOf(Rel(root, dir) + "/x"), Rel(root, dir),
                    $"Cartella non leggibile: {ex.Message}", RepairKind.ManualReview, "Verificare permessi e stato della sincronizzazione.");
                continue;
            }
            foreach (var d in dirs.OrderBy(d => d, StringComparer.Ordinal)) stack.Push(d);

            foreach (var full in files.OrderBy(f => f, StringComparer.Ordinal))
            {
                var rel = Rel(root, full);
                var area = AreaOf(rel);
                var a = ctx.Area(area);
                long len;
                DateTime mtime;
                try { var fi = new FileInfo(full); len = fi.Length; mtime = fi.LastWriteTimeUtc; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                a.Files++;
                a.Bytes += len;

                var inQuarantine = rel.StartsWith("_ditm/quarantine/", StringComparison.OrdinalIgnoreCase);
                if (inQuarantine) continue;
                var name = Path.GetFileName(full);

                if (IsTempName(name))
                {
                    a.TempFiles++;
                    var age = ctx.Options.Now - mtime;
                    var old = age >= ctx.Options.TempMinAge;
                    ctx.Add("TEMP_FILE", old ? IntegritySeverity.Warning : IntegritySeverity.Info, area, rel,
                        old ? $"File temporaneo residuo ({age.TotalHours:F1} h): non appartiene a una scrittura in corso."
                            : "File temporaneo recente: potrebbe essere una scrittura in corso, non toccare.",
                        old ? RepairKind.Quarantine : RepairKind.None,
                        old ? "Spostare in _ditm/quarantine/recovery-*." : "",
                        old, new() { ["sha256"] = SafeHash(full) ?? "" });
                    continue;
                }

                if (area == "allegati") continue; // contenuto binario: mai letto

                if (area != "ticketing" && TryGetConflictCanonical(full, name, out var canonical, out _))
                {
                    a.ConflictCopies++;
                    var hasCanon = canonical.Length > 0 && File.Exists(canonical);
                    var sha = SafeHash(full);
                    var canonSha = hasCanon ? SafeHash(canonical) : null;
                    var identical = hasCanon && sha != null && sha == canonSha;
                    var ev = new Dictionary<string, string> { ["sha256"] = sha ?? "" };
                    if (hasCanon) { ev["canonical"] = Rel(root, canonical); ev["canonicalSha256"] = canonSha ?? ""; }
                    if (identical)
                        ctx.Add("CONFLICT_COPY", IntegritySeverity.Warning, area, rel,
                            $"Copia di conflitto OneDrive identica all'originale ({Rel(root, canonical)}).",
                            RepairKind.Quarantine, "Spostare la copia ridondante in quarantena.", true, ev);
                    else
                        ctx.Add("CONFLICT_COPY", IntegritySeverity.Error, area, rel,
                            hasCanon ? $"Copia di conflitto OneDrive con contenuto DIVERSO da {Rel(root, canonical)}: serve confronto umano."
                                     : "Copia di conflitto OneDrive senza file originale: potrebbe essere l'unica versione dei dati.",
                            RepairKind.ManualReview, "Confrontare le versioni e decidere quale tenere.", false, ev);
                }

                var ext = Path.GetExtension(full).ToLowerInvariant();
                if (ext == ".json") ScanJson(ctx, full, rel, area, a, len);
                else if (ext == ".ndjson") ScanNdjson(ctx, full, rel, area, a);
                else if (ext == ".gz" || ext == ".csv" || ext == ".md" || ext == ".txt" || ext == ".xlsx") { /* contati, non letti */ }
            }
        }
    }

    private static string? SafeHash(string full)
    {
        try { return Hex(SHA256.HashData(JsonIo.ReadAllBytesShared(full))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void ScanJson(Ctx ctx, string full, string rel, string area, AreaStats a, long len)
    {
        a.JsonFiles++;
        byte[] bytes;
        try { bytes = JsonIo.ReadAllBytesShared(full); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            a.JsonInvalid++;
            ctx.Add("JSON_UNREADABLE", IntegritySeverity.Error, area, rel, $"File non leggibile: {ex.Message}",
                RepairKind.ManualReview, "Verificare lo stato di sincronizzazione (Files On-Demand) e riprovare.");
            return;
        }
        var state = ClassifyJson(bytes, out var doc);
        using (doc)
        {
            switch (state)
            {
                case JsonState.Empty:
                    a.JsonEmpty++;
                    ctx.Add("JSON_EMPTY", IntegritySeverity.Error, area, rel,
                        "File JSON vuoto (0 byte o solo spazi/NUL): scrittura interrotta o placeholder di sincronizzazione.",
                        RepairKind.RestoreFromBackup, "Ripristinare da backup/recovery-bin o dal journal; non è riparabile in automatico.",
                        false, new() { ["sha256"] = Hex(SHA256.HashData(bytes)) });
                    return;
                case JsonState.Truncated:
                    a.JsonTruncated++;
                    ctx.Add("JSON_TRUNCATED", IntegritySeverity.Error, area, rel,
                        $"JSON troncato ({len} byte): la fine del documento manca.",
                        RepairKind.RestoreFromBackup, "Ripristinare da backup/recovery-bin o dal journal.", false,
                        new() { ["sha256"] = Hex(SHA256.HashData(bytes)) });
                    return;
                case JsonState.Invalid:
                    a.JsonInvalid++;
                    ctx.Add("JSON_INVALID", IntegritySeverity.Error, area, rel, "JSON non valido (sintassi errata).",
                        RepairKind.ManualReview, "Ispezione manuale o ripristino da backup.", false,
                        new() { ["sha256"] = Hex(SHA256.HashData(bytes)) });
                    return;
                case JsonState.Tombstone:
                    a.Tombstones++;
                    CollectDomain(ctx, rel, area, doc!.RootElement, tombstone: true);
                    return;
                default:
                    a.JsonValid++;
                    CollectDomain(ctx, rel, area, doc!.RootElement, tombstone: false);
                    return;
            }
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void Track(Dictionary<string, List<string>> dict, string? key, string rel)
    {
        if (string.IsNullOrWhiteSpace(key) || key == Guid.Empty.ToString()) return;
        if (!dict.TryGetValue(key, out var l)) dict[key] = l = new();
        l.Add(rel);
    }

    private static void CollectDomain(Ctx ctx, string rel, string area, JsonElement e, bool tombstone)
    {
        var name = Path.GetFileName(rel);
        if (e.ValueKind != JsonValueKind.Object) return;
        switch (area)
        {
            case "testcases" when name.StartsWith("testcase_", StringComparison.OrdinalIgnoreCase):
            case "cestino" when name.StartsWith("testcase_", StringComparison.OrdinalIgnoreCase):
                {
                    var uid = Str(e, "Uid");
                    var id = Str(e, "Id");
                    if (!string.IsNullOrWhiteSpace(uid)) ctx.KnownTestUids.Add(uid);
                    if (!string.IsNullOrWhiteSpace(id)) ctx.KnownTestIds.Add(id);
                    if (area == "testcases" && !tombstone)
                    {
                        Track(ctx.TestUids, uid, rel);
                        Track(ctx.TestIds, id, rel);
                    }
                    if (e.TryGetProperty("SchemaVersion", out var sv) && sv.TryGetInt32(out var s)) ctx.MaxTestSchema = Math.Max(ctx.MaxTestSchema, s);
                    Count(ctx, area == "cestino" ? "cestino.test" : "testcases.test");
                    break;
                }
            case "nonconformita" when name.StartsWith("nc_", StringComparison.OrdinalIgnoreCase):
                {
                    if (tombstone) break;
                    Track(ctx.OtherUids, "nc:" + Str(e, "Uid"), rel);
                    var refs = new List<(string?, string?)>();
                    var tcid = Str(e, "TestCaseId");
                    if (!string.IsNullOrWhiteSpace(tcid)) refs.Add((tcid, null));
                    if (e.TryGetProperty("ProveCollegate", out var pc) && pc.ValueKind == JsonValueKind.Array)
                        foreach (var p in pc.EnumerateArray()) refs.Add((Str(p, "TestId"), Str(p, "TestUid")));
                    ctx.Referrers.Add((rel, "NC", Str(e, "Id"), Str(e, "Uid"), refs));
                    Count(ctx, "nonconformita.nc");
                    break;
                }
            case "change-requests" when name.StartsWith("cr_", StringComparison.OrdinalIgnoreCase):
                {
                    if (tombstone) break;
                    Track(ctx.OtherUids, "cr:" + Str(e, "Uid"), rel);
                    var refs = new List<(string?, string?)>();
                    if (e.TryGetProperty("Revisioni", out var rv) && rv.ValueKind == JsonValueKind.Array)
                        foreach (var r in rv.EnumerateArray())
                        {
                            var t = Str(r, "TestValidazioneId");
                            if (!string.IsNullOrWhiteSpace(t)) refs.Add((t, null));
                        }
                    ctx.Referrers.Add((rel, "CR", Str(e, "Id"), Str(e, "Uid"), refs));
                    Count(ctx, "change-requests.cr");
                    break;
                }
            case "segnalazioni" when name.StartsWith("segnalazione_", StringComparison.OrdinalIgnoreCase):
                {
                    if (tombstone) break;
                    Track(ctx.OtherUids, "sg:" + Str(e, "Uid"), rel);
                    var refs = new List<(string?, string?)>();
                    var tid = Str(e, "TestId");
                    var tuid = Str(e, "TestUid");
                    if (!string.IsNullOrWhiteSpace(tid) || !string.IsNullOrWhiteSpace(tuid)) refs.Add((tid, tuid));
                    ctx.Referrers.Add((rel, "Segnalazione", Str(e, "Id") ?? Str(e, "Uid"), Str(e, "Uid"), refs));
                    Count(ctx, "segnalazioni.segnalazione");
                    break;
                }
        }
    }

    private static void Count(Ctx ctx, string key) => ctx.Report.Counters[key] = ctx.Report.Counters.GetValueOrDefault(key) + 1;

    // ------------------------------------------------------------------------------------------------------------
    // NDJSON
    // ------------------------------------------------------------------------------------------------------------

    internal sealed class NdjsonScan
    {
        public int Lines { get; set; }
        public List<int> BadLines { get; } = new();
        public bool TornTail { get; set; }
        public int TailStart { get; set; }
        public int TailLength { get; set; }
        public List<long> Sequences { get; } = new();
    }

    internal static NdjsonScan ScanNdjsonBytes(byte[] data, bool wantSequences)
    {
        var scan = new NdjsonScan();
        var start = 0;
        var lineNo = 0;
        while (start < data.Length)
        {
            var nl = Array.IndexOf(data, (byte)'\n', start);
            var terminated = nl >= 0;
            var end = terminated ? nl : data.Length;
            var seg = data.AsSpan(start, end - start);
            var blank = true;
            foreach (var b in seg) if (b is not ((byte)' ' or (byte)'\r' or (byte)'\t' or 0)) { blank = false; break; }
            if (!blank)
            {
                lineNo++;
                var ok = TryParseLine(seg, wantSequences, out var seq);
                if (ok) { scan.Lines++; if (seq.HasValue) scan.Sequences.Add(seq.Value); }
                else if (!terminated)
                {
                    scan.TornTail = true;
                    scan.TailStart = start;
                    scan.TailLength = data.Length - start;
                }
                else scan.BadLines.Add(lineNo);
            }
            if (!terminated) break;
            start = nl + 1;
        }
        return scan;
    }

    private static bool TryParseLine(ReadOnlySpan<byte> seg, bool wantSequences, out long? seq)
    {
        seq = null;
        try
        {
            using var d = JsonDocument.Parse(seg.ToArray());
            if (wantSequences && d.RootElement.ValueKind == JsonValueKind.Object &&
                d.RootElement.TryGetProperty("DeviceSequence", out var s) && s.TryGetInt64(out var v))
                seq = v;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static void ScanNdjson(Ctx ctx, string full, string rel, string area, AreaStats a)
    {
        a.NdjsonFiles++;
        byte[] data;
        try { data = JsonIo.ReadAllBytesShared(full); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ctx.Add("NDJSON_UNREADABLE", IntegritySeverity.Error, area, rel, $"File non leggibile: {ex.Message}",
                RepairKind.ManualReview, "Riprovare dopo la sincronizzazione.");
            return;
        }
        var scan = ScanNdjsonBytes(data, wantSequences: false);
        var isCurrent = Path.GetFileName(full).Equals("current.ndjson", StringComparison.OrdinalIgnoreCase);
        ctx.Report.Counters["ndjson.righe"] = ctx.Report.Counters.GetValueOrDefault("ndjson.righe") + scan.Lines;
        var sha = Hex(SHA256.HashData(data));
        if (scan.BadLines.Count > 0)
        {
            ctx.Add("NDJSON_BAD_LINE", IntegritySeverity.Error, area, rel,
                $"{scan.BadLines.Count} riga/e intermedie non valide (prima: riga {scan.BadLines[0]}): nessuna riparazione automatica.",
                RepairKind.ManualReview, "Analisi manuale: il file potrebbe contenere conflitti di sincronizzazione.", false,
                new() { ["sha256"] = sha });
        }
        if (scan.TornTail)
        {
            var safe = isCurrent && scan.BadLines.Count == 0;
            ctx.Add("NDJSON_TAIL", safe ? IntegritySeverity.Warning : IntegritySeverity.Error, area, rel,
                $"Ultima riga incompleta ({scan.TailLength} byte non terminati): append interrotto.",
                safe ? RepairKind.TruncateTail : RepairKind.ManualReview,
                safe ? "Copiare la coda in quarantena e troncare il file all'ultima riga completa."
                     : "Segmento immutabile o altre righe non valide: non si tronca in automatico.",
                safe, new() { ["sha256"] = sha, ["tailStart"] = scan.TailStart.ToString(), ["tailLength"] = scan.TailLength.ToString() });
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Riferimenti di dominio
    // ------------------------------------------------------------------------------------------------------------

    private static void CheckDomainReferences(Ctx ctx)
    {
        ctx.Report.Counters["testcases.uid_distinti"] = ctx.TestUids.Count;
        foreach (var (uid, paths) in ctx.TestUids.Where(k => k.Value.Count > 1))
            ctx.Add("DUP_UID", IntegritySeverity.Error, "testcases", paths.OrderBy(p => p, StringComparer.Ordinal).First(),
                $"Uid test {uid} presente in {paths.Count} file: {string.Join("; ", paths.Take(5))}.",
                RepairKind.ManualReview, "Identificare la copia autorevole (non si cambiano mai gli uid in automatico).");
        foreach (var (id, paths) in ctx.TestIds.Where(k => k.Value.Count > 1))
        {
            // stesso Id su uid differenti = collisione; già coperto da DUP_UID se stesso uid
            if (paths.Count > 1 && ctx.TestUids.Values.All(v => v.Count < 2 || !v.Intersect(paths).Any()))
                ctx.Add("DUP_ID", IntegritySeverity.Warning, "testcases", paths.OrderBy(p => p, StringComparer.Ordinal).First(),
                    $"Id test {id} usato da {paths.Count} file con uid diversi: {string.Join("; ", paths.Take(5))}.",
                    RepairKind.ManualReview, "Verificare la collisione di Id (id-claims).");
        }
        foreach (var (key, paths) in ctx.OtherUids.Where(k => k.Value.Count > 1))
            ctx.Add("DUP_UID", IntegritySeverity.Error, AreaOf(paths[0]), paths.OrderBy(p => p, StringComparer.Ordinal).First(),
                $"Uid {key} presente in {paths.Count} file: {string.Join("; ", paths.Take(5))}.",
                RepairKind.ManualReview, "Identificare la copia autorevole.");

        foreach (var r in ctx.Referrers)
        {
            var dangling = new List<string>();
            foreach (var (testId, testUid) in r.Refs)
            {
                var okId = string.IsNullOrWhiteSpace(testId) || ctx.KnownTestIds.Contains(testId);
                var okUid = string.IsNullOrWhiteSpace(testUid) || testUid == Guid.Empty.ToString() || ctx.KnownTestUids.Contains(testUid);
                if (!okId || !okUid) dangling.Add(!string.IsNullOrWhiteSpace(testId) ? testId! : testUid!);
            }
            if (dangling.Count > 0)
                ctx.Add("DANGLING_REF", IntegritySeverity.Warning, AreaOf(r.Path), r.Path,
                    $"{r.Kind} {r.Id}: riferimento a test inesistente ({string.Join(", ", dangling.Distinct().Take(8))}).",
                    RepairKind.ManualReview, "Ripristinare il test mancante da cestino/recovery-bin/backup; i riferimenti non si modificano in automatico.");
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Marker di transazione e ledger
    // ------------------------------------------------------------------------------------------------------------

    private static string LedgerDir(string root, string deviceId) =>
        Path.Combine(root, "_ditm", "transactions", "committed", deviceId);

    internal static bool LedgerHasReceipt(string root, string deviceId, Guid id)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        var dir = LedgerDir(root, deviceId);
        if (!Directory.Exists(dir)) return false;
        var d = id.ToString("D");
        var n = id.ToString("N");
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            try
            {
                var name = Path.GetFileName(f);
                if (name.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase))
                {
                    var text = Encoding.UTF8.GetString(JsonIo.ReadAllBytesShared(f));
                    if (text.Contains(d, StringComparison.OrdinalIgnoreCase)) return true;
                }
                else if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                {
                    using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var gz = new GZipStream(fs, CompressionMode.Decompress);
                    using var sr = new StreamReader(gz, Encoding.UTF8);
                    var text = sr.ReadToEnd();
                    if (text.Contains(n, StringComparison.OrdinalIgnoreCase) || text.Contains(d, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return false;
    }

    internal static bool MarkerExpired(WorkflowTransactionMarker m, DateTime now, TimeSpan noLeaseAge)
    {
        if (m.HeartbeatUtc is DateTime hb && m.LeaseSeconds is int lease) return now - hb > TimeSpan.FromSeconds(lease);
        return now - m.StartedUtc > noLeaseAge;
    }

    private static void CheckMarkers(Ctx ctx)
    {
        var dir = Path.Combine(ctx.Root, "_ditm", "transactions");
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*.pending.json", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = Rel(ctx.Root, file);
            Count(ctx, "marker.pending");
            byte[] bytes;
            try { bytes = JsonIo.ReadAllBytesShared(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            WorkflowTransactionMarker? marker = null;
            try { marker = JsonSerializer.Deserialize<WorkflowTransactionMarker>(bytes, JsonIo.Options); }
            catch (JsonException) { }
            var sha = Hex(SHA256.HashData(bytes));
            if (marker == null || marker.Id == Guid.Empty)
            {
                ctx.Add("MARKER_INVALID", IntegritySeverity.Error, "_ditm/transactions", rel,
                    "Marker di transazione illeggibile o senza Id: blocca la scrittura in TestLoom.",
                    RepairKind.ManualReview, "Ispezione manuale del marker.", false, new() { ["sha256"] = sha });
                continue;
            }

            var expired = MarkerExpired(marker, ctx.Options.Now, ctx.Options.MarkerMinAge);
            var schema = marker.SchemaVersion >= 2 ? "v2" : "v1";
            if (!expired)
            {
                ctx.Add("MARKER_ACTIVE", IntegritySeverity.Info, "_ditm/transactions", rel,
                    $"Marker {schema} ancora entro il lease (device {marker.Device}, {marker.Description}): transazione forse in corso.",
                    RepairKind.None, "", false, new() { ["markerId"] = marker.Id.ToString("N"), ["sha256"] = sha });
                continue;
            }

            var receipt = LedgerHasReceipt(ctx.Root, marker.DeviceId, marker.Id);
            ForeignTransactionResolution res;
            try { res = ForeignTransactionResolver.Evaluate(ctx.Root, marker); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                res = new(ForeignTransactionOutcome.Unproven, $"valutazione impossibile: {ex.Message}", []);
            }
            var proven = receipt || res.Outcome is ForeignTransactionOutcome.ClosedByOwner
                or ForeignTransactionOutcome.AbortedProven or ForeignTransactionOutcome.AppliedFully;
            var ev = new Dictionary<string, string>
            {
                ["sha256"] = sha, ["markerId"] = marker.Id.ToString("N"), ["schema"] = schema,
                ["outcome"] = receipt ? "ReceiptInLedger" : res.Outcome.ToString(), ["device"] = marker.Device,
                ["startedUtc"] = marker.StartedUtc.ToString("O")
            };
            var detail = receipt ? "ricevuta di commit presente nel ledger: il marker è solo un residuo" : res.Detail;
            if (proven)
                ctx.Add("MARKER_ORPHAN", IntegritySeverity.Warning, "_ditm/transactions", rel,
                    $"Marker {schema} scaduto (device {marker.Device}, \"{marker.Description}\"), innocuo: {detail}.",
                    RepairKind.RemoveMarker, "Mettere in quarantena il marker (evidenza conservata).", true, ev);
            else
                ctx.Add("MARKER_ORPHAN", res.Outcome == ForeignTransactionOutcome.Partial ? IntegritySeverity.Critical : IntegritySeverity.Error,
                    "_ditm/transactions", rel,
                    $"Marker {schema} scaduto (device {marker.Device}, \"{marker.Description}\") NON dimostrabilmente innocuo: {detail}.",
                    RepairKind.ManualReview,
                    res.Outcome == ForeignTransactionOutcome.Partial
                        ? "Stato misto: riconciliare manualmente i file elencati nel marker prima di rimuoverlo."
                        : "Marker senza prove sugli esiti: verificare con il PC proprietario o con il backup, poi rimuovere a mano.",
                    false, ev);
        }
    }

    private static void CheckLedger(Ctx ctx)
    {
        var tx = Path.Combine(ctx.Root, "_ditm", "transactions");
        var committed = Path.Combine(tx, "committed");
        var journalDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in new[] { "journal", Path.Combine("master-v2", "journal"), "record-journal" })
        {
            var d = Path.Combine(ctx.Root, "_ditm", sub);
            if (!Directory.Exists(d)) continue;
            foreach (var dev in Directory.EnumerateDirectories(d)) journalDevices.Add(Path.GetFileName(dev));
        }
        if (!Directory.Exists(committed))
        {
            if (journalDevices.Count > 0 || Directory.Exists(tx))
                ctx.Add("LEDGER_DIR_MISSING", IntegritySeverity.Error, "_ditm/transactions", "_ditm/transactions/committed",
                    "La cartella del commit ledger manca: i marker residui non possono essere verificati e TestLoom blocca le scritture.",
                    RepairKind.ManualReview, "Ripristinare da backup; la cartella non viene ricreata in automatico perché un ledger vuoto non è una prova.");
            return;
        }
        var devs = Directory.EnumerateDirectories(committed).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase)!;
        ctx.Report.Counters["ledger.device"] = devs.Count;
        foreach (var dev in journalDevices.Where(d => !devs.Contains(d)).OrderBy(d => d, StringComparer.Ordinal))
            ctx.Add("LEDGER_DEVICE_MISSING", IntegritySeverity.Info, "_ditm/transactions", $"_ditm/transactions/committed/{dev}",
                $"Il device {dev} ha un journal ma nessun ledger di commit (può non aver mai eseguito transazioni workflow).");

        foreach (var devDir in Directory.EnumerateDirectories(committed))
        {
            long receipts = 0;
            foreach (var f in Directory.EnumerateFiles(devDir, "*.ndjson"))
            {
                try
                {
                    var data = JsonIo.ReadAllBytesShared(f);
                    var start = 0;
                    while (start < data.Length)
                    {
                        var nl = Array.IndexOf(data, (byte)'\n', start);
                        var end = nl >= 0 ? nl : data.Length;
                        var seg = data.AsSpan(start, end - start);
                        if (seg.Length > 2 && TryParseLine(seg, false, out _))
                        {
                            try
                            {
                                var rc = JsonSerializer.Deserialize<WorkflowTransactionCommitReceipt>(seg, JsonIo.CompactOptions);
                                if (rc == null || rc.Id == Guid.Empty || rc.Entries.Count == 0 || rc.Entries.Any(e => string.IsNullOrEmpty(e.RelativePath) || (string.IsNullOrEmpty(e.FinalSha256) && !e.LogicallyDeleted)))
                                    ctx.Add("LEDGER_RECEIPT_INCOMPLETE", IntegritySeverity.Warning, "_ditm/transactions", Rel(ctx.Root, f),
                                        "Receipt del commit ledger strutturalmente incompleta.", RepairKind.ManualReview, "Verifica manuale.");
                                else receipts++;
                            }
                            catch (JsonException) { }
                        }
                        if (nl < 0) break;
                        start = nl + 1;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            ctx.Report.Counters["ledger.receipt"] = ctx.Report.Counters.GetValueOrDefault("ledger.receipt") + (int)receipts;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Master-v2: checkpoint e continuità
    // ------------------------------------------------------------------------------------------------------------

    private static void CheckMasterJournals(Ctx ctx)
    {
        var jroot = Path.Combine(ctx.Root, "_ditm", "master-v2", "journal");
        if (!Directory.Exists(jroot)) return;
        foreach (var devDir in Directory.EnumerateDirectories(jroot).OrderBy(d => d, StringComparer.Ordinal))
        {
            var dev = Path.GetFileName(devDir);
            Count(ctx, "master-v2.device");
            long covered = 0;
            var manifestPath = Path.Combine(devDir, "checkpoint", "manifest.json");
            var hasCheckpoint = File.Exists(manifestPath);
            if (hasCheckpoint)
            {
                var manifest = JsonIo.TryRead<PhaseDMasterCheckpointManifest>(manifestPath, out var err);
                var mrel = Rel(ctx.Root, manifestPath);
                if (manifest == null)
                    ctx.Add("CHECKPOINT_MANIFEST", IntegritySeverity.Error, "_ditm/master-v2", mrel,
                        $"Manifest del checkpoint non leggibile: {err}", RepairKind.ManualReview, "Ripristinare da backup.");
                else
                {
                    var gen = manifest.Current ?? manifest.Previous;
                    covered = manifest.Current?.CoveredThroughDeviceSequence ?? 0;
                    if (manifest.Current == null)
                        ctx.Add("CHECKPOINT_MANIFEST", IntegritySeverity.Warning, "_ditm/master-v2", mrel,
                            "Manifest senza generazione corrente.", RepairKind.ManualReview, "Verifica manuale.");
                    foreach (var (label, g) in new[] { ("corrente", manifest.Current), ("precedente", manifest.Previous) })
                    {
                        if (g == null) continue;
                        foreach (var (shardNo, shard) in g.Shards)
                        {
                            var sp = Path.Combine(devDir, "checkpoint", shard.FileName);
                            var srel = Rel(ctx.Root, sp);
                            if (!File.Exists(sp))
                            {
                                ctx.Add("CHECKPOINT_SHARD_MISSING", label == "corrente" ? IntegritySeverity.Critical : IntegritySeverity.Warning,
                                    "_ditm/master-v2", srel, $"Shard {shardNo} della generazione {label} mancante.",
                                    RepairKind.RestoreFromBackup, "Ripristinare lo shard da backup o attendere la sincronizzazione.");
                                continue;
                            }
                            if (!ctx.Options.VerifyCheckpointShards) continue;
                            var h = SafeHash(sp);
                            if (h != null && !h.Equals(shard.Sha256, StringComparison.OrdinalIgnoreCase))
                                ctx.Add("CHECKPOINT_SHARD_HASH", label == "corrente" ? IntegritySeverity.Critical : IntegritySeverity.Warning,
                                    "_ditm/master-v2", srel, $"Shard {shardNo} ({label}): hash diverso da quello nel manifest (file alterato o troncato).",
                                    RepairKind.RestoreFromBackup, "Ripristinare lo shard da backup.");
                        }
                    }
                }
            }

            // continuità: checkpoint -> segmenti -> current
            var seqs = new SortedSet<long>();
            var badFiles = false;
            var files = Directory.EnumerateFiles(devDir, "segment-*.ndjson").OrderBy(f => f, StringComparer.Ordinal).ToList();
            var cur = Path.Combine(devDir, "current.ndjson");
            if (File.Exists(cur)) files.Add(cur);
            foreach (var f in files)
            {
                try
                {
                    var scan = ScanNdjsonBytes(JsonIo.ReadAllBytesShared(f), true);
                    foreach (var s in scan.Sequences) seqs.Add(s);
                    if (scan.BadLines.Count > 0) badFiles = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { badFiles = true; }
            }
            if (seqs.Count == 0) continue;
            ctx.Report.Counters["master-v2.batch"] = ctx.Report.Counters.GetValueOrDefault("master-v2.batch") + seqs.Count;
            var expected = covered + 1;
            var gaps = new List<string>();
            foreach (var s in seqs.Where(s => s > covered))
            {
                if (s > expected) gaps.Add($"{expected}-{s - 1}");
                expected = s + 1;
            }
            if (gaps.Count > 0)
                ctx.Add("JOURNAL_GAP", IntegritySeverity.Critical, "_ditm/master-v2", $"_ditm/master-v2/journal/{dev}",
                    $"Buco di continuità nelle DeviceSequence del device {dev} (checkpoint fino a {covered}): mancano {string.Join(", ", gaps.Take(6))}.",
                    RepairKind.RestoreFromBackup, "Ripristinare i segmenti mancanti da backup o dal PC proprietario; non si ricostruiscono in automatico.");
            else if (badFiles)
                ctx.Add("JOURNAL_PARTIAL", IntegritySeverity.Warning, "_ditm/master-v2", $"_ditm/master-v2/journal/{dev}",
                    "Alcuni file del journal hanno righe non valide: la continuità è stata valutata sulle righe valide.",
                    RepairKind.ManualReview, "Vedere i finding NDJSON del device.");
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Operatori (redatti)
    // ------------------------------------------------------------------------------------------------------------

    private sealed record OpHead(DateTime Ts, string Op, string Payload);

    private static void CheckOperators(Ctx ctx)
    {
        var heads = new Dictionary<string, OpHead>(StringComparer.OrdinalIgnoreCase);
        var legacy = Path.Combine(ctx.Root, "operatori.json");
        var source = new List<string>();
        void Offer(string uid, DateTime ts, string op, string payload)
        {
            if (!heads.TryGetValue(uid, out var cur) || ts >= cur.Ts) heads[uid] = new OpHead(ts, op, payload);
        }

        var jroot = Path.Combine(ctx.Root, "_ditm", "master-v2", "journal");
        if (Directory.Exists(jroot))
        {
            foreach (var devDir in Directory.EnumerateDirectories(jroot))
            {
                try
                {
                    var mp = Path.Combine(devDir, "checkpoint", "manifest.json");
                    var man = File.Exists(mp) ? JsonIo.TryRead<PhaseDMasterCheckpointManifest>(mp, out _) : null;
                    if (man?.Current != null)
                        foreach (var sh in man.Current.Shards.Values)
                        {
                            var sp = Path.Combine(devDir, "checkpoint", sh.FileName);
                            if (!File.Exists(sp)) continue;
                            using var fs = new FileStream(sp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            using var gz = new GZipStream(fs, CompressionMode.Decompress);
                            using var doc = JsonDocument.Parse(gz);
                            if (!doc.RootElement.TryGetProperty("LatestByEntity", out var latest)) continue;
                            foreach (var p in latest.EnumerateObject())
                                OfferMutation(p.Value, Offer);
                        }
                    var files = Directory.EnumerateFiles(devDir, "segment-*.ndjson").Append(Path.Combine(devDir, "current.ndjson"));
                    foreach (var f in files)
                    {
                        if (!File.Exists(f)) continue;
                        foreach (var line in Encoding.UTF8.GetString(JsonIo.ReadAllBytesShared(f)).Split('\n'))
                        {
                            if (line.Length < 10 || !line.Contains("\"operatori\"", StringComparison.Ordinal)) continue;
                            try
                            {
                                using var b = JsonDocument.Parse(line);
                                if (!b.RootElement.TryGetProperty("Mutations", out var muts)) continue;
                                foreach (var m in muts.EnumerateArray()) OfferMutation(m, Offer);
                            }
                            catch (JsonException) { }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
            }
            if (heads.Count > 0) source.Add("master-v2");
        }

        if (File.Exists(legacy))
        {
            var rel = "operatori.json";
            try
            {
                using var doc = JsonDocument.Parse(JsonIo.ReadAllBytesShared(legacy));
                var arr = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
                    : doc.RootElement.TryGetProperty("Items", out var it) ? it : default;
                if (arr.ValueKind == JsonValueKind.Array)
                    foreach (var o in arr.EnumerateArray())
                        heads["legacy:" + (Str(o, "Uid") ?? Str(o, "Nome") ?? Guid.NewGuid().ToString())] =
                            new OpHead(DateTime.MinValue, "Upsert", o.GetRawText());
                source.Add("operatori.json");
            }
            catch (JsonException) { /* già segnalato come JSON non valido dallo scan */ _ = rel; }
        }

        var active = heads.Values.Where(h => !h.Op.Equals("Delete", StringComparison.OrdinalIgnoreCase)).ToList();
        var parsed = new List<(string? Nome, string? Ruolo, bool Disattivo, bool HasPin, bool HasSeal)>();
        foreach (var h in active)
        {
            try
            {
                using var d = JsonDocument.Parse(h.Payload);
                var e = d.RootElement;
                var dis = e.TryGetProperty("Disattivo", out var dv) && dv.ValueKind == JsonValueKind.True;
                var hasPin = !string.IsNullOrEmpty(Str(e, "PinHash"));
                var hasSeal = !string.IsNullOrEmpty(Str(e, "SigilloRuolo"));
                parsed.Add((Str(e, "Nome"), Str(e, "Ruolo"), dis, hasPin, hasSeal));
            }
            catch (JsonException) { }
        }
        ctx.Report.Counters["operatori.totali"] = parsed.Count;
        ctx.Report.Counters["operatori.attivi"] = parsed.Count(p => !p.Disattivo);
        ctx.Report.Counters["operatori.master_attivi"] = parsed.Count(p => !p.Disattivo && string.Equals(p.Ruolo, "Master", StringComparison.OrdinalIgnoreCase));
        ctx.Report.Counters["operatori.con_pin"] = parsed.Count(p => p.HasPin);
        ctx.Report.Counters["operatori.senza_sigillo_ruolo"] = parsed.Count(p => !p.HasSeal);
        ctx.Report.Notes["operatori.origine"] = source.Count == 0 ? "nessuna" : string.Join("+", source);

        var accessoPath = Path.Combine(ctx.Root, "accesso-config.json");
        if (File.Exists(accessoPath))
        {
            try
            {
                using var d = JsonDocument.Parse(JsonIo.ReadAllBytesShared(accessoPath));
                var senzaPin = d.RootElement.TryGetProperty("SenzaPin", out var sp) && sp.ValueKind == JsonValueKind.True;
                ctx.Report.Notes["accesso.senza_pin"] = senzaPin.ToString();
            }
            catch (JsonException) { }
        }

        if (parsed.Count == 0)
            ctx.Add("OPERATORS_MISSING", IntegritySeverity.Error, "_ditm/master-v2", "operatori",
                "Nessun operatore trovato nel catalogo (né in master-v2 né in operatori.json): TestLoom non può identificare gli utenti.",
                RepairKind.RestoreFromBackup, "Ripristinare il catalogo dal backup; gli operatori non si ricreano in automatico.");
        else if (ctx.Report.Counters["operatori.master_attivi"] == 0)
            ctx.Add("OPERATORS_NO_MASTER", IntegritySeverity.Warning, "_ditm/master-v2", "operatori",
                "Nessun operatore Master attivo: nessuno può amministrare il catalogo.",
                RepairKind.ManualReview, "Decisione dell'amministratore: i ruoli non vengono toccati dallo strumento.");
        var unnamed = parsed.Count(p => string.IsNullOrWhiteSpace(p.Nome));
        if (unnamed > 0)
            ctx.Add("OPERATORS_UNNAMED", IntegritySeverity.Warning, "_ditm/master-v2", "operatori",
                $"{unnamed} operatore/i senza Nome.", RepairKind.ManualReview, "Verifica manuale.");
    }

    private static void OfferMutation(JsonElement m, Action<string, DateTime, string, string> offer)
    {
        if (Str(m, "Catalog") != "operatori") return;
        var uid = Str(m, "EntityUid");
        if (uid == null) return;
        var ts = DateTime.TryParse(Str(m, "TimestampUtc"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.MinValue;
        offer(uid, ts, Str(m, "Operation") ?? "Upsert", Str(m, "PayloadJson") ?? "");
    }

    // ------------------------------------------------------------------------------------------------------------
    // Recovery-bin e manifest di versione
    // ------------------------------------------------------------------------------------------------------------

    private static void CheckRecoveryBin(Ctx ctx)
    {
        var dir = Path.Combine(ctx.Root, "recovery-bin");
        if (!Directory.Exists(dir)) return;
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).ToList();
        if (files.Count == 0) return;
        var stale = files.Where(f => ctx.Options.Now - f.LastWriteTimeUtc > ctx.Options.RecoveryBinStaleAge).ToList();
        ctx.Report.Counters["recovery-bin.file"] = files.Count;
        ctx.Report.Counters["recovery-bin.file_vecchi"] = stale.Count;
        var oldest = files.Min(f => f.LastWriteTimeUtc);
        if (stale.Count > 0)
            ctx.Add("RECOVERY_BIN_STALE", IntegritySeverity.Info, "recovery-bin", "recovery-bin",
                $"{stale.Count} su {files.Count} file nel recovery-bin sono più vecchi di {ctx.Options.RecoveryBinStaleAge.TotalDays:F0} giorni (il più vecchio: {oldest:yyyy-MM-dd}). Non hanno retention automatica.",
                RepairKind.ManualReview, "Verificare che i test siano stati recuperati o archiviare il contenuto; lo strumento non lo cancella.");
        else
            ctx.Add("RECOVERY_BIN_CONTENT", IntegritySeverity.Info, "recovery-bin", "recovery-bin",
                $"Il recovery-bin contiene {files.Count} file recenti (il più vecchio: {oldest:yyyy-MM-dd}): possibili test eliminati da recuperare.",
                RepairKind.ManualReview, "Verificare se vanno ripristinati.");
    }

    private static void CheckVersionManifest(Ctx ctx)
    {
        var path = Path.Combine(ctx.Root, "version-manifest.json");
        if (!File.Exists(path))
        {
            ctx.Add("VERSION_MANIFEST_MISSING", IntegritySeverity.Warning, "root-config", "version-manifest.json",
                "version-manifest.json assente: i client non possono verificare la compatibilità.", RepairKind.ManualReview,
                "Verrà ricreato da un PC Master con TestLoom; non è riparabile offline.");
            return;
        }
        var man = JsonIo.TryRead<VersionManifest>(path, out var err);
        if (man == null) return; // già segnalato come JSON non valido
        ctx.Report.Notes["manifest.versione_corrente"] = man.VersioneCorrente;
        ctx.Report.Notes["manifest.versione_minima"] = man.VersioneMinima;
        ctx.Report.Notes["manifest.schema_dati_massimo"] = man.SchemaDatiMassimo.ToString();
        if (man.SchemaDatiMassimo > TestCase.CurrentSchemaVersion)
            ctx.Add("VERSION_SCHEMA_NEWER", IntegritySeverity.Error, "root-config", "version-manifest.json",
                $"Il manifest dichiara schema dati {man.SchemaDatiMassimo}, più recente di quello supportato da questo strumento ({TestCase.CurrentSchemaVersion}).",
                RepairKind.ManualReview, "Usare una versione dello strumento allineata alla cartella.");
        if (ctx.MaxTestSchema > man.SchemaDatiMassimo)
            ctx.Add("VERSION_TEST_SCHEMA_ABOVE_MANIFEST", IntegritySeverity.Warning, "root-config", "version-manifest.json",
                $"Esistono test con schema {ctx.MaxTestSchema} oltre lo SchemaDatiMassimo del manifest ({man.SchemaDatiMassimo}).",
                RepairKind.ManualReview, "Verificare quale PC ha scritto i test.");
        var asm = typeof(StorageIntegrityService).Assembly.GetName().Version;
        ctx.Report.Notes["strumento.versione_app"] = asm?.ToString() ?? "?";
        if (Version.TryParse(man.VersioneMinima, out var min) && asm != null && min > asm)
            ctx.Add("VERSION_MINIMUM_ABOVE_TOOL", IntegritySeverity.Warning, "root-config", "version-manifest.json",
                $"VersioneMinima {man.VersioneMinima} superiore alla versione di questo strumento ({asm}).",
                RepairKind.ManualReview, "Aggiornare lo strumento prima di riparare.");
    }

    // ------------------------------------------------------------------------------------------------------------
    // PLAN
    // ------------------------------------------------------------------------------------------------------------

    public static RepairPlan PlanRepairs(IntegrityReport report)
    {
        var plan = new RepairPlan { Root = report.Root, CreatedUtc = report.GeneratedUtc };
        foreach (var f in report.Findings)
        {
            if (!f.IsSafeAuto || f.ProposedRepair.Kind is RepairKind.None or RepairKind.ManualReview or RepairKind.RestoreFromBackup)
            {
                if (f.ProposedRepair.Kind != RepairKind.None || f.Severity >= IntegritySeverity.Warning) plan.ManualReview.Add(f);
                continue;
            }
            plan.Actions.Add(new RepairAction
            {
                FindingId = f.Id, Kind = f.ProposedRepair.Kind, RelativePath = f.Path,
                ExpectedSha256 = f.Evidence.GetValueOrDefault("sha256") ?? "", Evidence = new(f.Evidence), Description = f.Description
            });
        }
        plan.Actions = plan.Actions.OrderBy(a => a.RelativePath, StringComparer.Ordinal).ThenBy(a => a.Kind).ToList();
        var sb = new StringBuilder();
        foreach (var a in plan.Actions)
            sb.Append(a.Kind).Append('|').Append(a.RelativePath).Append('|').Append(a.ExpectedSha256).Append('|')
              .Append(string.Join(",", a.Evidence.OrderBy(k => k.Key, StringComparer.Ordinal).Where(k => k.Key is "tailStart" or "canonicalSha256" or "markerId").Select(k => k.Key + "=" + k.Value))).Append('\n');
        plan.PlanHash = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        return plan;
    }

    // ------------------------------------------------------------------------------------------------------------
    // APPLY
    // ------------------------------------------------------------------------------------------------------------

    public sealed record BackupManifestEntry(string Path, long Length, string Sha256);

    public sealed class BackupManifest
    {
        public int SchemaVersion { get; set; } = 1;
        public string Root { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
        public string ZipFile { get; set; } = "";
        public string ZipSha256 { get; set; } = "";
        public List<BackupManifestEntry> Files { get; set; } = new();
    }

    public static RepairResult Apply(RepairPlan plan, string backupDir, Func<DateTime>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (string.IsNullOrWhiteSpace(backupDir)) throw new ArgumentException("Cartella di backup obbligatoria.", nameof(backupDir));
        var root = Path.GetFullPath(plan.Root);
        backupDir = Path.GetFullPath(backupDir);
        var result = new RepairResult();
        if (plan.Actions.Count == 0) { result.NoOp = true; return result; }
        if (IsInside(root, backupDir) || IsInside(backupDir, root))
            throw new InvalidOperationException("La cartella di backup non può stare dentro la cartella dati (né contenerla).");

        var now = clock ?? (() => DateTime.UtcNow);
        var stamp = now().ToString("yyyyMMddTHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6];

        // 1) backup completo e verificato PRIMA di qualunque modifica
        var backup = CreateVerifiedBackup(root, backupDir, stamp, now());
        result.BackupZip = backup.zip;
        result.BackupManifest = backup.manifest;

        // 2) cartella di recovery univoca per questa esecuzione + log operazioni ndjson
        var recovery = Path.Combine(root, "_ditm", "quarantine", "recovery-" + stamp);
        Directory.CreateDirectory(recovery);
        result.RecoveryDir = recovery;
        var logPath = Path.Combine(recovery, "operations.ndjson");
        result.OperationsLog = logPath;
        using var log = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));

        void Record(RepairOperation op)
        {
            op.Utc = now();
            result.Operations.Add(op);
            log.WriteLine(JsonSerializer.Serialize(op, JsonIo.CompactOptions));
            log.Flush();
        }

        foreach (var action in plan.Actions)
        {
            var op = new RepairOperation { FindingId = action.FindingId, Kind = action.Kind, Path = action.RelativePath };
            try
            {
                switch (action.Kind)
                {
                    case RepairKind.Quarantine: DoQuarantine(root, recovery, action, op); break;
                    case RepairKind.TruncateTail: DoTruncate(root, recovery, action, op); break;
                    case RepairKind.RemoveMarker: DoRemoveMarker(root, recovery, action, op); break;
                    default:
                        op.Status = RepairStatus.Skipped;
                        op.Detail = "Tipo di riparazione non eseguibile in automatico.";
                        break;
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // un altro PC/processo ha già spostato o rimosso il file: stato finale desiderato già raggiunto
                op.Status = RepairStatus.AlreadyDone;
                op.Detail = "Già gestito da un altro processo (file non più presente).";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                op.Status = RepairStatus.Failed;
                op.Detail = ex.Message;
            }
            Record(op);
        }
        return result;
    }

    private static bool IsInside(string parent, string child)
    {
        var p = Path.GetFullPath(parent).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var c = Path.GetFullPath(child).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
    }

    private static string UniqueDestination(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        return Path.Combine(dir, name + "." + Guid.NewGuid().ToString("N")[..8]);
    }

    private static void DoQuarantine(string root, string recovery, RepairAction a, RepairOperation op)
    {
        var src = Full(root, a.RelativePath);
        if (!File.Exists(src)) { op.Status = RepairStatus.AlreadyDone; op.Detail = "Il file non è più presente (già spostato)."; return; }
        var before = SafeHash(src);
        op.BeforeSha256 = before;
        if (before == null) { op.Status = RepairStatus.Skipped; op.Detail = "File non leggibile ora."; return; }
        if (a.ExpectedSha256.Length > 0 && !before.Equals(a.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        { op.Status = RepairStatus.Skipped; op.Detail = "Il file è cambiato dopo il piano: riesaminare."; return; }
        if (a.Evidence.TryGetValue("canonical", out var canon))
        {
            var canonFull = Full(root, canon);
            var cs = File.Exists(canonFull) ? SafeHash(canonFull) : null;
            if (cs == null || !cs.Equals(a.Evidence.GetValueOrDefault("canonicalSha256"), StringComparison.OrdinalIgnoreCase) || !cs.Equals(before, StringComparison.OrdinalIgnoreCase))
            { op.Status = RepairStatus.Skipped; op.Detail = "L'originale non è più identico alla copia: serve revisione manuale."; return; }
        }
        var dest = UniqueDestination(Full(recovery, a.RelativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        // "Spostamento" verificato: copia -> verifica hash della copia -> ricontrollo dell'originale -> rimozione dell'originale.
        // Se qualunque passo fallisce l'originale resta dov'è; se un altro PC lo ha già spostato il lavoro è già fatto.
        try { File.Copy(src, dest, overwrite: false); }
        catch (FileNotFoundException) { op.Status = RepairStatus.AlreadyDone; op.Detail = "Già spostato da un altro processo."; return; }
        catch (DirectoryNotFoundException) { op.Status = RepairStatus.AlreadyDone; op.Detail = "Già spostato da un altro processo."; return; }
        op.Destination = Rel(root, dest);
        op.AfterSha256 = null;
        for (var i = 0; i < 6 && op.AfterSha256 == null; i++)
        {
            op.AfterSha256 = SafeHash(dest);
            if (op.AfterSha256 == null) Thread.Sleep(40 * (i + 1));
        }
        if (!string.Equals(op.AfterSha256, before, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(dest); } catch (IOException) { }
            throw new IOException("Verifica della copia in quarantena fallita: l'originale resta al suo posto.");
        }
        var now = SafeHash(src);
        if (now == null && !File.Exists(src)) { op.Status = RepairStatus.AlreadyDone; op.Detail = "Originale già rimosso da un altro processo; copia di sicurezza conservata."; return; }
        if (!string.Equals(now, before, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(dest); } catch (IOException) { }
            op.Status = RepairStatus.Skipped;
            op.Detail = "L'originale è cambiato durante la copia: lasciato al suo posto.";
            op.Destination = null;
            return;
        }
        // Un altro PC/processo può avere l'originale aperto in copia nello stesso istante: retry breve, poi lo stato viene rivalutato.
        for (var i = 0; i < 8; i++)
        {
            try { File.Delete(src); break; }
            catch (FileNotFoundException) { break; }
            catch (DirectoryNotFoundException) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!File.Exists(src)) break;
                if (i == 7)
                {
                    op.Status = RepairStatus.Skipped;
                    op.Detail = "Originale occupato da un altro processo: copia di sicurezza in quarantena, originale lasciato al suo posto (ripetere).";
                    return;
                }
                Thread.Sleep(30 * (i + 1));
            }
        }
        op.Status = RepairStatus.Applied;
        op.Detail = "Spostato in quarantena con copia verificata (non perso).";
    }

    private static void DoTruncate(string root, string recovery, RepairAction a, RepairOperation op)
    {
        var path = Full(root, a.RelativePath);
        if (!File.Exists(path)) { op.Status = RepairStatus.AlreadyDone; op.Detail = "File assente."; return; }
        using var mutex = new Mutex(false, @"Local\TestLoom-Recovery-" + Hex(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..24]);
        var locked = false;
        try { locked = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
        catch (AbandonedMutexException) { locked = true; }
        if (!locked) { op.Status = RepairStatus.Skipped; op.Detail = "Un altro processo sta riparando lo stesso file."; return; }
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var data = new byte[fs.Length];
            fs.ReadExactly(data);
            var before = Hex(SHA256.HashData(data));
            op.BeforeSha256 = before;
            var scan = ScanNdjsonBytes(data, false);
            if (!scan.TornTail)
            {
                op.Status = RepairStatus.AlreadyDone;
                op.Detail = "Nessuna riga finale incompleta.";
                op.AfterSha256 = before;
                return;
            }
            if (a.ExpectedSha256.Length > 0 && !before.Equals(a.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            { op.Status = RepairStatus.Skipped; op.Detail = "Il file è cambiato dopo il piano: riesaminare."; return; }
            if (scan.BadLines.Count > 0)
            { op.Status = RepairStatus.Skipped; op.Detail = "Presenti righe intermedie non valide: nessun troncamento."; return; }

            var tail = data.AsSpan(scan.TailStart, scan.TailLength).ToArray();
            var tailDest = UniqueDestination(Full(recovery, a.RelativePath) + ".torn-tail");
            Directory.CreateDirectory(Path.GetDirectoryName(tailDest)!);
            File.WriteAllBytes(tailDest, tail);
            if (!SHA256.HashData(File.ReadAllBytes(tailDest)).AsSpan().SequenceEqual(SHA256.HashData(tail)))
                throw new IOException("La copia della coda incompleta non è verificata: nessun troncamento.");

            fs.SetLength(scan.TailStart);
            fs.Flush(true);
            op.Destination = Rel(root, tailDest);
            op.AfterSha256 = Hex(SHA256.HashData(data.AsSpan(0, scan.TailStart)));
            op.Status = RepairStatus.Applied;
            op.Detail = $"Coda incompleta di {tail.Length} byte copiata e rimossa.";
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static void DoRemoveMarker(string root, string recovery, RepairAction a, RepairOperation op)
    {
        var path = Full(root, a.RelativePath);
        if (!File.Exists(path)) { op.Status = RepairStatus.AlreadyDone; op.Detail = "Marker già rimosso."; return; }
        var bytes = JsonIo.ReadAllBytesShared(path);
        var before = Hex(SHA256.HashData(bytes));
        op.BeforeSha256 = before;
        if (a.ExpectedSha256.Length > 0 && !before.Equals(a.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        { op.Status = RepairStatus.Skipped; op.Detail = "Il marker è cambiato dopo il piano: riesaminare."; return; }
        var marker = JsonSerializer.Deserialize<WorkflowTransactionMarker>(bytes, JsonIo.Options);
        if (marker == null || marker.Id == Guid.Empty) { op.Status = RepairStatus.Skipped; op.Detail = "Marker non valido."; return; }
        var res = ForeignTransactionResolver.Evaluate(root, marker);
        var proven = LedgerHasReceipt(root, marker.DeviceId, marker.Id) || res.Outcome is ForeignTransactionOutcome.ClosedByOwner
            or ForeignTransactionOutcome.AbortedProven or ForeignTransactionOutcome.AppliedFully;
        if (!proven) { op.Status = RepairStatus.Skipped; op.Detail = "La prova di innocuità non è più valida: marker lasciato al suo posto."; return; }

        var copy = UniqueDestination(Full(recovery, a.RelativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllBytes(copy, bytes);
        op.Destination = Rel(root, copy);
        var ok = ForeignTransactionResolver.Quarantine(new DataPaths(root), path, marker, res, "recovery-offline");
        if (!ok && File.Exists(path))
        {
            // Race con un altro PC/processo che sta mettendo in quarantena lo stesso marker (stesso nome evidenza): un solo retry.
            Thread.Sleep(50 + Random.Shared.Next(100));
            if (File.Exists(path)) ok = ForeignTransactionResolver.Quarantine(new DataPaths(root), path, marker, res, "recovery-offline");
        }
        if (!ok && !File.Exists(path))
        {
            op.Status = RepairStatus.AlreadyDone;
            op.Detail = "Marker già messo in quarantena da un altro processo.";
            return;
        }
        if (!ok) throw new IOException("Quarantena del marker non riuscita: il marker resta al suo posto.");
        op.AfterSha256 = File.Exists(path) ? SafeHash(path) : null;
        op.Status = RepairStatus.Applied;
        op.Detail = $"Marker messo in quarantena ({res.Outcome}); copia in {op.Destination}.";
    }

    private static (string zip, string manifest) CreateVerifiedBackup(string root, string backupDir, string stamp, DateTime nowUtc)
    {
        Directory.CreateDirectory(backupDir);
        var zipPath = Path.Combine(backupDir, $"testloom-recovery-backup-{stamp}.zip");
        var manifestPath = zipPath + ".manifest.json";
        var manifest = new BackupManifest { Root = root, CreatedUtc = nowUtc, ZipFile = Path.GetFileName(zipPath) };
        var tmp = zipPath + ".tmp";
        try
        {
            using (var zfs = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(zfs, ZipArchiveMode.Create))
            {
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
                {
                    var rel = Rel(root, f);
                    try
                    {
                        using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var entry = zip.CreateEntry(rel, CompressionLevel.Fastest);
                        using var es = entry.Open();
                        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buf = new byte[81920];
                        long total = 0;
                        int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0) { sha.AppendData(buf, 0, n); es.Write(buf, 0, n); total += n; }
                        manifest.Files.Add(new BackupManifestEntry(rel, total, Hex(sha.GetHashAndReset())));
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }
            }
            File.Move(tmp, zipPath);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { }
            throw;
        }
        manifest.ZipSha256 = Hex(SHA256.HashData(File.ReadAllBytes(zipPath)));
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonIo.Options), new UTF8Encoding(false));
        var problems = VerifyBackup(zipPath, manifestPath);
        if (problems.Count > 0)
        {
            throw new IOException("Verifica del backup fallita, nessuna modifica eseguita: " + string.Join("; ", problems.Take(5)));
        }
        return (zipPath, manifestPath);
    }

    /// <summary>Rilegge lo zip e confronta ogni file con il manifest SHA-256. Ritorna l'elenco dei problemi (vuoto = OK).</summary>
    public static List<string> VerifyBackup(string zipPath, string manifestPath)
    {
        var problems = new List<string>();
        BackupManifest? m;
        try { m = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), JsonIo.Options); }
        catch (Exception ex) when (ex is IOException or JsonException) { return new() { "manifest illeggibile: " + ex.Message }; }
        if (m == null) return new() { "manifest vuoto" };
        try
        {
            if (!Hex(SHA256.HashData(File.ReadAllBytes(zipPath))).Equals(m.ZipSha256, StringComparison.OrdinalIgnoreCase))
                problems.Add("hash dello zip diverso dal manifest");
            using var zip = ZipFile.OpenRead(zipPath);
            var entries = zip.Entries.ToDictionary(e => e.FullName, StringComparer.Ordinal);
            foreach (var f in m.Files)
            {
                if (!entries.TryGetValue(f.Path, out var e)) { problems.Add("manca " + f.Path); continue; }
                using var s = e.Open();
                var h = Hex(SHA256.HashData(s));
                if (!h.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase) || e.Length != f.Length) problems.Add("hash/lunghezza diversi: " + f.Path);
            }
            if (entries.Count != m.Files.Count) problems.Add($"numero file diverso (zip {entries.Count}, manifest {m.Files.Count})");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            problems.Add("zip illeggibile: " + ex.Message);
        }
        return problems;
    }

    /// <summary>Estrae il backup in una cartella (anche non vuota: sovrascrive) e verifica gli hash del manifest.</summary>
    public static void RestoreBackup(string zipPath, string manifestPath, string targetDir)
    {
        var problems = VerifyBackup(zipPath, manifestPath);
        if (problems.Count > 0) throw new InvalidDataException("Backup non valido: " + problems[0]);
        ZipFile.ExtractToDirectory(zipPath, targetDir, overwriteFiles: true);
    }

    // ------------------------------------------------------------------------------------------------------------
    // DIAGNOSTICA
    // ------------------------------------------------------------------------------------------------------------

    private static readonly string[] DiagnosticJsonWhitelist =
    [
        "version-manifest.json", "catalog-migrations.json", "_ditm/workspace-id.json", "_ditm/master-v2/manifest.json",
        "_ditm/master-v2/ready.json"
    ];

    /// <summary>
    /// Zip diagnostico per l'assistenza: report, elenco file (nome/dimensione/data/SHA-256), manifest di versione e metadati
    /// tecnici (marker, forks, handshake, manifest dei checkpoint). Nessun PIN, segreto, catalogo operatori, token Ticketing o
    /// contenuto di allegati; i JSON inclusi passano comunque per <see cref="IntegrityRedactor"/>.
    /// </summary>
    public static void ExportDiagnostics(string root, string zipPath, IntegrityReport? report = null)
    {
        root = Path.GetFullPath(root);
        report ??= Analyze(root);
        var dir = Path.GetDirectoryName(Path.GetFullPath(zipPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (IsInside(root, zipPath)) throw new InvalidOperationException("Lo zip diagnostico non può essere scritto dentro la cartella dati.");
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zfs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(zfs, ZipArchiveMode.Create);
        void AddText(string name, string text)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
            w.Write(text);
        }
        AddText("report.json", IntegrityReportWriter.ToJson(report));
        AddText("report.md", IntegrityReportWriter.ToMarkdown(report));

        var listing = new StringBuilder("path;bytes;lastWriteUtc;sha256\n");
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = Rel(root, f);
            var fi = new FileInfo(f);
            var area = AreaOf(rel);
            // contenuti sensibili o binari: solo nome e dimensione, mai hash di file dai quali si potrebbe dedurre un segreto
            var hash = area == "allegati" || rel.Contains("api-config", StringComparison.OrdinalIgnoreCase) ? "" : SafeHash(f) ?? "";
            listing.Append(rel).Append(';').Append(fi.Length).Append(';').Append(fi.LastWriteTimeUtc.ToString("O")).Append(';').Append(hash).Append('\n');
        }
        AddText("files.csv", listing.ToString());

        foreach (var rel in EnumerateDiagnosticFiles(root))
        {
            try
            {
                var text = Encoding.UTF8.GetString(JsonIo.ReadAllBytesShared(Full(root, rel)));
                AddText("meta/" + rel, IntegrityRedactor.RedactJson(text));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static IEnumerable<string> EnumerateDiagnosticFiles(string root)
    {
        foreach (var w in DiagnosticJsonWhitelist) if (File.Exists(Full(root, w))) yield return w;
        var testloom = Path.Combine(root, "_ditm");
        if (!Directory.Exists(testloom)) yield break;
        foreach (var f in Directory.EnumerateFiles(testloom, "*.json", SearchOption.AllDirectories))
        {
            var rel = Rel(root, f);
            if (rel.StartsWith("_ditm/quarantine/", StringComparison.OrdinalIgnoreCase) && !rel.Contains("/transactions/")) continue;
            var parts = rel.Split('/');
            var name = parts[^1];
            var ok = rel.StartsWith("_ditm/transactions/", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".pending.json", StringComparison.OrdinalIgnoreCase)
                     || name.Equals("forks.json", StringComparison.OrdinalIgnoreCase)
                     || rel.StartsWith("_ditm/sync-handshake/", StringComparison.OrdinalIgnoreCase)
                     || (rel.StartsWith("_ditm/master-v2/journal/", StringComparison.OrdinalIgnoreCase) && name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
            if (ok) yield return rel;
        }
    }
}
