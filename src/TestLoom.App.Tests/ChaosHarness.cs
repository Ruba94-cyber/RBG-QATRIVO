using System.Text;
using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;
using Xunit.Abstractions;

namespace TestLoom.App.Tests;

/// <summary>
/// Harness della suite chaos (tutto SIMULAZIONE su disco locale, NON OneDrive reale).
/// Usa i repository / WorkflowTransactionService / SharedWorkflowTransactionGuard REALI e il file system reale.
/// I guasti sono iniettati con meccanismi reali: file aperti FileShare.None, attributi read-only, contenuto troncato/vuoto/garbage,
/// rinomina della radice, directory rimosse, propagazione ritardata/disordinata/duplicata (OneDriveFolderSyncSimulator),
/// processi figli terminati (MultiPcHost), clock skew (SharedWorkflowTransactionGuard.OraUtc) e orologio monotono simulato.
/// Ogni scenario e' parametrizzato da un seed stampato nell'output: a parita' di seed la sequenza di scelte casuali e' identica.
/// </summary>
internal static class ChaosSeeds
{
    public static IEnumerable<object[]> Three() => [[20261211], [7], [424242]];
    public static IEnumerable<object[]> One() => [[20261211]];
}

internal static class ChaosRun
{
    public static void Execute(ITestOutputHelper output, string scenario, int seed, Action<ChaosEnv> body, int pairs = 3)
    {
        using var env = new ChaosEnv(seed, pairs);
        output.WriteLine($"CHAOS scenario={scenario} seed={seed} root={env.Root}");
        try { body(env); }
        catch (Exception)
        {
            output.WriteLine($"CHAOS FAILURE scenario={scenario} seed={seed} (rieseguire con lo stesso seed per riprodurre).");
            output.WriteLine(env.TraceText());
            output.WriteLine(env.ArtifactsText());
            throw;
        }
    }
}

/// <summary>Conflitto ottimistico: il record e' cambiato tra la lettura dell'operatore e il salvataggio.</summary>
internal sealed class ChaosConflictException(string message) : IOException(message);

internal sealed record ChaosSaveResult(bool Committed, string? Error, long? Revision);

/// <summary>Un workspace condiviso simulato (una cartella locale) con N coppie Test+NC salvate in un'unica WorkflowTransaction.</summary>
internal sealed class ChaosEnv : IDisposable
{
    public const string Foreign = "pc-federico-chaos";
    public string Root { get; }
    public DataPaths Paths { get; }
    public int Seed { get; }
    public Random Rng { get; }
    public int Pairs { get; }
    public TestMonotonicClock Clock { get; } = new();
    public TimeSpan Skew { get; private set; }
    public HashSet<string> ExpectedCorrupt { get; } = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _gate = new();
    private readonly List<string> _trace = [];
    private readonly Dictionary<int, (long Rev, string Desc, byte[] Tc, byte[] Nc)> _committed = new();
    private readonly Dictionary<int, int> _successes = new();
    private byte[] _operatorsBaseline = [];
    public int Violations { get; private set; }
    /// <summary>false = il PairSave non aggiorna l'oracolo (usato per fabbricare lo stato lasciato da un crash).</summary>
    public bool Record { get; set; } = true;

    /// <summary>Considera lo stato su disco della coppia k come committato (es. commit de facto dimostrato).</summary>
    public void AdoptPair(int k)
    {
        var tc = ReadTc(k)!;
        lock (_gate) { _committed[k] = (tc.RevisioneDati, tc.Descrizione, File.ReadAllBytes(TcPath(k)), File.ReadAllBytes(NcPath(k))); _successes[k] = (int)tc.RevisioneDati - 1; }
    }
    public IReadOnlyDictionary<int, int> Successes => _successes;

