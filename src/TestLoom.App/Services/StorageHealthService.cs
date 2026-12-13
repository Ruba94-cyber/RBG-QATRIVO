using System.Diagnostics;
using System.Text.Json;

namespace TestLoom.App.Services;

/// <summary>
/// Controllo di salute dello storage condiviso. Principi:
///  - MAI sul thread chiamante: <see cref="RunAsync"/> torna subito, tutta l'I/O gira su un thread del pool con tetto di tempo;
///  - economico (cartella marker, 3 file chiave, coda del journal): decine di millisecondi tipici, single-flight;
///  - idempotente e non distruttivo: l'unica azione sul condiviso e' la risoluzione guidata dalla guardia
///    (<see cref="SharedWorkflowTransactionGuard"/>), che mette in quarantena CON EVIDENZA solo marker dimostrabilmente
///    orfani ed e' sicura se eseguita da piu' PC insieme; tutto il resto viene SEGNALATO, non riparato;
///  - la memoria di "cosa c'era" e' locale al PC: una radice che era piena e ora e' vuota/priva delle chiavi NON e' una nuova
///    installazione ma "cartella condivisa non verificabile".
/// Esecuzioni: avvio, ogni 30 s, prima di operazioni critiche (variante leggera), dopo un errore di salvataggio/I/O, al ritorno
/// della connettivita' o della cartella.
/// </summary>
public sealed class StorageHealthService : IDisposable
{
    /// <summary>Istanza dell'applicazione (assegnata da MainViewModel). Null nei test e prima dell'apertura del workspace.</summary>
    public static StorageHealthService? Current { get; set; }

    /// <summary>Stato applicativo per le azioni Master della diagnostica (backup, export). Solo riferimento, mai usato dal controllo.</summary>
    public static AppState? DiagnosticState { get; set; }

    private const int MaxLog = 200;
    private const int MaxMarkerEvaluations = 5;

    private readonly Func<StorageHealthSource?> _source;
    private readonly StorageHealthOptions _options;
    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private readonly Queue<HealthLogEntry> _log = new();
    private System.Threading.Timer? _timer;
    private Task<StorageHealthSnapshot>? _running;
    // Il lavoro di raccolta in volo: sopravvive al tetto di tempo di EseguiConTetto. Finche' non finisce non ne parte un altro
    // (single-flight reale), cosi' una condivisione appesa non accumula Collect impilati ogni 30 s.
    private Task<StorageHealthSnapshot>? _collectInFlight;
    // Serializza Collect e le azioni che toccano la memoria locale: _catalog, _journalDamageStreak, _missingStreak, stato su disco.
    private readonly object _collectGate = new();
    private readonly Dictionary<string, (int Count, DateTime LastCountedUtc)> _missingStreak = new(StringComparer.OrdinalIgnoreCase);
    private string? _rerunTrigger;
    private bool _disposed;

    private StorageHealthSnapshot _latest = StorageHealthSnapshot.Unchecked;
    private DateTime _lastRunUtc = DateTime.MinValue;
    private DateTime? _lastSaveUtc;
    private DateTime? _lastIoErrorUtc;
    private DateTime _lastCatalogUtc = DateTime.MinValue;
    private LetturaCatalogoOperatori? _catalog;
    private int _journalDamageStreak;
    private string? _lastStateKey;
    private DateTime _lastPersistUtc = DateTime.MinValue;

    /// <summary>Solo test: pausa iniettata dentro il controllo, per dimostrare che il chiamante non resta bloccato.</summary>
    internal Action? PauseInsideCheckForTest { get; set; }

