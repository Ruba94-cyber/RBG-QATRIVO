using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TestLoom.App.Services;

/// <summary>File immutabile di una modifica accodata (<c>seq-id.change.json</c>). Il checksum copre header e payload.</summary>
public sealed class PendingChangeFile
{
    public int Schema { get; set; } = 1;
    public Guid ChangeId { get; set; }
    public long Sequence { get; set; }
    public PendingChangeEntityType EntityType { get; set; }
    public Guid EntityUid { get; set; }
    public string EntityId { get; set; } = "";
    public long BaseRevision { get; set; }
    public string BaseHash { get; set; } = "";
    public string OperatorName { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string CandidateJson { get; set; } = "";
    public string? BaseJson { get; set; }
    /// <summary>Modifica da cui questa deriva (catena di editing). Entra nel checksum solo se valorizzata: i file scritti prima restano validi.</summary>
    public Guid? ParentChangeId { get; set; }
    public string Sha256 { get; set; } = "";

    internal string ComputeChecksum()
    {
        var sb = new StringBuilder();
        sb.Append(Schema).Append('|').Append(ChangeId.ToString("N")).Append('|').Append(Sequence).Append('|')
          .Append((int)EntityType).Append('|').Append(EntityUid.ToString("N")).Append('|').Append(EntityId).Append('|')
          .Append(BaseRevision).Append('|').Append(BaseHash).Append('|').Append(OperatorName).Append('|').Append(DeviceId)
          .Append('|').Append(CreatedUtc.Ticks).Append('|').Append(CandidateJson).Append('|').Append(BaseJson ?? "");
        if (ParentChangeId is Guid parent) sb.Append("|P:").Append(parent.ToString("N"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}

/// <summary>Transizione di stato accodata (<c>seq-id.state-NNN.json</c>): mai riscritta, vince il numero piu' alto valido.</summary>
public sealed class PendingChangeStateFile
{
    public int Schema { get; set; } = 1;
    public Guid ChangeId { get; set; }
    public int Number { get; set; }
    public PendingChangeState State { get; set; }
    public string Reason { get; set; } = "";
    public int Attempts { get; set; }
    public DateTime AtUtc { get; set; }
    public string Sha256 { get; set; } = "";

    internal string ComputeChecksum() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{Schema}|{ChangeId:N}|{Number}|{(int)State}|{Reason}|{Attempts}|{AtUtc.Ticks}")));
}

/// <summary>Modifica accodata + stato corrente, come la vede il servizio di replay.</summary>
public sealed class PendingChangeEntry
{
    public PendingChangeFile Change { get; }
    public PendingChangeState State { get; internal set; } = PendingChangeState.Pending;
    public string Reason { get; internal set; } = "";
    public int Attempts { get; internal set; }
    public DateTime UpdatedUtc { get; internal set; }
    internal int StateNumber { get; set; }
    internal string BaseName { get; }

    // Ultimo stato PERSISTITO su disco (un Pending->Pending con lo stesso motivo non produce un nuovo file di stato).
    internal PendingChangeState PersistedState { get; set; } = PendingChangeState.Pending;
    internal string PersistedReason { get; set; } = "";
    internal int PersistedAttempts { get; set; }

    /// <summary>Tentativi di replay falliti in modo transitorio oltre la soglia: l'elemento resta Pending (mai Rejected) ma richiede attenzione.</summary>
    public bool RichiedeAttenzione => State == PendingChangeState.Pending && Attempts >= LocalPendingChangeQueue.RetryAttentionThreshold;

    internal PendingChangeEntry(PendingChangeFile change, string baseName)
    {
        Change = change; BaseName = baseName; UpdatedUtc = change.CreatedUtc;
    }

    public Guid ChangeId => Change.ChangeId;
    public long Sequence => Change.Sequence;
    public Guid EntityUid => Change.EntityUid;

    internal PendingChangeInfo ToInfo() => new(Change.ChangeId, Change.Sequence, Change.EntityType, Change.EntityUid, Change.EntityId,
        Change.BaseRevision, Change.OperatorName, Change.DeviceId, Change.CreatedUtc, State, Reason, Attempts, UpdatedUtc, RichiedeAttenzione);
}

/// <summary>
/// Coda locale persistente delle modifiche non scrivibili ora sul workspace condiviso. Una cartella per workspace sotto
/// <see cref="WorkspaceLocalPaths"/>; un file per modifica (payload immutabile, SHA-256) piu' file di transizione di stato
/// append-only. Ogni scrittura e' temp + fsync + rename atomico: <see cref="Enqueue"/> ritorna solo a dato durevole.
/// All'apertura i file senza checksum valido (scritture a meta', corruzioni) vengono messi in quarantena, mai cancellati.
/// </summary>
public sealed class LocalPendingChangeQueue : ILocalPendingChangeQueue
{
    public const string QuarantineFolderName = "quarantine";
    public const string ArchiveFolderName = "applied-archive";

    /// <summary>Dopo questo numero di tentativi di replay falliti in modo transitorio l'elemento e' segnalato "richiede attenzione" (UI/health), senza essere rifiutato.</summary>
    public const int RetryAttentionThreshold = 20;

    private readonly object _gate = new();
    private readonly Dictionary<Guid, PendingChangeEntry> _items = new();
    private readonly Func<DateTime> _utcNow;
    private long _nextSequence;

    public string Directory { get; }
    public string QuarantineDirectory => Path.Combine(Directory, QuarantineFolderName);
    public event EventHandler? Changed;

    /// <summary>Solo test: chiamato dopo il flush del temp e prima del rename; un'eccezione simula un crash a meta' scrittura.</summary>
    internal static Action<string>? AfterTempFlushedForTests;

    public static string DefaultDirectory(string sharedRoot, string? localBaseDirectory = null) =>
        Path.Combine(WorkspaceLocalPaths.GetWorkspaceDirectory(sharedRoot, localBaseDirectory), "pending-changes");

    public LocalPendingChangeQueue(string directory, Func<DateTime>? utcNow = null)
    {
        Directory = directory;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        System.IO.Directory.CreateDirectory(directory);
        Recover();
    }

    // ------------------------------------------------------------------ interfaccia pubblica

    public int PendingCount { get { lock (_gate) return _items.Values.Count(i => i.State is PendingChangeState.Pending or PendingChangeState.Replaying); } }

    public int AttentionCount { get { lock (_gate) return _items.Values.Count(i => i.State is PendingChangeState.Conflict or PendingChangeState.Rejected || i.RichiedeAttenzione); } }

    public IReadOnlyList<PendingChangeInfo> Snapshot()
    {
        lock (_gate) return _items.Values.OrderBy(i => i.Sequence).Select(i => i.ToInfo()).ToList();
    }

    public PendingChangeReceipt Enqueue(PendingChangeRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        var loc = LocalizationService.Instance;
        if (request.Operation != PendingChangeOperation.Save)
            throw new PendingChangeNotQueueableException(string.Format(loc.Traduci("PendingOperazioneNonAccodabileFmt"), request.Operation));
        if (request.EntityType != PendingChangeEntityType.Test)
            throw new PendingChangeNotQueueableException(string.Format(loc.Traduci("PendingTipoNonSupportatoFmt"), request.EntityType));
        if (request.EntityUid == Guid.Empty || string.IsNullOrWhiteSpace(request.CandidateJson) || string.IsNullOrWhiteSpace(request.OperatorName))
            throw new ArgumentException("Richiesta di accodamento incompleta (uid, payload e operatore sono obbligatori).", nameof(request));

        PendingChangeReceipt receipt;
        lock (_gate)
        {
            if (_items.TryGetValue(request.ChangeId, out var existing))
                return new PendingChangeReceipt(existing.ChangeId, existing.Sequence, ChangePath(existing.BaseName), GiaPresente: true);

            var file = new PendingChangeFile
            {
                ChangeId = request.ChangeId,
                Sequence = _nextSequence + 1,
                EntityType = request.EntityType,
                EntityUid = request.EntityUid,
                EntityId = request.EntityId,
                BaseRevision = request.BaseRevision,
                BaseHash = request.BaseHash,
                OperatorName = request.OperatorName,
                DeviceId = string.IsNullOrWhiteSpace(request.DeviceId) ? DeviceIdentityService.GetOrCreate() : request.DeviceId!,
                CreatedUtc = _utcNow(),
                CandidateJson = request.CandidateJson,
                BaseJson = request.BaseJson,
                ParentChangeId = request.ParentChangeId
            };
            file.Sha256 = file.ComputeChecksum();
            var baseName = $"{file.Sequence:D12}-{file.ChangeId:N}";
            var path = ChangePath(baseName);
            DurableWrite(path, JsonSerializer.SerializeToUtf8Bytes(file, JsonIo.Options), overwrite: false);
            _nextSequence = file.Sequence;
            _items[file.ChangeId] = new PendingChangeEntry(file, baseName);
            receipt = new PendingChangeReceipt(file.ChangeId, file.Sequence, path, GiaPresente: false);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return receipt;
    }

    // ------------------------------------------------------------------ API per il replay

    public PendingChangeEntry? Get(Guid changeId)
    {
        lock (_gate) return _items.GetValueOrDefault(changeId);
    }

    /// <summary>Modifiche con lo stato richiesto, in ordine di arrivo (sequenza).</summary>
    public IReadOnlyList<PendingChangeEntry> GetByState(params PendingChangeState[] states)
    {
        lock (_gate) return _items.Values.Where(i => states.Contains(i.State)).OrderBy(i => i.Sequence).ToList();
    }

    /// <summary>Tutte le modifiche (qualunque stato) dell'entita', in ordine di arrivo.</summary>
    public IReadOnlyList<PendingChangeEntry> GetForEntity(Guid entityUid)
    {
        lock (_gate) return _items.Values.Where(i => i.EntityUid == entityUid).OrderBy(i => i.Sequence).ToList();
    }

    /// <summary>Registra una transizione (file append-only, durevole). Idempotente se lo stato e' gia' quello richiesto
    /// con la stessa motivazione. Ritorna false se la transizione e' un no-op.</summary>
    public bool Transition(Guid changeId, PendingChangeState to, string reason, bool countAttempt = false)
    {
        PendingChangeEntry entry;
        lock (_gate)
        {
            if (!_items.TryGetValue(changeId, out entry!)) throw new KeyNotFoundException($"Modifica {changeId} non presente in coda.");
            if (entry.State == to && !countAttempt) return false;
            if (!IsLegal(entry.State, to))
                throw new InvalidOperationException($"Transizione non ammessa {entry.State} -> {to} per la modifica {changeId}.");
            if (to == PendingChangeState.Replaying)
            {
                // Replaying e' uno stato transitorio solo in memoria: se il processo muore la modifica riparte da Pending e
                // l'applier (idempotente) riconosce un'eventuale scrittura gia' avvenuta. Evita un fsync per modifica.
                entry.State = to; entry.Reason = reason ?? ""; entry.UpdatedUtc = _utcNow();
                if (countAttempt) entry.Attempts++;
                return true;
            }
            // Pending -> Pending con motivo identico all'ultimo persistito (RetryLater a ogni passaggio): nessun nuovo state-NNN.json, solo memoria.
            // Si persiste di nuovo SOLO quando cambia il motivo o quando il contatore attraversa la soglia "richiede attenzione" (deve sopravvivere al riavvio).
            if (to == PendingChangeState.Pending && entry.PersistedState == PendingChangeState.Pending &&
                string.Equals(entry.PersistedReason, reason ?? "", StringComparison.Ordinal) &&
                !(entry.Attempts + (countAttempt ? 1 : 0) >= RetryAttentionThreshold && entry.PersistedAttempts < RetryAttentionThreshold))
            {
                entry.State = to; entry.Reason = reason ?? ""; entry.UpdatedUtc = _utcNow();
                if (countAttempt) entry.Attempts++;
                return true;
            }
            var next = new PendingChangeStateFile
            {
                ChangeId = changeId,
                Number = entry.StateNumber + 1,
                State = to,
                Reason = reason ?? "",
                Attempts = entry.Attempts + (countAttempt ? 1 : 0),
                AtUtc = _utcNow()
            };
            next.Sha256 = next.ComputeChecksum();
            // Conflict/Rejected sono decisioni per l'operatore/Master: scritte con fsync. Applied/Pending si possono ricostruire
            // (idempotenza dell'applier), quindi usano solo temp + rename atomico, senza flush forzato.
            DurableWrite(StatePath(entry.BaseName, next.Number), JsonSerializer.SerializeToUtf8Bytes(next, JsonIo.Options),
                overwrite: false, durable: to is PendingChangeState.Conflict or PendingChangeState.Rejected);
            entry.State = next.State; entry.Reason = next.Reason; entry.Attempts = next.Attempts;
            entry.UpdatedUtc = next.AtUtc; entry.StateNumber = next.Number;
            entry.PersistedState = next.State; entry.PersistedReason = next.Reason; entry.PersistedAttempts = next.Attempts;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Riporta a Pending, solo in memoria, le modifiche rimaste Replaying (stato transitorio mai persistito): dopo un
    /// passaggio interrotto da un errore di disco o all'avvio di un nuovo passaggio. Nessuna scrittura: non puo' fallire.
    /// L'applier e' idempotente, quindi un eventuale Save gia' avvenuto viene riconosciuto al replay successivo.</summary>
    public int ResetReplayingToPending()
    {
        var n = 0;
        lock (_gate)
            foreach (var e in _items.Values)
                if (e.State == PendingChangeState.Replaying) { e.State = PendingChangeState.Pending; e.UpdatedUtc = _utcNow(); n++; }
        return n;
    }

    private static bool IsLegal(PendingChangeState from, PendingChangeState to) => from switch
    {
        PendingChangeState.Pending => to is PendingChangeState.Replaying or PendingChangeState.Rejected or PendingChangeState.Applied or PendingChangeState.Conflict,
        PendingChangeState.Replaying => to is PendingChangeState.Pending or PendingChangeState.Applied or PendingChangeState.Conflict or PendingChangeState.Rejected,
        PendingChangeState.Conflict => to is PendingChangeState.Pending or PendingChangeState.Applied or PendingChangeState.Rejected,
        _ => false   // Applied e Rejected sono terminali (Rejected resta per la revisione del Master)
    };

    /// <summary>Sposta nell'archivio locale le modifiche Applied piu' vecchie di <paramref name="olderThan"/>. Non cancella nulla.</summary>
    public int ArchiveApplied(TimeSpan olderThan)
    {
        var limit = _utcNow() - olderThan;
        List<PendingChangeEntry> toMove;
        lock (_gate) toMove = _items.Values.Where(i => i.State == PendingChangeState.Applied && i.UpdatedUtc < limit).ToList();
        if (toMove.Count == 0) return 0;
        var archive = Path.Combine(Directory, ArchiveFolderName);
        System.IO.Directory.CreateDirectory(archive);
        var moved = 0;
        foreach (var entry in toMove)
        {
            try
            {
                foreach (var f in System.IO.Directory.EnumerateFiles(Directory, entry.BaseName + ".*").ToList())
                    File.Move(f, Path.Combine(archive, Path.GetFileName(f)), overwrite: true);
                lock (_gate) _items.Remove(entry.ChangeId);
                moved++;
            }
            catch (IOException) { /* riprovera' alla prossima apertura */ }
        }
        if (moved > 0) Changed?.Invoke(this, EventArgs.Empty);
        return moved;
    }

    // ------------------------------------------------------------------ recovery all'apertura

    private string ChangePath(string baseName) => Path.Combine(Directory, baseName + ".change.json");
    private string StatePath(string baseName, int number) => Path.Combine(Directory, $"{baseName}.state-{number:D3}.json");

    /// <summary>Un .tmp piu' recente di cosi' puo' essere la scrittura in corso di un'altra istanza dello stesso PC: non si tocca.</summary>
    internal static readonly TimeSpan TempGracePeriod = TimeSpan.FromMinutes(10);
    private static readonly int[] ReadBackoffMs = { 50, 200, 600 };

    /// <summary>File che non si sono potuti leggere per un errore di I/O persistente: restano dove sono (mai in quarantena) e si riprovano.</summary>
    private readonly List<string> _unreadable = new();

    private void Recover()
    {
        // Un .tmp vecchio e libero e' una scrittura mai completata: il chiamante non ha mai ricevuto la ricevuta "salvato in
        // locale". Non si cancella, si mette in quarantena (potrebbe contenere l'ultimo lavoro dell'operatore). Un .tmp recente
        // o con l'handle ancora aperto e' la scrittura in corso di un'altra istanza dello stesso PC: non si tocca.
        foreach (var tmp in System.IO.Directory.EnumerateFiles(Directory, "*.tmp").ToList())
            if (TempIsAbandoned(tmp)) Quarantine(tmp);

        LoadChangeFiles();
        LoadStateFiles();
    }

    private bool TempIsAbandoned(string tmp)
    {
        try
        {
            var age = _utcNow() - File.GetLastWriteTimeUtc(tmp);
            if (age < TempGracePeriod) return false;
            using var probe = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.None);   // handle altrui aperto -> IOException
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Riprova i file illeggibili per un errore di I/O persistente (al replay successivo). Ritorna quanti ne ha caricati.
    /// I retry di lettura (fino a ~850 ms per file) avvengono FUORI da _gate: il lock serve solo ad aggiornare _items.</summary>
    internal int RetryUnreadable()
    {
        string[] pending;
        lock (_gate) { if (_unreadable.Count == 0) return 0; pending = _unreadable.ToArray(); _unreadable.Clear(); }

        // Fase 1 (senza lock): lettura dei file con i retry.
        var letti = new List<(string Path, byte[] Bytes)>();
        var ancoraIllegibili = new List<string>();
        foreach (var path in pending)
        {
            try
            {
                if (!File.Exists(path)) continue;
                letti.Add((path, ReadAllBytesWithRetry(path)));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ancoraIllegibili.Add(path);
                CrashLogService.Registra("Coda locale: file ancora non leggibile (non in quarantena)", ex);
            }
        }

        // Fase 2 (lock breve): applicazione delle modifiche appena lette.
        int before;
        var nuoveBase = new List<string>();
        lock (_gate)
        {
            before = _items.Count;
            _unreadable.AddRange(ancoraIllegibili.Where(p => !_unreadable.Contains(p)));
            foreach (var (path, bytes) in letti)
            {
                if (path.EndsWith(".change.json", StringComparison.Ordinal))
                {
                    var n = _items.Count;
                    LoadChangeFile(path, bytes);
                    if (_items.Count > n) nuoveBase.Add(Path.GetFileName(path)[..^".change.json".Length]);
                }
            }
        }

        // Fase 3 (senza lock): stati delle modifiche appena caricate + stati che erano illeggibili.
        var statiLetti = new List<(string Path, byte[]? Bytes)>();
        var stati = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, _) in letti) if (!path.EndsWith(".change.json", StringComparison.Ordinal)) stati.Add(path);
        foreach (var baseName in nuoveBase)
            foreach (var f in System.IO.Directory.EnumerateFiles(Directory, baseName + ".state-*.json")) stati.Add(f);
        foreach (var path in stati.OrderBy(f => f, StringComparer.Ordinal))
        {
            byte[]? bytes = letti.FirstOrDefault(l => l.Path == path).Bytes;
            if (bytes == null)
            {
                try { bytes = ReadAllBytesWithRetry(path); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { bytes = null; }
            }
            statiLetti.Add((path, bytes));
        }

        // Fase 4 (lock breve): applicazione degli stati.
        int loaded;
        lock (_gate)
        {
            var byBase = _items.Values.ToDictionary(i => i.BaseName, StringComparer.Ordinal);
            foreach (var (path, bytes) in statiLetti)
            {
                if (bytes == null) { if (!_unreadable.Contains(path)) _unreadable.Add(path); continue; }
                LoadStateFile(path, byBase, bytes);
            }
            loaded = _items.Count - before;
        }
        if (loaded > 0) Changed?.Invoke(this, EventArgs.Empty);
        return loaded;
    }

    /// <summary>Legge i byte con 3 ritentativi a distanza: una sharing violation (antivirus, indicizzatore) non e' una corruzione.
    /// Lancia l'IOException dell'ultimo tentativo se persiste.</summary>
    private static byte[] ReadAllBytesWithRetry(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return File.ReadAllBytes(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (ex is FileNotFoundException or DirectoryNotFoundException || attempt >= ReadBackoffMs.Length) throw;
                Thread.Sleep(ReadBackoffMs[attempt]);
            }
        }
    }

    private void LoadChangeFiles()
    {
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.change.json").OrderBy(f => f, StringComparer.Ordinal).ToList())
            LoadChangeFile(path);
    }

    private void LoadChangeFile(string path, byte[]? preRead = null)
    {
        var name = Path.GetFileName(path);
        var baseName = name[..^".change.json".Length];
        PendingChangeFile? file;
        try { file = JsonSerializer.Deserialize<PendingChangeFile>(preRead ?? ReadAllBytesWithRetry(path), JsonIo.Options); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Errore di I/O persistente: il file puo' essere perfettamente valido. NON si quarantena; resta al suo posto e si riprova.
            _unreadable.Add(path);
            NoteSequenceFromName(baseName);
            CrashLogService.Registra("Coda locale: file non leggibile (non in quarantena)", ex);
            return;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { file = null; }
        if (file == null || file.ChangeId == Guid.Empty || file.EntityUid == Guid.Empty ||
            !string.Equals(file.Sha256, file.ComputeChecksum(), StringComparison.OrdinalIgnoreCase) ||
            baseName != $"{file.Sequence:D12}-{file.ChangeId:N}" || _items.ContainsKey(file.ChangeId))
        {
            Quarantine(path);
            return;
        }
        _items[file.ChangeId] = new PendingChangeEntry(file, baseName);
        _nextSequence = Math.Max(_nextSequence, file.Sequence);
    }

    private void NoteSequenceFromName(string baseName)
    {
        if (baseName.Length > 12 && long.TryParse(baseName.AsSpan(0, 12), out var seq)) _nextSequence = Math.Max(_nextSequence, seq);
    }

    private void LoadStateFiles()
    {
        var byBase = _items.Values.ToDictionary(i => i.BaseName, StringComparer.Ordinal);
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.state-*.json").OrderBy(f => f, StringComparer.Ordinal).ToList())
            LoadStateFile(path, byBase);
    }

    private void LoadStateFile(string path, Dictionary<string, PendingChangeEntry>? byBase = null, byte[]? preRead = null)
    {
        byBase ??= _items.Values.ToDictionary(i => i.BaseName, StringComparer.Ordinal);
        var name = Path.GetFileName(path);
        var marker = name.IndexOf(".state-", StringComparison.Ordinal);
        var baseName = name[..marker];
        // Lo stato di una modifica non ancora caricata (file illeggibile) non va ne' scartato ne' applicato: si riprova insieme.
        if (!byBase.ContainsKey(baseName) && _unreadable.Any(u => Path.GetFileName(u).StartsWith(baseName + ".", StringComparison.Ordinal))) return;
        PendingChangeStateFile? st;
        try { st = JsonSerializer.Deserialize<PendingChangeStateFile>(preRead ?? ReadAllBytesWithRetry(path), JsonIo.Options); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_unreadable.Contains(path)) _unreadable.Add(path);
            CrashLogService.Registra("Coda locale: stato non leggibile (non in quarantena)", ex);
            return;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { st = null; }
        if (st == null || !byBase.TryGetValue(baseName, out var entry) || st.ChangeId != entry.ChangeId ||
            !string.Equals(st.Sha256, st.ComputeChecksum(), StringComparison.OrdinalIgnoreCase) ||
            name != $"{baseName}.state-{st.Number:D3}.json")
        {
            Quarantine(path);
            return;
        }
        if (st.Number <= entry.StateNumber) return;
        entry.State = st.State; entry.Reason = st.Reason; entry.Attempts = st.Attempts;
        entry.UpdatedUtc = st.AtUtc; entry.StateNumber = st.Number;
        entry.PersistedState = st.State; entry.PersistedReason = st.Reason; entry.PersistedAttempts = st.Attempts;
    }

    private void Quarantine(string path)
    {
        try
        {
            System.IO.Directory.CreateDirectory(QuarantineDirectory);
            var target = Path.Combine(QuarantineDirectory, Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".quarantined");
            File.Move(path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLogService.Registra("Coda locale: quarantena file non riuscita", ex);
        }
    }

    // ------------------------------------------------------------------ scrittura durevole

    private static void DurableWrite(string path, byte[] bytes, bool overwrite, bool durable = true)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                       durable ? FileOptions.WriteThrough : FileOptions.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                if (durable) fs.Flush(flushToDisk: true);
            }
            AfterTempFlushedForTests?.Invoke(tmp);
            if (durable) MoveDurable(tmp, path, overwrite);
            else File.Move(tmp, path, overwrite);
        }
        catch (Exception ex) when (AfterTempFlushedForTests == null || ex is not SimulatedCrashException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* il temp residuo viene messo in quarantena all'apertura */ }
            throw;
        }
    }

    /// <summary>Eccezione di test che simula la morte del processo: il temp resta dov'e'.</summary>
    internal sealed class SimulatedCrashException : Exception { }

    private const uint MoveFileReplaceExisting = 0x1, MoveFileWriteThrough = 0x8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string existing, string target, uint flags);

    private static void MoveDurable(string tmp, string path, bool overwrite)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!overwrite && File.Exists(path)) throw new IOException($"{path} esiste gia'.");
            if (!MoveFileEx(tmp, path, MoveFileWriteThrough | (overwrite ? MoveFileReplaceExisting : 0)))
                throw new IOException("MoveFileEx fallita.", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        }
        else File.Move(tmp, path, overwrite);
    }
}
