using System.Text.Json;

namespace TestLoom.App.Services;

public enum PendingApplyOutcome { Applied, AlreadyApplied, Conflict, RetryLater, Rejected }

public sealed record PendingApplyResult(PendingApplyOutcome Outcome, string Reason);

public sealed record PendingAuthorization(bool Allowed, string Reason)
{
    public static readonly PendingAuthorization Ok = new(true, "");
}

/// <summary>Applica al workspace condiviso, per un tipo di entita', una modifica accodata. Non decide autorizzazioni.</summary>
public interface IPendingChangeApplier
{
    PendingChangeEntityType EntityType { get; }
    PendingApplyResult Apply(PendingChangeEntry entry);

    /// <summary>Precontrollo del SOLO payload della modifica (deserializzazione, identita' dell'entita'): un errore qui e' definitivo
    /// (la modifica non potra' mai essere applicata) e porta a Rejected. Qualunque eccezione lanciata invece da <see cref="Apply"/>
    /// (ledger illeggibile, file condiviso in consegna parziale, I/O) e' transitoria: la modifica resta in coda. Null = payload valido.</summary>
    string? ValidatePayload(PendingChangeEntry entry) => null;
}

public sealed class PendingReplayOptions
{
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(5);
}

public sealed class PendingReplayReport
{
    public bool WorkspaceNotWritable { get; internal set; }
    public bool TransientFailure { get; internal set; }
    public int Applied { get; internal set; }
    public int Superseded { get; internal set; }
    public int Conflicts { get; internal set; }
    public int Rejected { get; internal set; }
    public int Deferred { get; internal set; }
}