    public StorageHealthService(Func<StorageHealthSource?> source, StorageHealthOptions? options = null, Func<DateTime>? clock = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _options = options ?? new StorageHealthOptions();
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Ultima fotografia completata (lettura da memoria, nessun I/O).</summary>
    public StorageHealthSnapshot Latest { get { lock (_gate) return _latest; } }

    /// <summary>Sollevato (su un thread del pool) quando una verifica produce una nuova fotografia.</summary>
    public event Action<StorageHealthSnapshot>? Changed;

    public IReadOnlyList<HealthLogEntry> Log { get { lock (_gate) return _log.ToArray(); } }

    // ------------------------------------------------------------------ pianificazione

    /// <summary>Avvia la verifica iniziale e quella periodica ogni 30 s. Non blocca.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _timer != null) return;
            _timer = new System.Threading.Timer(_ => _ = RunAsync("periodico", light: false), null, _options.Interval, _options.Interval);
        }
        _ = RunAsync("avvio", light: false);
    }

    /// <summary>
    /// Avvia (se serve) una verifica; torna sempre subito con un Task. Se una verifica e' gia' in corso la condivide e ne accoda
    /// una sola successiva. L'eccezione non esce mai dal Task: un errore interno e' registrato e produce una fotografia prudente.
    /// </summary>
    public Task<StorageHealthSnapshot> RunAsync(string trigger, bool light = false, bool selfHeal = true)
    {
        lock (_gate)
        {
            if (_disposed) return Task.FromResult(_latest);
            if (_running is { IsCompleted: false })
            {
                _rerunTrigger = trigger;
                return _running;
            }
            _running = Task.Run(() => EseguiConTetto(trigger, light, selfHeal));
            return _running;
        }
    }

    /// <summary>Gancio leggero prima di operazioni critiche (inizio transazione workflow). Mai bloccante, con debounce.</summary>
    public void NotifyCriticalOperation()
    {
        if (_clock() - _lastRunUtc < _options.CriticalDebounce) return;
        _ = RunAsync("operazione-critica", light: true);
    }

    public void NotifySaveSucceeded()
    {
        lock (_gate)
        {
            _lastSaveUtc = _clock();
            _lastIoErrorUtc = null;
        }
    }

    /// <summary>Errore di salvataggio/I/O: ricontrollo immediato (non leggero) per capire se e' la radice o un caso locale.</summary>
    public void NotifyIoError(Exception? ex = null)
    {
        lock (_gate) _lastIoErrorUtc = _clock();
        Registra("errore-io", ex == null ? "errore di salvataggio/I-O segnalato" : $"{ex.GetType().Name}: {ex.Message}");
        _ = RunAsync("errore-io", light: false);
    }

    /// <summary>Connettivita' o cartella condivisa tornate disponibili (OneDriveSync / SharedFolderHealthMonitor).</summary>
    public void NotifyConnectivityRestored(string motivo = "ripristino-connettivita")
    {
        Registra("connettivita", motivo);
        _ = RunAsync(motivo, light: false);
    }

    // ------------------------------------------------------------------ esecuzione

    private StorageHealthSnapshot EseguiConTetto(string trigger, bool light, bool selfHeal)
    {
        StorageHealthSnapshot result;
        var previous = Latest;
        Task<StorageHealthSnapshot> lavoro;
        lock (_gate)
        {
            if (_collectInFlight is { IsCompleted: false } inVolo) lavoro = inVolo;   // quello precedente (oltre il tetto) non e' finito: lo si attende, non se ne avvia un altro
            else
            {
                lavoro = Task.Run(() => CollectSerializzato(trigger, light, selfHeal, previous));
                _collectInFlight = lavoro;
            }
        }
        try
        {
            if (lavoro.Wait(_options.CheckTimeout)) result = lavoro.Result;
            else
            {
                // Il lavoro continua in coda ma il suo risultato viene scartato: il chiamante non resta in attesa.
                result = previous with
                {
                    CheckedUtc = _clock(),
                    Trigger = trigger,
                    RootCondition = SharedRootCondition.Slow,
                    RootDetail = "verifica non conclusa entro il tempo previsto",
                };
                result = result with { State = Evaluate(result) };
                Registra("timeout", $"verifica '{trigger}' oltre {_options.CheckTimeout.TotalSeconds:0} s");
            }
        }
        catch (Exception ex)
        {
            var e = ex is AggregateException ae ? ae.GetBaseException() : ex;
            CrashLogService.Registra("Controllo salute storage", e);
            Registra("errore-interno", $"{e.GetType().Name}: {e.Message}");
            result = previous with
            {
                CheckedUtc = _clock(),
                Trigger = trigger,
                RootCondition = SharedRootCondition.Slow,
                RootDetail = "verifica non riuscita: " + e.Message,
            };
            result = result with { State = Evaluate(result) };
        }

        string? again;
        lock (_gate)
        {
            _latest = result;
            _lastRunUtc = _clock();
            again = _rerunTrigger;
            _rerunTrigger = null;
        }
        TraceTransition(result);
        try { Changed?.Invoke(result); }
        catch (Exception ex) { CrashLogService.Registra("Gestore Changed salute storage", ex); }

        if (again != null && !_disposed) _ = Task.Run(() => RunAsync(again, light: false));
        return result;
    }

    private void TraceTransition(StorageHealthSnapshot s)
    {
        var key = $"{s.State.State}|{s.State.Reason}";
        if (key == _lastStateKey) return;
        _lastStateKey = key;
        Registra("stato", $"{s.State.State} ({s.State.Reason}); trigger={s.Trigger}");
        DiagnosticTraceService.Registra("Storage.Salute", $"stato={s.State.State}; motivo={s.State.Reason}; trigger={s.Trigger}; durata={s.Duration.TotalMilliseconds:0}ms");
    }

    private void Registra(string kind, string message)
    {
        lock (_gate)
        {
            _log.Enqueue(new HealthLogEntry(_clock(), kind, message));
            while (_log.Count > MaxLog) _log.Dequeue();
        }
    }

    // ------------------------------------------------------------------ raccolta (thread di fondo)

    private StorageHealthSnapshot CollectSerializzato(string trigger, bool light, bool selfHeal, StorageHealthSnapshot previous)
    {
        lock (_collectGate) return Collect(trigger, light, selfHeal, previous);
    }

    private StorageHealthSnapshot Collect(string trigger, bool light, bool selfHeal, StorageHealthSnapshot previous)
    {
        PauseInsideCheckForTest?.Invoke();
        var sw = Stopwatch.StartNew();
        var now = _clock();
        var source = _source();
        if (source == null || string.IsNullOrWhiteSpace(source.Root))
        {
            var vuoto = StorageHealthSnapshot.Unchecked with { CheckedUtc = now, Trigger = trigger };
            return vuoto;
        }

        var root = source.Root;
        var paths = new DataPaths(root);
        var warnings = new List<string>();
        var local = LeggiStatoLocale(root);

        // 1. Radice: raggiungibilita' (con tetto per le reti) e confronto con quanto verificato in passato.
        var (cond, detail, looksNew, seenNow, hydrated) = ValutaRadice(paths, local, warnings);
        var rootOk = cond == SharedRootCondition.Ok;

        // 2. Marker di transazione, con eventuale risoluzione guidata dalla guardia.
        var markers = Array.Empty<TransactionMarkerInfo>() as IReadOnlyList<TransactionMarkerInfo>;
        var consistent = true;
        var markersMsg = "";
        var resolved = 0;
        var quarantined = previous.QuarantinedTransactions;
        if (rootOk)
        {
            var scan = ScansionaMarker(paths, now);
            markers = scan.Markers;
            consistent = true;
            if (scan.Markers.Count > 0)
            {
                consistent = SharedWorkflowTransactionGuard.CanReadConsistently(paths, out markersMsg);
                if (selfHeal && scan.Markers.Any(m => m.Expired || !m.Readable) && PuoRisolvere(paths))
                {
                    var prima = ContaQuarantena(paths);
                    TentaRisoluzioneGuidata(paths, trigger);
                    resolved = Math.Max(0, ContaQuarantena(paths) - prima);
                    scan = ScansionaMarker(paths, now);
                    markers = scan.Markers;
                    consistent = scan.Markers.Count == 0 || SharedWorkflowTransactionGuard.CanReadConsistently(paths, out markersMsg);
                }
                if (consistent) markersMsg = "";
            }
            quarantined = ContaQuarantena(paths);
        }
        var inRecovery = !consistent ? markers.Count(m => m.Expired || !m.Readable) : 0;
        var elsewhere = markers.Count(m => m.Readable && !m.Expired && !m.Own);

        // 3. Parti non leggere: journal, ledger, disco, catalogo, backup, bozze.
        var journalDamaged = previous.JournalTailDamaged;
        var journalDetail = previous.JournalTailDetail;
        var ledgerVisible = previous.LedgerVisible;
        var catalogState = previous.CatalogState;
        var catalogDetail = previous.CatalogDetail;
        long? localFree = previous.LocalFreeBytes, rootFree = previous.RootFreeBytes;
        DateTime? lastBackup = previous.LastBackupUtc;
        var drafts = previous.PendingLocalDrafts;
        var draftInfo = (Recent: previous.RecentLocalDrafts, Oldest: previous.OldestLocalDraftUtc, Newest: previous.NewestLocalDraftUtc);
        if (!light)
        {
            if (rootOk)
            {
                var (dmg, dmgDetail, ledger) = ControllaJournal(paths);
                _journalDamageStreak = dmg ? _journalDamageStreak + 1 : 0;
                journalDamaged = _journalDamageStreak >= _options.JournalDamageConfirmations;
                journalDetail = dmgDetail;
                ledgerVisible = ledger;
                if (_clock() - _lastCatalogUtc >= _options.CatalogRefresh || _catalog == null || trigger != "periodico")
                {
                    _catalog = OperatorCatalogReadService.Leggi(root);
                    _lastCatalogUtc = _clock();
                }
                catalogState = _catalog.Stato;
                catalogDetail = _catalog.Motivo ?? "";
                rootFree = LiberoSuVolume(root);
            }
            localFree = LiberoSuVolume(WorkspaceLocalPaths.LocalApplicationDataRoot);
            (drafts, draftInfo) = ContaBozzeLocali(root);
            try { lastBackup = source.LastBackupUtc?.Invoke() ?? TrovaUltimoBackup(root); }
            catch { lastBackup = null; }
        }

        // 4. OneDrive: gestito? coda di upload misurata? gate attivo?
        var odManaged = false; var pending = 0; var pendingKnown = false; IReadOnlyList<string> pendingFiles = Array.Empty<string>();
        var gate = false; var gateReason = "";
        try
        {
            odManaged = OneDriveSync.Servizio.Applicabile(root);
            gate = OneDriveSyncGate.Attivo(root);
            gateReason = OneDriveSyncGate.Motivo(root) ?? "";
            if (odManaged)
            {
                var registrato = OneDriveSync.Servizio.PendenteRegistrato(root);
                var residuo = registrato?.NumeroFile ?? 0;
                pending = Math.Max(residuo, OneDriveSync.ModificheInCoda);
                pendingFiles = registrato?.Percorsi?.Take(5).ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();
                pendingKnown = OneDriveSync.CodaMisurata;
                if (registrato != null && residuo > 0 && now - registrato.RegistratoIlUtc > TimeSpan.FromMinutes(30))
                    warnings.Add($"Upload OneDrive fermo da oltre 30 minuti: {residuo} file registrati come da caricare ({registrato.RegistratoIlUtc.ToLocalTime():g}).");
            }
        }
        catch (Exception ex) { warnings.Add("Stato OneDrive non leggibile: " + ex.Message); }

        // Marker illeggibile segnaposto OneDrive oltre il timeout: ignorato come non bloccante per le scritture (nessuna quarantena); il Master
        // deve saperlo e sapere il rimedio ("Mantieni sempre su questo dispositivo").
        try
        {
            foreach (var (markerFile, _) in SharedWorkflowTransactionGuard.MarkerPlaceholderIgnorati())
                warnings.Add(string.Format(LocalizationService.Instance.Traduci("TxMarkerPlaceholderIgnoratoFmt"), Path.GetFileName(markerFile)));
        }
        catch (Exception ex) { CrashLogService.Registra("Avviso marker segnaposto ignorati", ex); }

        // 5. Compatibilita' versione (sola lettura, nessun probe di scrittura).
        var versionOk = true; var versionDetail = "";
        if (rootOk && !WorkspaceReadOnlyService.IsEnabled(root))
        {
            try
            {
                var disp = CondivisioneHealthService.VerificaDisponibilitaSenzaScrivere(root);
                if (disp.Stato == Models.StatoCondivisione.Operativa)
                {
                    var compat = CompatibilitaVersioneService.VerificaSenzaScrivere(paths, disp);
                    versionOk = compat.Stato == Models.StatoCondivisione.Operativa || compat.Incerto;
                    versionDetail = versionOk ? "" : compat.Messaggio;
                }
            }
            catch (Exception ex) { warnings.Add("Compatibilita' versione non verificata: " + ex.Message); }
        }

        // 6. Tempi: ultima lettura verificata = radice ok, file di controllo idratati, marker coerenti.
        DateTime? lastRead = previous.LastVerifiedReadUtc ?? local.LastVerifiedReadUtc;
        if (rootOk && hydrated && consistent && !looksNew) lastRead = now;
        DateTime? lastSave; DateTime? ioErr;
        lock (_gate) { lastSave = _lastSaveUtc ?? local.LastSaveUtc; ioErr = _lastIoErrorUtc; }
        var recentIo = ioErr is DateTime t && now - t <= _options.IoErrorMemory && !(rootOk && consistent && lastSave > t);

        var conflicts = Array.Empty<string>() as IReadOnlyList<string>;
        try { conflicts = source.ConflictEntities?.Invoke() ?? conflicts; } catch { /* campo in memoria: assenza = nessun conflitto noto */ }

        if (localFree is long lf && lf < _options.DiskWarnBytes) warnings.Add($"Poco spazio libero sul disco locale: {lf / (1024 * 1024)} MB.");
        if (rootFree is long rf && rf < _options.DiskWarnBytes) warnings.Add($"Poco spazio libero sul volume della cartella condivisa: {rf / (1024 * 1024)} MB.");


        // 7. Avvisi sugli incidenti: di altri PC (non bloccanti) e di questo PC (passi guidati).
        var own = DeviceIdentityService.GetOrCreate();
        var abandoned = new List<AbandonedNotice>();
        var incidents = new List<IncidentNotice>();
        var leftovers = 0;
        if (rootOk)
        {
            foreach (var m in markers.Where(x => x.Readable && x.Expired))
            {
                if (!m.Own) abandoned.Add(new AbandonedNotice(m.Operator, m.Machine, m.StartedUtc, false, IncidentNoticeService.EstimateRemainingMinutes(m)));
                else if (!WorkflowTransactionService.IsActiveAnywhere &&
                         !IncidentNoticeService.IsRead(root, m.Id, _options.LocalBaseDirectory is null ? null : Path.Combine(_options.LocalBaseDirectory, "incident-read")))
                    incidents.Add(new IncidentNotice(m.Id, m.Operator, m.Machine, m.StartedUtc, default, m.Verdict, "", false));
            }
            abandoned.AddRange(IncidentNoticeService.RecentlyResolved(root, own, _options.LocalBaseDirectory is null ? null : Path.Combine(_options.LocalBaseDirectory, "incident-read")));
            var shared = IncidentNoticeService.UnreadForThisDevice(root, _options.LocalBaseDirectory is null ? null : Path.Combine(_options.LocalBaseDirectory, "incident-read"));
            incidents.AddRange(shared.Where(n => incidents.All(i => i.Id != n.Id)));
        }
        leftovers = IncidentNoticeService.LocalTransactionLeftovers(root);

        var snapshot = new StorageHealthSnapshot
        {
        Abandoned = abandoned, IncidentNotices = incidents, LocalTransactionLeftovers = leftovers,

            CheckedUtc = now, Trigger = trigger, Light = light, Root = root,
            RootCondition = cond, RootDetail = detail, RootLooksNew = looksNew,
            Markers = markers, TransactionsInRecovery = inRecovery, TransactionsInProgressElsewhere = elsewhere,
            MarkersConsistent = consistent, MarkersMessage = markersMsg, QuarantinedTransactions = quarantined, ResolvedThisRun = resolved,
            LedgerVisible = ledgerVisible, JournalTailDamaged = journalDamaged, JournalTailDetail = journalDetail,
            OneDriveManaged = odManaged, OneDriveGateActive = gate, OneDriveGateReason = gateReason,
            PendingUploads = pending, PendingUploadsKnown = pendingKnown, PendingUploadFiles = pendingFiles, ControlFilesHydrated = hydrated,
            PendingLocalDrafts = drafts, RecentLocalDrafts = draftInfo.Recent, OldestLocalDraftUtc = draftInfo.Oldest, NewestLocalDraftUtc = draftInfo.Newest, PendingChangesNeedAttention = SafeInt(source.PendingChangesNeedingAttention), CatalogState = catalogState, CatalogDetail = catalogDetail,
            VersionCompatible = versionOk, VersionDetail = versionDetail, LocalFreeBytes = localFree, RootFreeBytes = rootFree,
            LastVerifiedReadUtc = lastRead, LastSaveUtc = lastSave, LastBackupUtc = lastBackup,
            RecentIoErrorUtc = ioErr, RecentIoError = recentIo,
            ConflictEntities = conflicts, Warnings = warnings,
        };
        snapshot = snapshot with { State = Evaluate(snapshot), Duration = sw.Elapsed };

        if (resolved > 0) Registra("autoriparazione", $"{resolved} marker orfano/i messo/i in quarantena con evidenza");
        SalvaStatoLocale(root, local, seenNow, snapshot, rootOk && !looksNew);
        return snapshot;
    }

    private OperationalStateResult Evaluate(StorageHealthSnapshot s) => OperationalStateEvaluator.Evaluate(new OperationalInputs
    {
        Checked = s.CheckedUtc != default,
        Root = s.RootCondition,
        VersionIncompatible = !s.VersionCompatible,
        LocalDiskCritical = s.LocalFreeBytes is long l && l < _options.DiskCriticalBytes,
        RootDiskCritical = s.RootFreeBytes is long r && r < _options.DiskCriticalBytes,
        TransactionsInRecovery = s.TransactionsInRecovery,
        TransactionsInProgressElsewhere = s.TransactionsInProgressElsewhere,
        CatalogIncomplete = s.CatalogState == StatoCatalogoOperatori.Incompleto,
        JournalTailDamaged = s.JournalTailDamaged,
        RecentIoError = s.RecentIoError,
        OneDriveGateActive = s.OneDriveGateActive,
        ConflictEntities = s.ConflictEntities,
        PendingUploads = s.PendingUploads,
        PendingUploadsKnown = s.PendingUploadsKnown,
        PendingLocalDrafts = s.ActiveLocalDrafts,
        OneDriveManaged = s.OneDriveManaged,
        ControlFilesHydrated = s.ControlFilesHydrated,
        LastVerifiedReadUtc = s.LastVerifiedReadUtc,
        NowUtc = _clock(),
    });

    // ------------------------------------------------------------------ radice

    private static readonly FileAttributes AttributiPlaceholder =
        FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    private static IEnumerable<(string Chiave, Func<bool> Presente, string[] File)> ChiaviLogiche(DataPaths p) =>
    [
        ("version-manifest.json", () => File.Exists(p.VersionManifestFile), [p.VersionManifestFile]),
        ("workspace-id.json", () => File.Exists(WorkspaceIdentityService.SharedIdFile(p)), [WorkspaceIdentityService.SharedIdFile(p)]),
        ("catalogo-operatori", () => File.Exists(p.OperatoriFile) || File.Exists(PhaseDMasterBootstrapService.ReadyPath(p.Root)),
            [p.OperatoriFile, PhaseDMasterBootstrapService.ReadyPath(p.Root)]),
    ];

    private (SharedRootCondition Cond, string Detail, bool LooksNew, HashSet<string> Seen, bool Hydrated) ValutaRadice(
        DataPaths paths, LocalHealthState local, List<string> warnings)
    {
        var root = paths.Root;
        var esito = RadiceCondivisaSonda.Verifica(root);
        var atteso = local.SeenKeys.Count > 0;
        if (esito == RadiceCondivisaSonda.Esito.Lenta)
            return (SharedRootCondition.Slow, "la cartella condivisa non risponde entro il tempo previsto", false, [], true);
        if (esito is RadiceCondivisaSonda.Esito.Assente or RadiceCondivisaSonda.Esito.Inaccessibile)
        {
            var d = esito == RadiceCondivisaSonda.Esito.Assente
                ? "la cartella condivisa non esiste piu' al percorso configurato (rinominata, spostata o disconnessa)"
                : "la cartella condivisa non e' leggibile";
            return (SharedRootCondition.Unreachable, d, false, [], true);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var incerte = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // lettura fallita per I/O: ne' presente ne' assente
        var hydrated = true;
        foreach (var (chiave, presente, files) in ChiaviLogiche(paths))
        {
            bool esiste;
            try
            {
                esiste = LeggiConRetry(presente);
                // Una chiave gia' vista che risulta assente puo' essere una sostituzione transitoria (OneDrive scrive un temporaneo e
                // rinomina): seconda prova a breve distanza prima di contarla come assente.
                if (!esiste && local.SeenKeys.Contains(chiave, StringComparer.OrdinalIgnoreCase))
                {
                    Thread.Sleep(_options.MissingKeyRecheckDelay);
                    esiste = LeggiConRetry(presente);
                }
            }
            catch (Exception ex) { warnings.Add($"File chiave '{chiave}' non verificabile: {ex.Message}"); incerte.Add(chiave); continue; }
            if (!esiste) continue;
            seen.Add(chiave);
            foreach (var f in files)
            {
                try { if (File.Exists(f) && (File.GetAttributes(f) & AttributiPlaceholder) != 0) hydrated = false; }
                catch { hydrated = false; }
            }
        }

        // Anche i marker di transazione devono essere idratati per dirsi "file di controllo idratati".
        try
        {
            var dir = Path.Combine(root, "_ditm", "transactions");
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.pending.json").Take(50))
                    if ((File.GetAttributes(f) & AttributiPlaceholder) != 0) { hydrated = false; break; }
        }
        catch { hydrated = false; }

        if (atteso)
        {
            var mancanti = local.SeenKeys.Where(k => !seen.Contains(k) && !incerte.Contains(k)).ToList();
            AggiornaConferme(local.SeenKeys, seen, mancanti);
            var confermate = mancanti.Where(k => _missingStreak.TryGetValue(k, out var st) && st.Count >= _options.MissingKeyConfirmations).ToList();
            if (confermate.Count > 0)
                return (SharedRootCondition.NotVerifiable,
                    "cartella condivisa non verificabile: in passato conteneva " + string.Join(", ", confermate) +
                    (seen.Count == 0 ? " e ora risulta vuota o priva dei file chiave" : " e ora mancano") +
                    ", confermato per " + _options.MissingKeyConfirmations + " controlli consecutivi. NON viene trattata come nuova installazione", false, seen, hydrated);
            if (mancanti.Count > 0)
            {
                // Assenza non ancora confermata: mai Critical / LocalWorkAllowed=false per una sola assenza transitoria. Stato prudente
                // (Recovering, nessuna dichiarazione di sincronizzazione) e nuova verifica al prossimo ciclo.
                var n = mancanti.Max(k => _missingStreak.TryGetValue(k, out var st) ? st.Count : 0);
                warnings.Add("File chiave non trovato (sostituzione transitoria?): " + string.Join(", ", mancanti) +
                             $" - conferma {n}/{_options.MissingKeyConfirmations}");
                return (SharedRootCondition.Slow,
                    $"file chiave non trovato ({string.Join(", ", mancanti)}), nuova verifica in corso: conferma {n}/{_options.MissingKeyConfirmations}",
                    false, seen, false);
            }

            var idAttuale = WorkspaceIdentityService.TryReadSharedId(paths);
            if (local.WorkspaceId is Guid atteso1 && idAttuale is Guid attuale && atteso1 != attuale)
                return (SharedRootCondition.NotVerifiable,
                    "cartella condivisa non verificabile: l'identita' della cartella e' diversa da quella verificata in precedenza", false, seen, hydrated);
        }

        var nuova = !atteso && seen.Count == 0;
        return (SharedRootCondition.Ok, nuova ? "cartella vuota e mai verificata su questo PC: possibile nuova installazione" : "", nuova, seen, hydrated);
    }

    /// <summary>Conta i controlli consecutivi in cui ogni chiave gia' vista risulta assente. Un controllo vale solo se e' passato almeno
    /// <see cref="StorageHealthOptions.MissingKeySpacing"/> dall'ultimo conteggio (ritentativo a distanza: non basta un salvataggio
    /// a raffica). Una chiave tornata presente azzera il suo contatore.</summary>
    private void AggiornaConferme(IEnumerable<string> viste, HashSet<string> presenti, List<string> mancanti)
    {
        var now = _clock();
        foreach (var k in viste.ToList())
            if (presenti.Contains(k)) _missingStreak.Remove(k);
        foreach (var k in mancanti)
        {
            if (!_missingStreak.TryGetValue(k, out var st)) _missingStreak[k] = (1, now);
            else if (now - st.LastCountedUtc >= _options.MissingKeySpacing) _missingStreak[k] = (st.Count + 1, now);
        }
    }

    /// <summary>Lettura con backoff breve (50/150 ms) solo se la prima prova lancia: contesa transitoria del client di sincronizzazione.</summary>
    private static T LeggiConRetry<T>(Func<T> f)
    {
        Exception? ultima = null;
        foreach (var attesa in new[] { 0, 50, 150 })
        {
            if (attesa > 0) Thread.Sleep(attesa);
            try { return f(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ultima = ex; }
        }
        throw ultima!;
    }

    // ------------------------------------------------------------------ marker

    private sealed record ScanMarkers(IReadOnlyList<TransactionMarkerInfo> Markers);

    private ScanMarkers ScansionaMarker(DataPaths paths, DateTime nowUtc)
    {
        var list = new List<TransactionMarkerInfo>();
        try
        {
            var dir = Path.Combine(paths.Root, "_ditm", "transactions");
            if (!Directory.Exists(dir)) return new(list);
            var valutati = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*.pending.json", SearchOption.TopDirectoryOnly).Take(200))
            {
                WorkflowTransactionMarker? m = null;
                var leggibile = true;
                try
                {
                    var bytes = LeggiConRetry(() => JsonIo.ReadAllBytesShared(file));
                    m = JsonSerializer.Deserialize<WorkflowTransactionMarker>(bytes, JsonIo.Options);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
                catch { leggibile = false; }

                if (!leggibile || m == null || m.Id == Guid.Empty)
                {
                    list.Add(new TransactionMarkerInfo(Guid.Empty, "", Path.GetFileName(file), default, null, false, false, "illeggibile"));
                    continue;
                }

                var scaduto = (m.HeartbeatUtc is DateTime hb && m.LeaseSeconds is int ls && nowUtc - hb > TimeSpan.FromSeconds(ls))
                              || (m.HeartbeatUtc == null || m.LeaseSeconds == null);
                var verdetto = "";
                if (scaduto && valutati++ < MaxMarkerEvaluations)
                {
                    try { verdetto = ForeignTransactionResolver.Evaluate(paths.Root, m).Outcome.ToString(); }
                    catch (Exception ex) { verdetto = "non valutabile: " + ex.Message; }
                }
                list.Add(new TransactionMarkerInfo(m.Id, m.Device, m.Description, m.StartedUtc, m.HeartbeatUtc, scaduto, true, verdetto,
                    Own: string.Equals(m.DeviceId, DeviceIdentityService.GetOrCreate(), StringComparison.OrdinalIgnoreCase),
                    Operator: m.OperatorName ?? "", Machine: string.IsNullOrWhiteSpace(m.MachineName) ? m.Device : m.MachineName));
            }
        }
        catch (Exception ex) { Registra("scansione-marker", $"{ex.GetType().Name}: {ex.Message}"); }
        return new(list);
    }

    private static int ContaQuarantena(DataPaths paths)
    {
        try
        {
            var dir = Path.Combine(paths.Root, "_ditm", "quarantine", "transactions");
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.json").Take(5000).Count() : 0;
        }
        catch { return 0; }
    }

    /// <summary>La risoluzione guidata scrive (quarantena con evidenza): mai in visualizzatore, con OneDrive non allineato o radice non scrivibile.</summary>
    private static bool PuoRisolvere(DataPaths paths)
    {
        try
        {
            if (WorkspaceReadOnlyService.IsEnabled(paths.Root)) return false;
            if (OneDriveSyncGate.Attivo(paths.Root)) return false;
            if (WorkflowTransactionService.IsActiveAnywhere) return false;
            return true;
        }
        catch { return false; }
    }

    private void TentaRisoluzioneGuidata(DataPaths paths, string trigger)
    {
        try
        {
            // EnsureNoBlockingTransaction e' il punto unico della logica di sicurezza: rimuove residui di commit confermati dal ledger e
            // mette in quarantena CON evidenza solo i marker dimostrabilmente abbandonati. Ritorna blocco = IOException, che qui e' atteso.
            SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(paths, "Verifica salute storage");
            Registra("riconciliazione", $"nessun blocco residuo ({trigger})");
        }
        catch (IOException ex) { Registra("riconciliazione", "restano blocchi: " + ex.Message); }
        catch (Exception ex) { CrashLogService.Registra("Riconciliazione marker (salute storage)", ex); }
    }

    // ------------------------------------------------------------------ journal / ledger

    private (bool Damaged, string Detail, bool LedgerVisible) ControllaJournal(DataPaths paths)
    {
        var dettagli = new List<string>();
        var ledgerOk = true;
        try
        {
            var device = DeviceIdentityService.GetOrCreate();
            var safe = string.Concat(device.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            var committed = Path.Combine(paths.Root, "_ditm", "transactions", "committed");
            if (Directory.Exists(committed))
            {
                // Visibilita' del ledger: la directory e' enumerabile e, per i device presenti, la coda del file corrente e' una riga valida.
                foreach (var dir in Directory.EnumerateDirectories(committed).Take(20))
                {
                    var cur = Path.Combine(dir, "current.ndjson");
                    var r = UltimaRigaValida(cur);
                    if (r is { Ok: false })
                    {
                        dettagli.Add($"ledger {Path.GetFileName(dir)}: {r.Detail}");
                        if (Path.GetFileName(dir).Equals(safe, StringComparison.OrdinalIgnoreCase)) ledgerOk = false;
                    }
                }
            }
            foreach (var jr in new[] { "journal", "record-journal" })
            {
                var journal = Path.Combine(paths.Root, "_ditm", jr);
                if (!Directory.Exists(journal)) continue;
                foreach (var dir in Directory.EnumerateDirectories(journal).Take(20))
                {
                    var r = UltimaRigaValida(Path.Combine(dir, "current.ndjson"));
                    if (r is { Ok: false }) dettagli.Add($"{jr}/{Path.GetFileName(dir)}: {r.Detail}");
                }
            }
        }
        catch (Exception ex)
        {
            dettagli.Add("lettura non riuscita: " + ex.Message);
            ledgerOk = false;
        }
        return (dettagli.Count > 0, string.Join("; ", dettagli), ledgerOk);
    }

    internal sealed record TailResult(bool Ok, string Detail);

    /// <summary>Legge al massimo gli ultimi 16 KiB e prova a deserializzare l'ultima riga non vuota. File assente/vuoto = ok.</summary>
    internal static TailResult? UltimaRigaValida(string file)
    {
        if (!File.Exists(file)) return null;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length == 0) return new(true, "");
            var len = (int)Math.Min(fs.Length, 16 * 1024);
            fs.Seek(-len, SeekOrigin.End);
            var buf = new byte[len];
            var read = 0;
            while (read < len) { var n = fs.Read(buf, read, len - read); if (n <= 0) break; read += n; }
            var text = System.Text.Encoding.UTF8.GetString(buf, 0, read);
            var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
            if (lines.Count == 0) return new(true, "");
            if (len < fs.Length && lines.Count == 1) return new(true, "riga troppo lunga per il controllo rapido");
            try { using var _ = JsonDocument.Parse(lines[^1]); return new(true, ""); }
            catch (JsonException) { return new(false, "ultima riga non valida (coda troncata o consegna parziale)"); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, "non leggibile: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ contatori locali

    /// <summary>Totale delle bozze locali e, a parte, quelle recenti (ultimi 3 giorni) che richiedono davvero attenzione.</summary>
    private static (int Total, (int? Recent, DateTime? Oldest, DateTime? Newest) Info) ContaBozzeLocali(string root)
    {
        try
        {
            var dir = FailedSaveDraftService.LocalDirectory(root);
            if (!Directory.Exists(dir)) return (0, (0, null, null));
            int total = 0, recent = 0; DateTime? oldest = null, newest = null;
            var soglia = DateTime.UtcNow - TimeSpan.FromDays(3);
            foreach (var f in Directory.EnumerateFiles(dir, "*.json").Take(10000))
            {
                total++;
                var t = File.GetLastWriteTimeUtc(f);
                if (t >= soglia) recent++;
                if (oldest == null || t < oldest) oldest = t;
                if (newest == null || t > newest) newest = t;
            }
            return (total, (recent, oldest, newest));
        }
        catch { return (0, (0, null, null)); }
    }

    private static DateTime? TrovaUltimoBackup(string root)
    {
        try
        {
            var dir = WorkspaceLocalPaths.GetBackupDirectory(root);
            if (!Directory.Exists(dir)) return null;
            DateTime? best = null;
            foreach (var f in Directory.EnumerateFiles(dir, "*.zip").Take(2000))
            {
                var t = File.GetLastWriteTimeUtc(f);
                if (best == null || t > best) best = t;
            }
            return best;
        }
        catch { return null; }
    }

    private static long? LiberoSuVolume(string path)
    {
        try
        {
            var rootVol = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(rootVol) || rootVol.StartsWith(@"\" + @"\", StringComparison.Ordinal)) return null;
            return new DriveInfo(rootVol).AvailableFreeSpace;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ memoria locale (fuori dal condiviso)

    private sealed class LocalHealthState
    {
        public Guid? WorkspaceId { get; set; }
        public List<string> SeenKeys { get; set; } = new();
        public DateTime? LastVerifiedReadUtc { get; set; }
        public DateTime? LastSaveUtc { get; set; }
    }

    private string StatePath(string root) => Path.Combine(
        _options.LocalBaseDirectory ?? Path.Combine(WorkspaceLocalPaths.LocalApplicationDataRoot, "TestLoom", "storage-health"),
        WorkspaceLocalPaths.ComputeWorkspaceKey(root) + ".json");

    private LocalHealthState LeggiStatoLocale(string root)
    {
        try
        {
            var p = StatePath(root);
            return File.Exists(p) ? JsonIo.TryRead<LocalHealthState>(p, out _) ?? new() : new();
        }
        catch { return new(); }
    }

    private void SalvaStatoLocale(string root, LocalHealthState local, HashSet<string> seenNow, StorageHealthSnapshot s, bool affidabile)
    {
        // Memoria monotona: le chiavi viste si aggiungono, non si tolgono da sole (una radice svuotata deve restare "non verificabile").
        try
        {
            if (!affidabile || s.RootCondition != SharedRootCondition.Ok) return;
            var changed = false;
            foreach (var k in seenNow) if (!local.SeenKeys.Contains(k, StringComparer.OrdinalIgnoreCase)) { local.SeenKeys.Add(k); changed = true; }
            var id = WorkspaceIdentityService.TryReadSharedId(new DataPaths(root));
            if (local.WorkspaceId == null && id != null) { local.WorkspaceId = id; changed = true; }
            var now = _clock();
            if (s.LastVerifiedReadUtc != null && (local.LastVerifiedReadUtc == null || now - _lastPersistUtc > TimeSpan.FromMinutes(5)))
            { local.LastVerifiedReadUtc = s.LastVerifiedReadUtc; changed = true; }
            if (s.LastSaveUtc != local.LastSaveUtc && s.LastSaveUtc != null && now - _lastPersistUtc > TimeSpan.FromSeconds(30))
            { local.LastSaveUtc = s.LastSaveUtc; changed = true; }
            if (!changed) return;
            var p = StatePath(root);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            JsonIo.WriteAtomic(p, local);
            _lastPersistUtc = now;
        }
        catch (Exception ex) { Registra("stato-locale", "salvataggio memoria locale non riuscito: " + ex.Message); }
    }

    /// <summary>"Ho capito" sull'avviso di un salvataggio altrui gia' sistemato: solo in locale, nulla si cancella dal condiviso.</summary>
    public void MarkResolvedNoticesRead()
    {
        var root = _source()?.Root;
        if (string.IsNullOrWhiteSpace(root)) return;
        var locale = _options.LocalBaseDirectory is null ? null : Path.Combine(_options.LocalBaseDirectory, "incident-read");
        foreach (var n in Latest.Abandoned.Where(x => x.Resolved && x.Id != Guid.Empty)) IncidentNoticeService.MarkRead(root, n.Id, locale);
        _ = RunAsync("avviso-capito", light: false, selfHeal: false);
    }

    /// <summary>Marca come letta (solo in locale) una nota di incidente e ricontrolla; nulla viene cancellato dal condiviso.</summary>
    public void MarkIncidentRead(Guid id)
    {
        var root = _source()?.Root;
        if (string.IsNullOrWhiteSpace(root)) return;
        IncidentNoticeService.MarkRead(root, id, _options.LocalBaseDirectory is null ? null : Path.Combine(_options.LocalBaseDirectory, "incident-read"));
        _ = RunAsync("nota-letta", light: false, selfHeal: false);
    }

    // ------------------------------------------------------------------ azioni guidate (Master)

    /// <summary>Anteprima di sola lettura: cosa la riconciliazione metterebbe in quarantena e cosa resterebbe bloccante.</summary>
    public Task<IReadOnlyList<RepairPreviewItem>> PreviewRepairsAsync() => Task.Run(() =>
    {
        var res = new List<RepairPreviewItem>();
        var src = _source();
        if (src == null || string.IsNullOrWhiteSpace(src.Root)) return (IReadOnlyList<RepairPreviewItem>)res;
        var paths = new DataPaths(src.Root);
        var dir = Path.Combine(src.Root, "_ditm", "transactions");
        if (!Directory.Exists(dir)) return res;
        foreach (var file in Directory.EnumerateFiles(dir, "*.pending.json").Take(50))
        {
            try
            {
                var m = JsonSerializer.Deserialize<WorkflowTransactionMarker>(JsonIo.ReadAllBytesShared(file), JsonIo.Options);
                if (m == null || m.Id == Guid.Empty)
                {
                    res.Add(new(Guid.Empty, "", Path.GetFileName(file), false, "marker non valido: resta bloccante finche' il PC proprietario non completa il ripristino"));
                    continue;
                }
                var scaduto = m.HeartbeatUtc is not DateTime hb || m.LeaseSeconds is not int ls || _clock() - hb > TimeSpan.FromSeconds(ls);
                if (!scaduto)
                {
                    res.Add(new(m.Id, m.Device, m.Description, false, "salvataggio in corso su un altro PC (lease valido): nessuna azione"));
                    continue;
                }
                var ricevuta = WorkflowCommitLedgerService.VerificaRicevuta(paths, m.DeviceId, m.Id, out _);
                if (ricevuta == EsitoRicevutaCommit.Committed)
                {
                    res.Add(new(m.Id, m.Device, m.Description, false, "commit confermato dal ledger: il marker e' solo un residuo e verra' rimosso"));
                    continue;
                }
                var ris = ForeignTransactionResolver.Evaluate(src.Root, m);
                var sicura = ris.Outcome is ForeignTransactionOutcome.ClosedByOwner or ForeignTransactionOutcome.AbortedProven or ForeignTransactionOutcome.AppliedFully;
                res.Add(new(m.Id, m.Device, m.Description, sicura,
                    sicura ? $"sarebbe messo in quarantena con evidenza ({ris.Outcome}): {ris.Detail}"
                           : $"resterebbe bloccante ({ris.Outcome}): {ris.Detail}. Si sblocca solo con prova o dopo osservazione prolungata immutata"));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) { res.Add(new(Guid.Empty, "", Path.GetFileName(file), false, "non valutabile: " + ex.Message)); }
        }
        return (IReadOnlyList<RepairPreviewItem>)res;
    });

    /// <summary>Riesegue la risoluzione guidata della guardia (stessa logica del salvataggio) e riporta prima/dopo.</summary>
    public Task<ReconcileResult> ReconcileAsync() => Task.Run(async () =>
    {
        var prima = Latest.Markers.Count;
        var snap = await RunAsync("riconciliazione-manuale", light: false, selfHeal: true).ConfigureAwait(false);
        var q = snap.ResolvedThisRun;
        var sintesi = $"marker prima: {prima}, dopo: {snap.Markers.Count}, in quarantena in questa esecuzione: {q}";
        Registra("riconciliazione-manuale", sintesi);
        return new ReconcileResult(prima, snap.Markers.Count, q, sintesi);
    });

    /// <summary>
    /// Azione guidata Master: "accetta nuova baseline". Dopo una rimozione LEGITTIMA di un file chiave (o un cambio voluto di identita'
    /// della cartella) la memoria locale continuerebbe a dichiarare la cartella non verificabile per sempre. Solo un Master, solo se la
    /// cartella e' al momento raggiungibile e in stato "non verificabile": le chiavi ora assenti vengono tolte dalla memoria locale di
    /// QUESTO PC (e l'identita' attesa riallineata a quella attuale), con registro e audit. Non scrive nulla sul condiviso.
    /// </summary>
    public Task<BaselineResult> AcceptNewBaselineAsync(string operatore, Func<bool> isMaster, Action<string, string, string>? audit = null) =>
        Task.Run(() =>
        {
            static string L(string k) => LocalizationService.Instance.Traduci(k);
            if (!isMaster()) return new BaselineResult(false, Array.Empty<string>(), L("SaluteBaselineSoloMaster"));
            var root = _source()?.Root;
            if (string.IsNullOrWhiteSpace(root)) return new BaselineResult(false, Array.Empty<string>(), L("SaluteBaselineNessunaCartella"));
            if (Latest.RootCondition != SharedRootCondition.NotVerifiable)
                return new BaselineResult(false, Array.Empty<string>(), L("SaluteBaselineNonNonVerificabile"));
            if (!Monitor.TryEnter(_collectGate, TimeSpan.FromSeconds(5)))
                return new BaselineResult(false, Array.Empty<string>(), L("SaluteBaselineVerificaInCorso"));
            try
            {
                var paths = new DataPaths(root);
                var esito = RadiceCondivisaSonda.Verifica(root);
                if (esito is RadiceCondivisaSonda.Esito.Lenta or RadiceCondivisaSonda.Esito.Assente or RadiceCondivisaSonda.Esito.Inaccessibile)
                    return new BaselineResult(false, Array.Empty<string>(), L("SaluteBaselineNonRaggiungibile"));
                // Una baseline accettata con la sincronizzazione ancora in corso fotograferebbe uno stato transitorio: OneDrive deve essere
                // allineato (gate inattivo, nessun upload pendente) e i file chiave devono essere idratati (non placeholder da scaricare).
                var syncNonFerma = MotivoSincronizzazioneNonFerma(root);
                if (syncNonFerma != null)
                    return new BaselineResult(false, Array.Empty<string>(), string.Format(L("SaluteBaselineSyncNonAllineataFmt"), syncNonFerma));
                var nonIdratati = FileChiaveNonIdratati(paths);
                if (nonIdratati.Count > 0)
                    return new BaselineResult(false, Array.Empty<string>(), string.Format(L("SaluteBaselineNonIdratatiFmt"), string.Join(", ", nonIdratati)));
                var local = LeggiStatoLocale(root);
                var rimosse = new List<string>();
                foreach (var (chiave, presente, _) in ChiaviLogiche(paths))
                {
                    bool esiste;
                    try { esiste = LeggiConRetry(presente); } catch { continue; }   // non verificabile: non si decide
                    if (!esiste && local.SeenKeys.RemoveAll(k => string.Equals(k, chiave, StringComparison.OrdinalIgnoreCase)) > 0) rimosse.Add(chiave);
                    _missingStreak.Remove(chiave);
                }
                var identita = WorkspaceIdentityService.TryReadSharedId(paths);
                var identitaCambiata = local.WorkspaceId is Guid atteso && identita is Guid attuale && atteso != attuale;
                if (identitaCambiata) local.WorkspaceId = identita;
                if (rimosse.Count == 0 && !identitaCambiata)
                    return new BaselineResult(false, Array.Empty<string>(), L("SaluteBaselineNessunaDifferenza"));

                var p = StatePath(root);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                JsonIo.WriteAtomic(p, local);
                var dettaglio = (rimosse.Count > 0 ? "chiavi rimosse dalla baseline: " + string.Join(", ", rimosse) : "") +
                                (identitaCambiata ? (rimosse.Count > 0 ? "; " : "") + "identita' della cartella riallineata" : "");
                Registra("baseline", $"{operatore}: {dettaglio}");
                try { audit?.Invoke("AccettaNuovaBaselineStorage", root, dettaglio); }
                catch (Exception ex) { CrashLogService.Registra("Audit accettazione baseline storage", ex); }
                return new BaselineResult(true, rimosse, dettaglio);
            }
            finally { Monitor.Exit(_collectGate); }
        }).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result.Accepted) _ = RunAsync("nuova-baseline", light: false, selfHeal: false);
            return t.GetAwaiter().GetResult();
        }, TaskScheduler.Default);

    private static int SafeInt(Func<int>? f)
    {
        try { return f?.Invoke() ?? 0; }
        catch (Exception) { return 0; }
    }

    /// <summary>Motivo per cui la sincronizzazione OneDrive non e' ferma (gate attivo, upload pendente o in coda), altrimenti null.</summary>
    internal static string? MotivoSincronizzazioneNonFerma(string root)
    {
        try
        {
            if (OneDriveSyncGate.Attivo(root)) return OneDriveSyncGate.Motivo(root) ?? LocalizationService.Instance.Traduci("SaluteBaselineGateAttivo");
            if (OneDriveSync.Servizio.Applicabile(root))
            {
                var pendente = OneDriveSync.Servizio.PendenteRegistrato(root);
                if (pendente is { NumeroFile: > 0 })
                    return string.Format(LocalizationService.Instance.Traduci("TxSyncPendenteFmt"), pendente.NumeroFile);
                if (OneDriveSync.CodaMisurataPer(root) && OneDriveSync.ModificheInCoda > 0)
                    return string.Format(LocalizationService.Instance.Traduci("TxSyncCodaFmt"), OneDriveSync.ModificheInCoda);
            }
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>Nomi dei file chiave (e marker di transazione) presenti ma ancora placeholder da scaricare o con attributi non leggibili.</summary>
    internal static IReadOnlyList<string> FileChiaveNonIdratati(DataPaths paths)
    {
        var res = new List<string>();
        foreach (var (_, _, files) in ChiaviLogiche(paths))
            foreach (var f in files)
            {
                try { if (File.Exists(f) && (File.GetAttributes(f) & AttributiPlaceholder) != 0) res.Add(Path.GetFileName(f)); }
                catch { res.Add(Path.GetFileName(f)); }
            }
        try
        {
            var dir = Path.Combine(paths.Root, "_ditm", "transactions");
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.pending.json").Take(50))
                    if ((File.GetAttributes(f) & AttributiPlaceholder) != 0) res.Add(Path.GetFileName(f));
        }
        catch { res.Add("_ditm/transactions"); }
        return res;
    }

    // ------------------------------------------------------------------ azione guidata Master: ripristina transazione abbandonata

    /// <summary>Transazioni abbandonate (lease scaduto) ripristinabili con l'azione guidata. Sola lettura.</summary>
    public Task<IReadOnlyList<AbandonedTransactionInfo>> ListAbandonedTransactionsAsync() => Task.Run(() =>
    {
        var root = _source()?.Root;
        if (string.IsNullOrWhiteSpace(root)) return (IReadOnlyList<AbandonedTransactionInfo>)Array.Empty<AbandonedTransactionInfo>();
        return SharedWorkflowTransactionGuard.ElencaTransazioniAbbandonate(new DataPaths(root));
    });

    /// <summary>
    /// Azione guidata ESPLICITA, solo Master: ripristina (o chiude con evidenza) UNA transazione abbandonata. Mai forzata: stesse verifiche
    /// per hash del percorso automatico (marker scaduto, ricevuta certificata assente, file ancora identici a before/after, sincronizzazione
    /// ferma), ma senza l'attesa di 12 h; ogni esito e' registrato nell'audit.
    /// </summary>
    public Task<AbandonedRestoreResult> RestoreAbandonedTransactionAsync(Guid id, string operatore, Func<bool> isMaster, Action<string, string, string>? audit = null,
        bool confermaMarkerRecente = false) =>
        Task.Run(() =>
        {
            if (!isMaster()) return new AbandonedRestoreResult(false, LocalizationService.Instance.Traduci("SaluteBaselineSoloMaster"), Array.Empty<string>());
            var root = _source()?.Root;
            if (string.IsNullOrWhiteSpace(root)) return new AbandonedRestoreResult(false, LocalizationService.Instance.Traduci("SaluteBaselineNessunaCartella"), Array.Empty<string>());
            var r = SharedWorkflowTransactionGuard.RipristinaTransazioneAbbandonata(new DataPaths(root), id, operatore, confermaMarkerRecente);
            Registra("ripristino-transazione", $"{operatore}: {id:N}; eseguito={r.Eseguito}; {r.DettaglioInterno}");
            // Una richiesta di conferma non e' un rifiuto ne' un'azione: nulla e' stato toccato, si audita solo l'esito finale.
            if (!r.RichiedeConferma)
            {
                try { audit?.Invoke(r.Eseguito ? "RipristinaTransazioneAbbandonata" : "RipristinoTransazioneAbbandonataRifiutato", id.ToString("N"), r.DettaglioInterno); }
                catch (Exception ex) { CrashLogService.Registra("Audit ripristino transazione abbandonata", ex); }
            }
            return new AbandonedRestoreResult(r.Eseguito, r.Messaggio, r.File) { NeedsConfirmation = r.RichiedeConferma };
        }).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result.Restored) _ = RunAsync("ripristino-transazione", light: false, selfHeal: false);
            return t.GetAwaiter().GetResult();
        }, TaskScheduler.Default);

    public void Dispose()
    {
        System.Threading.Timer? t;
        lock (_gate) { _disposed = true; t = _timer; _timer = null; }
        t?.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
    }
}