    public ChaosEnv(int seed, int pairs, string? rootOverride = null, bool seedData = true)
    {
        Seed = seed;
        Rng = new Random(seed);
        Pairs = pairs;
        Root = rootOverride ?? Path.Combine(Path.GetTempPath(), "TestLoom_Chaos_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Paths = new DataPaths(Root);
        Paths.EnsureStructure();
        SharedWorkflowTransactionGuard.Osservatore = Clock.CreateTracker();
        SharedWorkflowTransactionGuard.OraUtc = () => DateTime.UtcNow + Skew;

        if (!seedData) return;
        for (var k = 0; k < pairs; k++)
        {
            var tc = new TestCase { Uid = NextGuid(), Id = TcId(k), Componente = "ECM", Descrizione = "base", RevisioneDati = 1 };
            var nc = new NonConformita { Uid = NextGuid(), Id = NcId(k), Descrizione = "base", RevisioneDati = 1 };
            JsonIo.WriteAtomic(TcPath(k), tc);
            JsonIo.WriteAtomic(NcPath(k), nc);
            _committed[k] = (1, "base", File.ReadAllBytes(TcPath(k)), File.ReadAllBytes(NcPath(k)));
            _successes[k] = 0;
        }
        var operatori = new List<Operatore>
        {
            new() { Nome = "Mario Rossi", Iniziali = "MR", Ruolo = RuoloOperatore.Master },
            new() { Nome = "Anna Verdi", Iniziali = "AV", Ruolo = RuoloOperatore.Viewer },
            new() { Nome = "Luca Neri", Iniziali = "LN", Ruolo = RuoloOperatore.Viewer, Disattivo = true }
        };
        JsonIo.WriteAtomic(Paths.OperatoriFile, operatori);
        _operatorsBaseline = File.ReadAllBytes(Paths.OperatoriFile);
        JsonIo.WriteAtomic(Paths.VersionManifestFile, new VersionManifest { VersioneCorrente = "7.9.1" });
    }

    /// <summary>Dopo una sincronizzazione: considera lo stato su disco (gia' verificato altrove) come baseline committata.</summary>
    public void AdoptDiskAsCommitted()
    {
        for (var k = 0; k < Pairs; k++)
        {
            var tc = ReadTc(k)!;
            _committed[k] = (tc.RevisioneDati, tc.Descrizione, File.ReadAllBytes(TcPath(k)), File.ReadAllBytes(NcPath(k)));
            _successes[k] = (int)tc.RevisioneDati - 1;
        }
        _operatorsBaseline = File.ReadAllBytes(Paths.OperatoriFile);
    }

    public void Dispose()
    {
        SharedWorkflowTransactionGuard.Osservatore = new LockLeaseObservationTracker();
        SharedWorkflowTransactionGuard.OraUtc = () => DateTime.UtcNow;
        SharedWorkflowTransactionGuard.GraziaProvaMancante = TimeSpan.FromMinutes(10);
        SharedWorkflowTransactionGuard.GraziaLedgerNonVisibile = TimeSpan.FromMinutes(60);
        SharedWorkflowTransactionGuard.GraziaRipristinoBeforeImage = TimeSpan.FromMinutes(60);
        SharedWorkflowTransactionGuard.GraziaMarkerSenzaLease = TimeSpan.FromMinutes(30);
        try { Directory.Delete(WorkflowTransactionService.WorkspaceDirectory(Root), recursive: true); } catch { }
        try { Directory.Delete(Root, recursive: true); } catch { }
    }

    private Guid NextGuid() { var b = new byte[16]; Rng.NextBytes(b); return new Guid(b); }
    public static string TcId(int k) => $"T-CH-{k:D3}";
    public static string NcId(int k) => $"NC-CH-{k:D3}";
    public string TcPath(int k) => Paths.TestCaseFile("ECM", TcId(k));
    public string NcPath(int k) => Paths.NonConformitaFile(NcId(k));
    public string MarkersDir => Path.Combine(Root, "_ditm", "transactions");
    public string MarkerPath(Guid id) => Path.Combine(MarkersDir, $"{id:N}.pending.json");
    public string LocalTxDir => WorkflowTransactionService.WorkspaceDirectory(Root);
    public string ArtifactsText()
    {
        var sb = new StringBuilder("ARTIFACTS:" + Environment.NewLine);
        foreach (var d in new[] { MarkersDir, LocalTxDir })
            if (Directory.Exists(d))
                foreach (var f in Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories).Take(60)) sb.AppendLine("  " + f);
        return sb.ToString();
    }
    public void Log(string s) { lock (_gate) _trace.Add($"[{DateTime.UtcNow:HH:mm:ss.fff}] {s}"); }
    public string TraceText()
    { lock (_gate)
        {
            var seen = new HashSet<string>();
            var lines = _trace.Where(l => seen.Add(l[(l.IndexOf(']') + 1)..].Length > 160 ? l[(l.IndexOf(']') + 1)..][..160] : l[(l.IndexOf(']') + 1)..])).Take(120);
            return string.Join(Environment.NewLine, lines);
        }
    }