/// <summary>
/// Replay in background delle modifiche accodate. Mai sul thread UI. Ogni modifica passa dal normale repository Save
/// (validazione, permessi, lock, transazioni): niente scorciatoie, niente last-writer-wins. Un conflitto non si risolve
/// mai da solo se i campi si sovrappongono: viene marcato Conflict e segnalato tramite <see cref="ConflictDetected"/>.
/// </summary>
public sealed class PendingChangeReplayService : IDisposable
{
    private readonly LocalPendingChangeQueue _queue;
    private readonly Dictionary<PendingChangeEntityType, IPendingChangeApplier> _appliers;
    private readonly Func<string, PendingAuthorization> _authorize;
    private readonly Func<bool> _canWrite;
    private readonly PendingReplayOptions _options;
    private readonly SemaphoreSlim _passGate = new(1, 1);
    private readonly SemaphoreSlim _poke = new(0, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public event Action<PendingChangeEntry, string>? ConflictDetected;
    public event Action<PendingChangeEntry, string>? Rejected;
    public event Action<PendingChangeEntry, string>? Applied;
    /// <summary>Modifica ancora in coda dopo ripetuti errori transitori. Ripetuto a ogni tentativo: deduplica il destinatario.</summary>
    public event Action<PendingChangeEntry, string>? AttentionNeeded;

    public PendingChangeReplayService(LocalPendingChangeQueue queue, IEnumerable<IPendingChangeApplier> appliers,
        Func<string, PendingAuthorization> authorize, Func<bool> canWrite, PendingReplayOptions? options = null)
    {
        _queue = queue;
        _appliers = appliers.ToDictionary(a => a.EntityType);
        _authorize = authorize;
        _canWrite = canWrite;
        _options = options ?? new PendingReplayOptions();
    }

    public static TimeSpan NextBackoff(TimeSpan current, PendingReplayOptions o) =>
        current < o.InitialBackoff ? o.InitialBackoff : TimeSpan.FromTicks(Math.Min(current.Ticks * 2, o.MaxBackoff.Ticks));

    /// <summary>Un passaggio di replay (sincrono, da chiamare su thread di sfondo). Serializzato: due passaggi non si sovrappongono.</summary>
    public PendingReplayReport ReplayOnce(CancellationToken ct = default)
    {
        var report = new PendingReplayReport();
        _passGate.Wait(ct);
        try
        {
            // Nessuna modifica puo' restare Replaying oltre un passaggio: se un passaggio precedente e' stato interrotto da un errore
            // (disco, antivirus) o dall'uscita dal ciclo, la modifica torna Pending e viene ritentata (l'applier e' idempotente).
            _queue.ResetReplayingToPending();
            _queue.RetryUnreadable();
            if (_queue.GetByState(PendingChangeState.Pending).Count == 0) return report;
            bool writable;
            try { writable = _canWrite(); } catch { writable = false; }
            if (!writable) { report.WorkspaceNotWritable = true; return report; }

            var blocked = new HashSet<Guid>();
            // Le modifiche in Conflict dell'entita' bloccano quelle successive: l'ordine per entita' non si salta.
            foreach (var c in _queue.GetByState(PendingChangeState.Conflict)) blocked.Add(c.EntityUid);

            Supersede(report);
            foreach (var entry in _queue.GetByState(PendingChangeState.Pending))
            {
                if (ct.IsCancellationRequested) break;
                if (blocked.Contains(entry.EntityUid)) { report.Deferred++; continue; }

                var (auth, erroreTransitorio, motivoTransitorio) = SafeAuthorize(entry.Change.OperatorName);
                if (erroreTransitorio)
                {
                    CrashLogService.Registra("Replay coda locale: verifica autorizzazione rinviata per errore transitorio",
                        new IOException(motivoTransitorio ?? "I/O transitorio"));
                    blocked.Add(entry.EntityUid);
                    report.TransientFailure = true;
                    // Anche la verifica autorizzazione che non riesce mai conta come tentativo fallito.
                    var motivo = motivoTransitorio ?? "I/O";
                    if (TryTransition(entry, PendingChangeState.Replaying, "", report, blocked, countAttempt: true) &&
                        TryTransition(entry, PendingChangeState.Pending, motivo, report, blocked) && entry.RichiedeAttenzione)
                        AttentionNeeded?.Invoke(entry, motivo);
                    continue;
                }
                if (!auth!.Allowed)
                {
                    var reason = string.Format(LocalizationService.Instance.Traduci("PendingRifiutataAutorizzazioneFmt"),
                        entry.Change.OperatorName, auth.Reason);
                    if (!TryTransition(entry, PendingChangeState.Rejected, reason, report, blocked)) continue;
                    report.Rejected++;
                    Rejected?.Invoke(entry, reason);
                    continue;
                }
                if (!_appliers.TryGetValue(entry.Change.EntityType, out var applier))
                {
                    if (!TryTransition(entry, PendingChangeState.Rejected, $"Nessun applicatore per {entry.Change.EntityType}.", report, blocked)) continue;
                    report.Rejected++;
                    continue;
                }

                // Solo un payload non deserializzabile e' terminale (Rejected). Il resto e' transitorio (vedi Apply sotto).
                string? payloadError;
                try { payloadError = applier.ValidatePayload(entry); }
                catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException or NotSupportedException)
                { payloadError = ex.Message; }
                catch (Exception ex) { payloadError = null; CrashLogService.Registra("Replay coda locale: precontrollo payload", ex); }
                if (payloadError != null)
                {
                    var reason = "Contenuto della modifica non valido: " + payloadError;
                    if (!TryTransition(entry, PendingChangeState.Rejected, reason, report, blocked)) continue;
                    report.Rejected++;
                    Rejected?.Invoke(entry, reason);
                    continue;
                }

                if (!TryTransition(entry, PendingChangeState.Replaying, "", report, blocked, countAttempt: true)) continue;
                PendingApplyResult result;
                try { result = applier.Apply(entry); }
                catch (Exception ex)
                {
                    // Cartella non scrivibile adesso, lock occupato, barriera transazionale, ledger illeggibile (InvalidDataException /
                    // ArgumentException da RecoverPending/Publish), consegna parziale: la modifica resta in coda e si riprova.
                    result = new(PendingApplyOutcome.RetryLater, ex.Message);
                    if (ex is IOException) report.WorkspaceNotWritable = true;
                }

                switch (result.Outcome)
                {
                    case PendingApplyOutcome.Applied:
                    case PendingApplyOutcome.AlreadyApplied:
                        // Se la scrittura dello stato fallisce il Save e' gia' avvenuto: la modifica torna Pending e il prossimo
                        // passaggio la riconosce come AlreadyApplied (nessuna seconda scrittura).
                        if (!TryTransition(entry, PendingChangeState.Applied, result.Reason, report, blocked)) break;
                        report.Applied++;
                        Applied?.Invoke(entry, result.Reason);
                        break;
                    case PendingApplyOutcome.Conflict:
                        if (!TryTransition(entry, PendingChangeState.Conflict, result.Reason, report, blocked)) break;
                        blocked.Add(entry.EntityUid);
                        report.Conflicts++;
                        ConflictDetected?.Invoke(entry, result.Reason);
                        break;
                    case PendingApplyOutcome.Rejected:
                        if (!TryTransition(entry, PendingChangeState.Rejected, result.Reason, report, blocked)) break;
                        report.Rejected++;
                        Rejected?.Invoke(entry, result.Reason);
                        break;
                    default:
                        var rimessa = TryTransition(entry, PendingChangeState.Pending, result.Reason, report, blocked);
                        blocked.Add(entry.EntityUid);
                        report.TransientFailure = true;
                        if (rimessa && entry.RichiedeAttenzione) AttentionNeeded?.Invoke(entry, result.Reason);
                        break;
                }
                if (report.WorkspaceNotWritable) break;   // inutile insistere: si riprova col backoff
            }
        }
        finally
        {
            // Qualunque uscita (eccezione, annullamento, break) non lascia elementi Replaying.
            try { _queue.ResetReplayingToPending(); } catch { /* solo memoria */ }
            _passGate.Release();
        }
        return report;
    }