    public TestCase? ReadTc(int k) => JsonIo.TryRead<TestCase>(TcPath(k), out _);
    public NonConformita? ReadNc(int k) => JsonIo.TryRead<NonConformita>(NcPath(k), out _);

    /// <summary>Salvataggio multi-file (Test + NC) in una WorkflowTransaction reale. hook(fase) permette di fotografare o guastare lo stato.</summary>
    /// <summary>False = marker come lo scrivono le versioni fino alla 7.9.5 (il secondo file compare solo quando viene toccato).</summary>
    public bool ProteggiUltimoFile { get; set; } = true;

    public ChaosSaveResult PairSave(int k, string desc, long? expectedRev = null, Action<string>? hook = null)
    {
        WorkflowTransactionService.WorkflowTransactionScope? tx = null;
        try
        {
            tx = WorkflowTransactionService.Begin(Paths, $"chaos-pair-{k}");
            hook?.Invoke("afterMarker");
            var tc = JsonIo.TryRead<TestCase>(TcPath(k), out var e1) ?? throw new InvalidDataException($"tc illeggibile: {e1}");
            var nc = JsonIo.TryRead<NonConformita>(NcPath(k), out var e2) ?? throw new InvalidDataException($"nc illeggibile: {e2}");
            if (expectedRev.HasValue && tc.RevisioneDati != expectedRev.Value)
                throw new ChaosConflictException($"conflitto: atteso rev {expectedRev}, trovato {tc.RevisioneDati}");
            var next = tc.RevisioneDati + 1;
            if (ProteggiUltimoFile) WorkflowTransactionService.ProteggiUltimoFile(NcPath(k)); // come i salvataggi reali dell'app
            WorkflowTransactionService.ProtectFile(TcPath(k));
            hook?.Invoke("afterCapture1");
            tc.RevisioneDati = next; tc.Descrizione = desc;
            JsonIo.WriteAtomic(TcPath(k), tc);
            var tcBytes = File.ReadAllBytes(TcPath(k));
            hook?.Invoke("afterWrite1");
            WorkflowTransactionService.ProtectFile(NcPath(k));
            hook?.Invoke("afterCapture2");
            nc.RevisioneDati = next; nc.Descrizione = desc;
            JsonIo.WriteAtomic(NcPath(k), nc);
            var ncBytes = File.ReadAllBytes(NcPath(k));
            hook?.Invoke("afterWrite2");
            hook?.Invoke("beforeReceipt");
            tx.Commit();
            if (Record) lock (_gate)
            {
                if (!_committed.TryGetValue(k, out var cur) || cur.Rev < next) _committed[k] = (next, desc, tcBytes, ncBytes);
                _successes[k] = _successes.GetValueOrDefault(k) + 1;
            }
            hook?.Invoke("afterCommit");
            Log($"pair {k} committed rev {next} '{desc}'");
            return new(true, null, next);
        }
        catch (Exception ex)
        {
            Log($"pair {k} NOT committed: {ex}");
            return new(false, ex.GetType().Name + ": " + ex.Message + (ex.InnerException != null ? " <= " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message : ""), null);
        }
        finally
        {
            try { tx?.Dispose(); }
            catch (Exception ex) { Log($"pair {k} dispose/rollback error: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    // ---------- Orologio ----------
    public void AdvanceMinutes(double minutes)
    {
        Clock.Advance(TimeSpan.FromMinutes(minutes));
        Skew += TimeSpan.FromMinutes(minutes);
    }
    public void SetSkew(TimeSpan skew) => Skew = skew;

    /// <summary>Un secondo ChaosEnv (peer) sovrascrive i seam statici del guard: questo metodo li riassegna a QUESTO ambiente.</summary>
    public void Rebind()
    {
        SharedWorkflowTransactionGuard.Osservatore = Clock.CreateTracker();
        SharedWorkflowTransactionGuard.OraUtc = () => DateTime.UtcNow + Skew;
    }

    /// <summary>Esegue il guard come farebbe un altro PC (retry ogni stepMinutes di tempo simulato) finche' non sblocca. Ritorna i minuti simulati serviti.</summary>
    public double DriveGuardUntilClear(double maxMinutes = 125, double stepMinutes = 5)
    {
        double elapsed = 0;
        while (true)
        {
            try { SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(Paths, "chaos"); return elapsed; }
            catch (IOException) when (elapsed < maxMinutes)
            {
                AdvanceMinutes(stepMinutes);
                elapsed += stepMinutes;
            }
        }
    }

    /// <summary>Barriera sul percorso di SCRITTURA (le letture non sono più bloccate da un marker scaduto: vedi LetturaNonBloccata).</summary>
    public bool GuardBlocks(out string message)
    {
        try { SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(Paths, "chaos"); message = ""; return false; }
        catch (IOException ex) { message = ex.Message; return true; }
    }

    public bool ReadBlocks(out string message) => !SharedWorkflowTransactionGuard.CanReadConsistently(Paths, out message);

    // ---------- Snapshot (stato esatto degli artefatti a una fase) ----------
    public sealed record Snapshot(Dictionary<string, byte[]> Shared, Dictionary<string, byte[]> Local);

    public Snapshot TakeSnapshot() => new(Copy(Root), Directory.Exists(LocalTxDir) ? Copy(LocalTxDir) : new());

    public void Restore(Snapshot s)
    {
        WipeDir(Root);
        Write(Root, s.Shared);
        WipeDir(LocalTxDir);
        Write(LocalTxDir, s.Local);
        Directory.CreateDirectory(Root);
    }

    private static Dictionary<string, byte[]> Copy(string dir)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { map[Path.GetRelativePath(dir, f)] = JsonIo.ReadAllBytesShared(f); }
            catch (IOException) { }
        }
        return map;
    }

    private static void Write(string dir, Dictionary<string, byte[]> files)
    {
        foreach (var (rel, bytes) in files)
        {
            var p = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, bytes);
        }
    }

    private static void WipeDir(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(f, FileAttributes.Normal);
            File.Delete(f);
        }
        foreach (var d in Directory.EnumerateDirectories(dir)) Directory.Delete(d, recursive: true);
    }

    // ---------- PC proprietario "altrove" ----------
    public Guid CurrentMarkerId()
    {
        var f = Directory.EnumerateFiles(MarkersDir, "*.pending.json").Single();
        return Guid.Parse(Path.GetFileName(f).Split('.')[0]);
    }

    public WorkflowTransactionMarker ReadMarker(Guid id) =>
        JsonSerializer.Deserialize<WorkflowTransactionMarker>(JsonIo.ReadAllBytesShared(MarkerPath(id)), JsonIo.Options)!;

    public void WriteMarker(WorkflowTransactionMarker m) =>
        File.WriteAllBytes(MarkerPath(m.Id), JsonSerializer.SerializeToUtf8Bytes(m, JsonIo.Options));

    /// <summary>Trasforma il marker (e il suo ledger) in quello di un altro PC il cui stato locale (before-image) non e' disponibile.</summary>
    public void MakeOwnerForeign(Guid id, double heartbeatAgeMinutes = 30, bool moveLedger = true)
    {
        var m = ReadMarker(id);
        var local = m.DeviceId;
        m.DeviceId = Foreign; m.Device = "FEDERICO";
        m.HeartbeatUtc = DateTime.UtcNow - TimeSpan.FromMinutes(heartbeatAgeMinutes);
        WriteMarker(m);
        if (moveLedger)
        {
            var from = LedgerDir(local); var to = LedgerDir(Foreign);
            if (Directory.Exists(from) && !Directory.Exists(to)) Directory.Move(from, to);
            else if (Directory.Exists(from))
            {   // il ledger remoto esiste gia': unisce le ricevute del proprietario
                var cur = Path.Combine(to, "current.ndjson");
                File.AppendAllText(cur, Environment.NewLine + File.ReadAllText(Path.Combine(from, "current.ndjson")).Trim() + Environment.NewLine);
                Directory.Delete(from, true);
            }
        }
        try { Directory.Delete(LocalTxDir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    public string LedgerDir(string device) =>
        Path.Combine(MarkersDir, "committed", string.Concat(device.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')));

    /// <summary>Pubblica nel ledger del PC remoto una ricevuta qualsiasi: il ledger risulta visibile e la ricevuta cercata "assente certificata".</summary>
    public void SeedForeignLedger()
    {
        var bytes = new byte[] { 1 };
        WorkflowCommitLedgerService.Publish(Paths, new WorkflowTransactionCommitReceipt
        {
            Id = Guid.NewGuid(), StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow, DeviceId = Foreign, Device = "FEDERICO",
            Description = "altra",
            Entries = [new WorkflowTransactionCommitEntry
            {
                RelativePath = WorkflowTransactionVisibilityService.NormalizeRelativePath(Root, Paths.NonConformitaFile("NC-ALTRA")),
                FinalSha256 = WorkflowTransactionVisibilityService.Hash(bytes), LogicallyDeleted = false
            }]
        });
    }

    // ---------- Integrita' ----------
    /// <summary>Asserzioni finali: JSON validi, nessun commit perso, nessuna sovrascrittura silenziosa, nessun id duplicato, operatori invariati, nessun marker bloccante.</summary>
    public void AssertIntegrity(string where, bool markersMustBeClear = true, bool pairsAtomic = true, bool noLocalTx = true)
    {
        var problems = new List<string>();
        foreach (var f in Directory.EnumerateFiles(Root, "*.json", SearchOption.AllDirectories))
        {
            if (ExpectedCorrupt.Contains(f)) continue;
            try { using var _ = JsonDocument.Parse(JsonIo.ReadAllBytesShared(f)); }
            catch (Exception ex) { problems.Add($"JSON non valido: {Path.GetRelativePath(Root, f)} ({ex.GetType().Name})"); }
        }

        var uids = new HashSet<Guid>(); var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var k = 0; k < Pairs; k++)
        {
            var tc = ReadTc(k); var nc = ReadNc(k);
            if (tc == null || nc == null) { problems.Add($"pair {k}: file Test/NC non leggibile"); continue; }
            if (!uids.Add(tc.Uid) || !uids.Add(nc.Uid)) problems.Add($"pair {k}: Uid duplicato");
            if (!ids.Add(tc.Id) || !ids.Add(nc.Id)) problems.Add($"pair {k}: Id duplicato");
            if (pairsAtomic && tc.RevisioneDati != nc.RevisioneDati)
                problems.Add($"pair {k}: commit parziale visibile (Test rev {tc.RevisioneDati} != NC rev {nc.RevisioneDati})");
            var (rev, desc, tcB, ncB) = _committed[k];
            if (tc.RevisioneDati < rev) problems.Add($"pair {k}: commit PERSO (rev disco {tc.RevisioneDati} < committata {rev})");
            else if (tc.RevisioneDati > rev) problems.Add($"pair {k}: dati NON committati visibili (rev disco {tc.RevisioneDati} > committata {rev})");
            else if (!File.ReadAllBytes(TcPath(k)).SequenceEqual(tcB)) problems.Add($"pair {k}: byte del Test diversi dall'ultimo commit");
            if (pairsAtomic && nc.RevisioneDati == rev && !File.ReadAllBytes(NcPath(k)).SequenceEqual(ncB))
                problems.Add($"pair {k}: byte della NC diversi dall'ultimo commit");
            if (rev - 1 != _successes.GetValueOrDefault(k)) problems.Add($"pair {k}: rev committata {rev} != 1 + successi {_successes.GetValueOrDefault(k)} (aggiornamento perso/duplicato)");
        }
        if (!File.ReadAllBytes(Paths.OperatoriFile).SequenceEqual(_operatorsBaseline)) problems.Add("operatori.json modificato");

        if (markersMustBeClear)
        {
            if (Directory.Exists(MarkersDir) && Directory.EnumerateFiles(MarkersDir, "*.pending.json").Any())
                problems.Add("marker .pending.json ancora presente oltre la grazia definita");
            if (GuardBlocks(out var msg)) problems.Add($"guard ancora bloccante: {msg}");
        }
        if (noLocalTx && Directory.Exists(LocalTxDir) && Directory.EnumerateDirectories(LocalTxDir, "tx-*").Any())
            problems.Add("directory di recovery locale tx-* ancora presente");

        Violations += problems.Count;
        Assert.True(problems.Count == 0, $"INTEGRITA' [{where}] seed={Seed}: {string.Join(" | ", problems)}");
    }
}

/// <summary>Iniettori di guasto reali.</summary>
internal static class ChaosFault
{
    /// <summary>Apre il file con FileShare.None (antivirus / client sync). Disposable libera. holdMs&gt;0 lo libera da solo dopo il tempo reale indicato.</summary>
    public static IDisposable Lock(string path, int holdMs = 0)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (holdMs > 0) _ = Task.Run(async () => { await Task.Delay(holdMs); try { fs.Dispose(); } catch { } });
        return fs;
    }

    public static void Truncate(string path, int keepBytes)
    {
        var all = File.ReadAllBytes(path);
        File.WriteAllBytes(path, all.Take(Math.Min(keepBytes, all.Length)).ToArray());
    }

    public static void Zero(string path) => File.WriteAllBytes(path, []);

    public static void Garbage(string path, Random rng)
    {
        var b = new byte[64 + rng.Next(64)]; rng.NextBytes(b);
        File.WriteAllBytes(path, b);
    }

    public static IDisposable ReadOnly(string path)
    {
        File.SetAttributes(path, FileAttributes.ReadOnly);
        return new Undo(() => { try { File.SetAttributes(path, FileAttributes.Normal); } catch { } });
    }

    private sealed class Undo(Action a) : IDisposable { public void Dispose() => a(); }
}

/// <summary>Un "PC" reale: processo TestLoom.App.MultiPcHost separato (device id, indici locali e transazioni locali propri). Puo' essere terminato (Kill = alimentazione tolta).</summary>
internal sealed class ChaosHost : IDisposable
{
    private readonly System.Diagnostics.Process _p;
    public string DeviceId { get; }
    public bool CartellaValida { get; }
    private readonly object _io = new();

    public ChaosHost(string shared, string local)
    {
        Directory.CreateDirectory(local);
        var psi = new System.Diagnostics.ProcessStartInfo(Locate())
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        psi.ArgumentList.Add("--shared"); psi.ArgumentList.Add(shared);
        psi.ArgumentList.Add("--local"); psi.ArgumentList.Add(local);
        _p = System.Diagnostics.Process.Start(psi)!;
        var line = ReadLine(TimeSpan.FromSeconds(60)) ?? throw new TimeoutException("host: nessun ready");
        var ready = System.Text.Json.Nodes.JsonNode.Parse(line)!.AsObject();
        DeviceId = ready["deviceId"]!.GetValue<string>();
        CartellaValida = ready["cartellaValida"]!.GetValue<bool>();
    }

    private string? ReadLine(TimeSpan t) { var task = _p.StandardOutput.ReadLineAsync(); return task.Wait(t) ? task.Result : null; }

    /// <summary>Invia un comando; ok=false se il comando e' fallito (eccezione nell'host) o l'host e' morto.</summary>
    public (bool Ok, System.Text.Json.Nodes.JsonObject? Reply, string? Error) TrySend(System.Text.Json.Nodes.JsonObject cmd, int timeoutSec = 60)
    {
        lock (_io)
        {
            try
            {
                _p.StandardInput.WriteLine(cmd.ToJsonString()); _p.StandardInput.Flush();
                var line = ReadLine(TimeSpan.FromSeconds(timeoutSec));
                if (line == null) return (false, null, "nessuna risposta (host morto/bloccato)");
                var o = System.Text.Json.Nodes.JsonNode.Parse(line)!.AsObject();
                return o["ok"]?.GetValue<bool>() == true ? (true, o, null) : (false, o, o["errore"]?.ToString() ?? line);
            }
            catch (Exception ex) { return (false, null, ex.GetType().Name + ": " + ex.Message); }
        }
    }

    public (bool Ok, System.Text.Json.Nodes.JsonObject? Reply, string? Error) Send(string cmd, params (string K, object V)[] args)
    {
        var o = new System.Text.Json.Nodes.JsonObject { ["cmd"] = cmd };
        foreach (var (k, v) in args) o[k] = System.Text.Json.Nodes.JsonValue.Create(v);
        return TrySend(o);
    }

    public void Kill() { try { _p.Kill(entireProcessTree: true); _p.WaitForExit(5000); } catch { } }
    public bool HasExited => _p.HasExited;

    public void Dispose()
    {
        try { if (!_p.HasExited) { _p.StandardInput.Close(); if (!_p.WaitForExit(3000)) _p.Kill(true); } } catch { }
        _p.Dispose();
    }

    private static string Locate()
    {
        var name = OperatingSystem.IsWindows() ? "TestLoom.App.MultiPcHost.exe" : "TestLoom.App.MultiPcHost";
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !d.Name.Equals("src", StringComparison.OrdinalIgnoreCase)) d = d.Parent;
        var hostDir = Path.Combine(d!.FullName, "TestLoom.App.MultiPcHost");
        return Directory.EnumerateFiles(hostDir, name, SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).First();
    }
}