    /// <summary>Transizione che non lascia mai l'elemento a meta': se la scrittura dello stato fallisce (disco pieno, antivirus,
    /// sharing violation) l'elemento torna Pending (solo memoria), il passaggio segnala un guasto transitorio e l'entita' resta
    /// bloccata per questo ciclo, cosi' l'ordine per entita' non si salta. Ritorna false se la transizione non e' avvenuta.</summary>
    private bool TryTransition(PendingChangeEntry entry, PendingChangeState to, string reason, PendingReplayReport report,
        HashSet<Guid> blocked, bool countAttempt = false)
    {
        try { _queue.Transition(entry.ChangeId, to, reason, countAttempt); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
        {
            CrashLogService.Registra("Replay coda locale: transizione di stato non riuscita", ex);
            try { _queue.ResetReplayingToPending(); } catch { }
            blocked.Add(entry.EntityUid);
            report.TransientFailure = true;
            return false;
        }
    }

    /// <summary>Una modifica Pending e' "sostituita" solo se una piu' recente (stesso operatore, entita' e base) DERIVA da lei in modo
    /// esplicito: la catena <see cref="PendingChangeFile.ParentChangeId"/> (stessa sessione di editing, il candidato piu' recente la
    /// contiene per intero) e' l'unica prova di cumulativita'. Due modifiche con la stessa base ma senza catena (il Test e' stato
    /// riaperto dalla base e modificato di nuovo) restano ENTRAMBE in coda e si applicano in ordine, con merge a tre vie ed
    /// eventuale conflitto esplicito: scartare la prima in silenzio perderebbe lavoro dell'operatore.</summary>
    private void Supersede(PendingReplayReport report)
    {
        foreach (var g in _queue.GetByState(PendingChangeState.Pending)
                     .GroupBy(e => (e.EntityUid, e.Change.OperatorName, e.Change.BaseHash, e.Change.EntityType)))
        {
            var ordered = g.OrderBy(e => e.Sequence).ToList();
            if (ordered.Count < 2) continue;
            var byId = ordered.ToDictionary(e => e.ChangeId);
            // Per ogni modifica, i suoi antenati (stesso gruppo, ancora Pending) raggiunti via ParentChangeId.
            var supersededBy = new Dictionary<Guid, PendingChangeEntry>();
            foreach (var later in ordered)
            {
                var seen = new HashSet<Guid> { later.ChangeId };
                var parent = later.Change.ParentChangeId;
                while (parent is Guid pid && seen.Add(pid))
                {
                    if (byId.TryGetValue(pid, out var ancestor) && ancestor.Sequence < later.Sequence)
                        supersededBy[pid] = later;   // l'ultimo discendente in ordine di sequenza vince
                    parent = _queue.Get(pid)?.Change.ParentChangeId;
                }
            }
            foreach (var (id, winner) in supersededBy.OrderBy(kv => byId[kv.Key].Sequence))
            {
                try
                {
                    _queue.Transition(id, PendingChangeState.Applied,
                        $"Sostituita dalla modifica piu' recente {winner.ChangeId:N} (stessa base, deriva dalla precedente).");
                    report.Superseded++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Resta Pending: verra' applicata in ordine prima della successiva, che la contiene (merge idempotente).
                    CrashLogService.Registra("Replay coda locale: sostituzione non registrata", ex);
                    report.TransientFailure = true;
                }
            }
        }
    }

    private (PendingAuthorization? Auth, bool TransientError, string? Error) SafeAuthorize(string operatorName)
    {
        try { return (_authorize(operatorName), false, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MasterDataReadException)
        {
            return (null, true, ex.Message);
        }
        catch (Exception ex)
        {
            return (new PendingAuthorization(false, "verifica non riuscita: " + ex.Message), false, null);
        }
    }

    // ------------------------------------------------------------------ ciclo di sfondo

    public void Start()
    {
        if (_loop != null) return;
        _cts = new CancellationTokenSource();
        _queue.Changed += OnQueueChanged;
        var ct = _cts.Token;
        _loop = Task.Run(() => LoopAsync(ct));
    }

    /// <summary>Segnala un possibile cambio di stato della condivisione: tenta subito un replay e azzera il backoff.</summary>
    public void Poke()
    {
        try { _poke.Release(); } catch (SemaphoreFullException) { }
    }

    private void OnQueueChanged(object? s, EventArgs e)
    {
        // Solo un nuovo accodamento sveglia il ciclo; le transizioni prodotte dal replay stesso no (eviterebbe il backoff).
        if (_queue.GetByState(PendingChangeState.Pending).Count > 0 && _passGate.CurrentCount > 0) Poke();
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var delay = _options.InitialBackoff;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var report = await Task.Run(() => ReplayOnce(ct), ct).ConfigureAwait(false);
                var anyPending = _queue.GetByState(PendingChangeState.Pending).Count > 0;
                if (!anyPending) delay = _options.MaxBackoff;                       // niente da fare: attende solo un segnale
                else if (report.WorkspaceNotWritable || report.TransientFailure || report.Deferred > 0)
                    delay = NextBackoff(delay, _options);
                else delay = _options.InitialBackoff;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                CrashLogService.Registra("Replay coda locale", ex);
                delay = NextBackoff(delay, _options);
            }
            try { await _poke.WaitAsync(delay, ct).ConfigureAwait(false); delay = _options.InitialBackoff; }
            catch (OperationCanceledException) { break; }
        }
    }

    public void Dispose()
    {
        _queue.Changed -= OnQueueChanged;
        try { _cts?.Cancel(); } catch { }
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts?.Dispose();
    }
}
