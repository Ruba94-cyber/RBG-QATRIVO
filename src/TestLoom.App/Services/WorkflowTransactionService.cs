using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace TestLoom.App.Services;

/// <summary>
/// Unit of Work durevole per le operazioni applicative che modificano più JSON autorevoli.
///
/// TestLoom usa file JSON su OneDrive/SharePoint come source of truth: non esiste una transazione filesystem
/// distribuita che possa rendere atomici Test + Segnalazioni + NC + CR. Questo servizio aggiunge quindi una
/// transazione applicativa con before-image locale e marker condiviso. Prima di ogni mutazione il contenuto
/// precedente viene copiato e flushato su disco locale; se una fase successiva fallisce, tutti i file già
/// toccati vengono ripristinati in ordine inverso. Un crash lascia il manifest locale e viene recuperato al
/// successivo avvio dello stesso workspace.
///
/// Il marker pending blocca i client che lo vedono durante il commit; NON è però sufficiente da solo perché
/// OneDrive può consegnare i file in ordine diverso. Le quattro famiglie di record workflow portano quindi
/// TransactionId + DeviceId e il commit viene pubblicato nel ledger bounded del device con gli hash finali.
/// Master data, recovery envelope, audit e altri side-effect possono essere before-image protected, ma non
/// entrano nella receipt di visibilità perché non sono parte del read-model atomico Test/NC/CR/Segnalazioni.
///
/// Dal formato manifest v1 ogni entry distingue inoltre la semplice Capture da una mutazione realmente
/// completata. Il rollback può così ripristinare/cancellare SOLO byte che appartengono ancora alla propria
/// transazione: se un altro processo/PC ha cambiato il path dopo la nostra write/delete, la recovery resta
/// fail-closed in RecoveryRequired senza sovrascrivere o cancellare il contenuto concorrente.
/// </summary>
public static class WorkflowTransactionService
{
    private const int CurrentMutationTrackingVersion = 1;

    /// <summary>Durata del lease del marker condiviso (review P2.4): un marker il cui ultimo battito è più vecchio è scaduto.</summary>
    internal static readonly TimeSpan MarkerLease = TimeSpan.FromSeconds(180);

    /// <summary>Intervallo minimo tra due battiti del proprietario sul marker condiviso (review P2.4).</summary>
    internal static readonly TimeSpan MarkerHeartbeatInterval = TimeSpan.FromSeconds(30);
    private static readonly AsyncLocal<WorkflowTransaction?> Current = new();
    private static readonly AsyncLocal<int> InternalIoDepth = new();

    // Contatore di processo (non AsyncLocal): Current/IsActive valgono solo per il flusso async/thread che ha
    // aperto la transazione, quindi non bastano a un osservatore su un thread DIVERSO (es. il backup giornaliero
    // in background, che gira sul proprio Thread dedicato) per sapere se una Unit of Work è in corso altrove nel
    // processo, tipicamente sul thread UI durante un Salva. IsActiveAnywhere risponde a questa domanda diversa:
    // non sostituisce IsActive negli usi esistenti (nested-transaction guard, prompt prepare, ecc.), è pensato
    // solo per un preflight cross-thread "posso partire ora o conviene rinviare".
    private static int _globalActiveCount;

    // Transazioni ancora in corso in questo processo (da Begin fino al completamento di commit/rollback). La recovery le salta:
    // una riverifica concorrente (es. Begin di un altro thread) non deve annullare il lavoro di una transazione viva.
    private static readonly ConcurrentDictionary<Guid, byte> _attive = new();

    /// <summary>Nome dell'operatore corrente (impostato dall'applicazione); scritto nel marker condiviso per sapere chi ha avviato un salvataggio. Null se non disponibile.</summary>
    public static Func<string?>? OperatorNameProvider { get; set; }

    public static bool IsActive => Current.Value != null;
    public static Guid? ActiveId => Current.Value?.Manifest.Id;
    public static bool IsActiveAnywhere => Volatile.Read(ref _globalActiveCount) > 0;

    /// <summary>
    /// Vero se la transazione <paramref name="id"/> è ancora in corso in QUESTO processo (da Begin fino al termine di commit/rollback). È l'unica
    /// condizione per cui un marker più vecchio del limite assoluto (<see cref="SharedWorkflowTransactionGuard.MarkerMaxAge"/>) conta ancora come vivo.
    /// </summary>
    internal static bool IsLiveLocally(Guid id) => _attive.ContainsKey(id);

    /// <summary>Solo test: invocato dentro il lock del marker, dopo lo snapshot delle entry e prima della scrittura, per riprodurre le corse con Capture/Record*.</summary>
    internal static Action? MarkerWriteTestHook { get; set; }

    /// <summary>Solo test: invocato con la radice appena la cartella tx-* di una nuova transazione diventa visibile alla recovery degli altri thread.</summary>
    internal static Action<string>? TransazioneVisibileTestHook { get; set; }

    private static int _timerBattitoAttivi;

    /// <summary>Numero di timer di battito del marker ancora vivi nel processo (diagnostica/test: dopo ogni uscita non conclusiva deve tornare al valore precedente).</summary>
    internal static int TimerBattitoAttivi => Volatile.Read(ref _timerBattitoAttivi);

    public static WorkflowTransactionScope Begin(DataPaths paths, string description)
    {
        if (Current.Value != null)
            throw new InvalidOperationException("Esiste già una transazione workflow attiva nello stesso flusso.");

        // Controllo di salute leggero e non bloccante (debounce interno): il chiamante non attende mai l'esito.
        StorageHealthService.Current?.NotifyCriticalOperation();

        // Riprova il recupero delle transazioni locali rimaste pendenti: finché la ricevuta di una di esse non è verificabile
        // le scritture restano bloccate e il motivo esatto viene riportato a chi salva.
        RecoverPending(paths);
        SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(paths, "Avvio salvataggio workflow");

        var tx = WorkflowTransaction.Create(paths, description);
        Current.Value = tx;   // già registrata in _attive da Create
        Interlocked.Increment(ref _globalActiveCount);
        return new WorkflowTransactionScope(tx);
    }

    public static void Execute(DataPaths paths, string description, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (IsActive)
        {
            action();
            return;
        }

        using var tx = Begin(paths, description);
        action();
        tx.Commit();
    }

    public static T Execute<T>(DataPaths paths, string description, Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (IsActive) return action();

        using var tx = Begin(paths, description);
        var result = action();
        tx.Commit();
        return result;
    }

    internal static void BeforeWrite(string path)
    {
        if (InternalIoDepth.Value > 0) return;
        var tx = Current.Value;
        if (tx == null || !tx.Manages(path)) return;
        tx.Capture(path);
    }

    /// <summary>
    /// Decisione 6.4.2 (docs/PIANO_6.4.2.md §1): i JSON di dominio ordinari non vengono più stampati con
    /// _ditmTx/_ditmTxDevice. Stampare quei marker li rendeva leggibili solo dopo che la receipt cross-file si
    /// assestava (WorkflowTransactionVisibilityService.VerifyReceiptSettled, rimosso) — bastava che un ALTRO
    /// file della stessa transazione venisse legittimamente riscritto da un salvataggio successivo perché la
    /// receipt non si assestasse più "per sempre", con il file bloccato "in attesa di sincronizzazione" anche a
    /// PC singolo. Un JSON di dominio sintatticamente valido è ora sempre leggibile: i byte vengono scritti
    /// as-is. La Unit of Work locale (before-image/rollback, RecordFinal/BuildCommitReceipt più sotto) e il
    /// ledger dei commit restano solo per la crash-recovery (VerificaRicevutaCommit/RecoverPending), non più
    /// per un gate di lettura cross-file. Le delete transazionali restano tombstone (vedi DeleteFile/CreateTombstone
    /// sotto): un tombstone è un'eliminazione logica senza bisogno di receipt.
    /// </summary>
    internal static byte[] PrepareJsonWrite(string path, ReadOnlySpan<byte> bytes) => bytes.ToArray();

    /// <summary>
    /// Registra la write completata per QUALUNQUE path gestito dalla transazione, non soltanto per i quattro
    /// record visibility-managed. L'hash finale è necessario anche ai master/recovery/side-effect per sapere
    /// se il rollback possiede ancora i byte che sta per ripristinare. BuildCommitReceipt filtra comunque i
    /// soli path visibility-managed, quindi il protocollo condiviso delle receipt non cambia.
    /// </summary>
    internal static void AfterWrite(string path, ReadOnlySpan<byte> bytes)
    {
        if (InternalIoDepth.Value > 0) return;
        var tx = Current.Value;
        if (tx == null || !tx.Manages(path)) return;
        try { tx.RecordFinal(path, WorkflowTransactionVisibilityService.Hash(bytes), logicallyDeleted: false); }
        catch (Exception ex)
        {
            // La scrittura è già avvenuta sul disco: un errore di registrazione non la annulla e non deve farla risultare fallita
            // al chiamante. La transazione diventa non committabile: Commit rifiuta e il rollback ripristina il before-image.
            tx.MarkFault(ex);
            CrashLogService.Registra($"Registrazione della mutazione transazionale: {path}", ex);
        }
    }

    /// <summary>
    /// Intenzione registrata prima dello spostamento atomico (review P1.9): l'hash atteso permette alla recovery di distinguere,
    /// dopo un crash tra File.Move e la registrazione finale, una mutazione avvenuta da una non avvenuta. Un errore qui precede
    /// la mutazione: il file è intatto e la scrittura fallisce normalmente.
    /// </summary>
    internal static void BeforeMove(string path, ReadOnlySpan<byte> bytes)
    {
        if (InternalIoDepth.Value > 0) return;
        var tx = Current.Value;
        if (tx == null || !tx.Manages(path)) return;
        tx.RecordWriteIntent(path, WorkflowTransactionVisibilityService.Hash(bytes));
    }

    public static void ProtectFile(string path)
    {
        if (InternalIoDepth.Value > 0) return;
        var tx = Current.Value;
        if (tx == null || !tx.Manages(path)) return;
        tx.Capture(path);
    }

    /// <summary>
    /// Da chiamare PRIMA della prima scrittura con il file che l'operazione scrivera' di sicuro per ultimo (limite D4). Il marker elenca
    /// solo i file gia' catturati: se il PC sparisce fra una scrittura e la successiva, senza questa voce l'operazione a meta' sembra
    /// completa agli altri PC. Con la voce presente risulta uno stato misto, e valgono le garanzie del ripristino gia' esistente.
    /// Non passare file che potrebbero non essere scritti: un'operazione completa sembrerebbe a meta'. Il formato del marker non cambia.
    /// </summary>
    public static void ProteggiUltimoFile(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)) ProtectFile(path);
    }

    /// <summary>
    /// Le delete dei quattro record di dominio diventano tombstone visibility-managed. Altri JSON eventualmente
    /// cancellati dentro la Unit of Work restano semplici delete fisiche, ma la before-image ne consente il rollback.
    /// Una delete obbligatoria fallita rende inoltre la transazione non committabile: alcuni repository storici
    /// intercettano errori di cleanup per poterli mostrare in diagnostica, ma dentro una Unit of Work quel catch
    /// non deve mai trasformare una rimozione fallita in un commit parziale con vecchio+nuovo path entrambi visibili.
    /// </summary>
    public static void DeleteFile(string path)
    {
        var tx = Current.Value;
        try
        {
            if (InternalIoDepth.Value == 0 && tx != null && tx.Manages(path) && tx.RequiresVisibility(path))
            {
                if (!File.Exists(path)) return;
                var original = File.ReadAllBytes(path);
                tx.Capture(path);
                var tombstone = WorkflowTransactionVisibilityService.CreateTombstone(
                    tx.Manifest.Id,
                    tx.Manifest.DeviceId,
                    Path.GetFileName(path),
                    original);
                // Intenzione registrata prima dello spostamento del tombstone (review P1.9).
                tx.RecordWriteIntent(path, WorkflowTransactionVisibilityService.Hash(tombstone));
                InternalIoDepth.Value++;
                try { WriteBytesDurable(path, tombstone); }
                finally { InternalIoDepth.Value--; }
                tx.RecordFinal(path, WorkflowTransactionVisibilityService.Hash(tombstone), logicallyDeleted: true);
                return;
            }

            ProtectFile(path);
            if (File.Exists(path))
            {
                // Intenzione registrata prima della delete fisica (review P1.9): dopo un crash la recovery ripristina il file.
                if (InternalIoDepth.Value == 0 && tx != null && tx.Manages(path)) tx.RecordDeleteIntent(path);
                File.Delete(path);
                // Una delete fisica è considerata completata soltanto se il path è realmente sparito. Se un
                // watcher/replica lo ricrea immediatamente non possiamo rivendicarne l'ownership nel rollback.
                if (File.Exists(path))
                    throw new IOException($"Il file '{Path.GetFileName(path)}' è ricomparso durante l'eliminazione transazionale.");
                if (InternalIoDepth.Value == 0 && tx != null && tx.Manages(path))
                    tx.RecordPhysicalDelete(path);
            }
        }
        catch (Exception ex)
        {
            if (InternalIoDepth.Value == 0 && tx != null && tx.Manages(path))
                tx.MarkFault(ex);
            throw;
        }
    }

    public static bool DeferAfterCommit(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var tx = Current.Value;
        if (tx == null || !tx.CanDefer) return false;
        tx.DeferCommit(action);
        return true;
    }

    public static bool DeferAfterRollback(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var tx = Current.Value;
        if (tx == null || !tx.CanDefer) return false;
        tx.DeferRollback(action);
        return true;
    }

    public static void RecoverPending(DataPaths paths)
    {
        foreach (var txDir in TransactionDirectoriesForRecovery(paths.Root))
        {
            try
            {
                // Transazione viva in questo processo: va saltata PRIMA di aprirne il manifest, altrimenti la lettura concorrente
                // può far fallire il PersistManifest del proprietario (D1 del chaos test).
                var dirName = Path.GetFileName(txDir);
                if (dirName.StartsWith("tx-", StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParseExact(dirName.AsSpan(3), "N", out var attivaId) && _attive.ContainsKey(attivaId))
                    continue;
                var manifestPath = Path.Combine(txDir, "manifest.json");
                var manifest = ReadManifest(manifestPath);
                if (manifest == null)
                {
                    // Conclusa e ripulita da un altro thread dopo l'elenco delle cartelle: non c'è più nulla da recuperare.
                    if (!Directory.Exists(txDir)) continue;
                    throw new InvalidDataException($"Manifest di recovery illeggibile: {manifestPath}");
                }
                if (!SameRoot(manifest.WorkspaceRoot, paths.Root)
                    && !string.Equals(WorkspaceLocalPaths.ComputeWorkspaceKey(manifest.WorkspaceRoot),
                        WorkspaceLocalPaths.ComputeWorkspaceKey(paths.Root), StringComparison.Ordinal))
                    throw new InvalidDataException("La recovery area non appartiene al workspace atteso.");

                // Transazione ancora in corso in questo processo (un altro thread): non è una recovery.
                if (_attive.ContainsKey(manifest.Id)) continue;

                // Il chiamante può essere un altro processo: in quel caso _attive è vuoto. Non ripristinare
                // il before-image mentre il proprietario conserva un marker con lease ancora valido.
                SharedWorkflowTransactionGuard.EnsureRecoveryMarkerNotLive(paths, manifest.Id, manifest.DeviceId);
                SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(
                    paths, "Recovery transazione workflow", manifest.Id);

                var tx = WorkflowTransaction.FromExisting(paths, txDir, manifest);
                // Il manifest Committed è scritto solo dopo la pubblicazione della ricevuta. Altrimenti decide Rollback,
                // che interroga il ledger: mai ripristino su esito incerto.
                if (manifest.State == WorkflowTransactionState.Committed)
                    tx.CleanupCommitted();
                else
                    tx.Rollback();
            }
            catch (WorkflowVerificaPendenteException)
            {
                // Esito indeterminato: nessun file è stato toccato, il messaggio è già localizzato.
                throw;
            }
            catch (Exception ex) when (ex.InnerException is WorkflowRollbackConflictException)
            {
                // Il proprietario torna dopo ore/giorni e un altro PC ha nel frattempo modificato i file: la transazione non è mai stata
                // committata (nessuna ricevuta) e ripristinare le before-image cancellerebbe il lavoro altrui. Nessun blocco permanente:
                // le before-image restano conservate in quarantena locale per la revisione, il marker condiviso viene chiuso.
                QuarantineLocalTransaction(paths, txDir, ex.InnerException!);
            }
            catch (Exception ex)
            {
                CrashLogService.Registra($"Recovery transazione workflow: {txDir}", ex);
                throw new InvalidDataException("È presente un salvataggio TestLoom interrotto che non è stato possibile ripristinare automaticamente. Scrittura bloccata per evitare perdita di stato.", ex);
            }
        }
    }

    private static void QuarantineLocalTransaction(DataPaths paths, string txDir, Exception conflict)
    {
        var name = Path.GetFileName(txDir);
        var qdir = Path.Combine(WorkspaceDirectory(paths.Root), "quarantine");
        WorkspaceRootGuard.CreateDirectoryUnderRoot(qdir);
        var target = Path.Combine(qdir, $"{name}.{DateTime.UtcNow:yyyyMMddTHHmmss}");
        Directory.Move(txDir, target);
        if (name.StartsWith("tx-", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(name.AsSpan(3), "N", out var id))
        {
            try { DeleteTechnicalFile(SharedMarkerPath(paths.Root, id)); }
            catch (Exception ex) { CrashLogService.Registra($"Chiusura marker transazione in conflitto {id:N}", ex); }
        }
        DiagnosticTraceService.Registra("Transazione.RecoveryInConflitto",
            $"dir={name}; before-image conservate in {target}; motivo={conflict.Message}");
    }

    public sealed class WorkflowTransactionScope : IDisposable
    {
        private WorkflowTransaction? _tx;
        private bool _completed;
        private bool _globalActiveReleased;
        private readonly Guid _id;

        internal WorkflowTransactionScope(WorkflowTransaction tx)
        {
            _tx = tx;
            _id = tx.Manifest.Id;
        }

        public Guid Id => _tx?.Manifest.Id ?? Guid.Empty;
        internal DateTime StartedUtc => _tx?.Manifest.StartedUtc ?? default;

        /// <summary>Esegue un giro del battito periodico (stesso percorso del timer). Usato dai test di concorrenza per non dipendere dal timer reale.</summary>
        internal void EseguiBattitoPeriodico() => _tx?.BattitoPeriodico();

        /// <summary>Solo test: il marker condiviso è stato dichiarato perso (cancellato/sostituito da un altro PC).</summary>
        internal bool MarkerPerso => _tx?.MarkerPerso ?? false;

        private void ReleaseGlobalActive()
        {
            if (_globalActiveReleased) return;
            _globalActiveReleased = true;
            _attive.TryRemove(_id, out _);
            Interlocked.Decrement(ref _globalActiveCount);
        }

        public void Commit()
        {
            if (_completed || _tx == null) return;
            // Un errore durante il commit non viene interpretato qui: se la pubblicazione è avvenuta, la ricevuta nel ledger
            // lo dirà a Rollback (vedi WorkflowTransaction.Rollback), che non ripristina mai su esito incerto. Il Dispose che
            // segue può sostituire l'eccezione originale, quindi la causa viene registrata prima.
            try
            {
                _tx.Commit();
                _completed = true;
                StorageHealthService.Current?.NotifySaveSucceeded();
            }
            catch (Exception ex)
            {
                CrashLogService.Registra($"Commit transazione workflow {_id:N}", ex);
                StorageHealthService.Current?.NotifyIoError(ex);
                throw;
            }
            finally
            {
                if (_completed)
                {
                    if (ReferenceEquals(Current.Value, _tx)) Current.Value = null;
                    _tx = null;
                    ReleaseGlobalActive();
                }
            }
        }

        public void Rollback()
        {
            if (_completed || _tx == null) return;
            try { _tx.Rollback(); }
            finally
            {
                _completed = true;
                if (ReferenceEquals(Current.Value, _tx)) Current.Value = null;
                _tx = null;
                ReleaseGlobalActive();
            }
        }

        public void Dispose()
        {
            if (!_completed) Rollback();
        }
    }

    internal sealed class WorkflowTransaction
    {
        private readonly DataPaths _paths;
        private readonly string _transactionDirectory;
        private readonly string _manifestPath;
        private readonly string _sharedMarkerPath;
        private readonly HashSet<string> _captured;
        private readonly List<Action> _afterCommit = new();
        private readonly List<Action> _afterRollback = new();
        private Exception? _fault;
        private bool _finished;
        private bool _committing;

        // true se la pubblicazione della ricevuta è avvenuta o potrebbe essere avvenuta. Senza tentativo la ricevuta non può
        // esistere e l'assenza è certa senza leggere il ledger; con tentativo l'esito è quello della ricevuta nel ledger.
        private bool _pubblicazioneTentata;

        // Ultimo battito scritto nel marker condiviso. Resta null finché il marker non è scritto da questa istanza (es. recovery).
        private DateTime? _ultimoBattitoUtc;

        // Identità della radice condivisa catturata a Begin (null per le istanze di recovery o se la radice non esisteva). Vedi WorkspaceRootGuard.
        private WorkspaceRootIdentity? _rootIdentity;

        // Before-image da pubblicare nel marker condiviso (additivo): una per file, con limite di dimensione, indicizzate per BackupFile.
        private readonly Dictionary<string, string?> _beforeImagesMarker = new(StringComparer.OrdinalIgnoreCase);
        private long _beforeImagesMarkerBytes;
        private const int MaxBeforeImageBytes = 192 * 1024;
        private const int MaxBeforeImagesTotalBytes = 384 * 1024;

        public WorkflowTransactionManifest Manifest { get; }
        public bool CanDefer => !_finished && !_committing;

        private WorkflowTransaction(DataPaths paths, string transactionDirectory, WorkflowTransactionManifest manifest, bool pubblicazioneTentata)
        {
            _paths = paths;
            _transactionDirectory = transactionDirectory;
            _manifestPath = Path.Combine(transactionDirectory, "manifest.json");
            _sharedMarkerPath = SharedMarkerPath(paths.Root, manifest.Id);
            Manifest = manifest;
            _captured = manifest.Entries.Select(e => NormalizePath(e.Path)).ToHashSet(PathComparer);
            _pubblicazioneTentata = pubblicazioneTentata;
        }

        public static WorkflowTransaction Create(DataPaths paths, string description)
        {
            var id = Guid.NewGuid();
            var txDir = Path.Combine(WorkspaceDirectory(paths.Root), $"tx-{id:N}");
            var preparationDir = Path.Combine(WorkspaceDirectory(paths.Root), $"prepare-{id:N}");
            var deviceId = DeviceIdentityService.GetOrCreate();
            // Registrata PRIMA che una sua cartella (prepare-* poi tx-*) sia visibile: un altro thread, tra questo punto e il ritorno a Begin,
            // la scambierebbe per un salvataggio interrotto (la recovery ne annullerebbe il lavoro).
            _attive.TryAdd(id, 0);
            try { Directory.CreateDirectory(preparationDir); }
            catch { _attive.TryRemove(id, out _); throw; }
            var manifest = new WorkflowTransactionManifest
            {
                Id = id,
                DeviceId = deviceId,
                WorkspaceRoot = Path.GetFullPath(paths.Root),
                Description = description,
                StartedUtc = DateTime.UtcNow,
                State = WorkflowTransactionState.Prepared,
                MutationTrackingVersion = CurrentMutationTrackingVersion
            };
            var preparation = new WorkflowTransaction(paths, preparationDir, manifest, pubblicazioneTentata: false);

            try
            {
                preparation.PersistManifest();
                // Il marker condiviso NON si pubblica più qui: un salvataggio bloccato dalla validazione o annullato prima di
                // toccare un file non deve mai creare né cancellare un file nella cartella OneDrive. Il 2026-12-11 due soli marker
                // a zero voci, nati da salvataggi annullati, sono ricomparsi sugli altri PC dopo la cancellazione e hanno bloccato
                // tutti. Il marker viene pubblicato al primo Capture, cioè subito prima della prima mutazione reale.
                Directory.Move(preparationDir, txDir);
                TransazioneVisibileTestHook?.Invoke(paths.Root);

                var tx = new WorkflowTransaction(paths, txDir, manifest, pubblicazioneTentata: false);
                // Identità della radice condivisa: ogni mutazione e il commit la riverificano (radice rinominata/spostata a metà salvataggio).
                if (Directory.Exists(paths.Root)) tx._rootIdentity = WorkspaceRootGuard.Capture(paths.Root);
                SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(paths, "Avvio salvataggio workflow", id);
                return tx;
            }
            catch
            {
                try
                {
                    if (Directory.Exists(txDir))
                        new WorkflowTransaction(paths, txDir, manifest, pubblicazioneTentata: false).AbortPrepared();
                    else
                        preparation.AbortPrepared();
                }
                finally { _attive.TryRemove(id, out _); }
                throw;
            }
        }

        public static WorkflowTransaction FromExisting(DataPaths paths, string txDir, WorkflowTransactionManifest manifest)
        {
            if (string.IsNullOrWhiteSpace(manifest.DeviceId))
                manifest.DeviceId = DeviceIdentityService.GetOrCreate();
            // Dopo un crash non si sa se la pubblicazione è avvenuta. Può essere tentata solo se esistono entry pubblicabili
            // (BuildCommitReceipt include solo quelle): in quel caso la ricevuta va verificata nel ledger.
            var pubblicabili = manifest.Entries.Any(e =>
                !string.IsNullOrWhiteSpace(e.FinalSha256) &&
                TestLoomStorageOwnership.IsVisibilityManagedDomainJsonPath(paths.Root, e.Path));
            return new WorkflowTransaction(paths, txDir, manifest, pubblicazioneTentata: pubblicabili);
        }

        public bool Manages(string path)
        {
            try
            {
                var full = Path.GetFullPath(path);
                var root = Path.GetFullPath(_paths.Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return full.StartsWith(root, PathComparison) && !IsTransactionTechnicalPath(full);
            }
            catch { return false; }
        }

        public bool RequiresVisibility(string path) =>
            TestLoomStorageOwnership.IsVisibilityManagedDomainJsonPath(_paths.Root, path);

        /// <summary>
        /// Fallisce (WorkspaceRootChangedException) se la radice condivisa non è più quella su cui la transazione è nata. Nessuna scrittura
        /// e nessun commit può proseguire su una radice rinominata, spostata o sostituita: la transazione resta rollbackabile e il
        /// chiamante conserva la modifica (bozza/coda locale).
        /// </summary>
        private void VerifyRoot(bool completo = false)
        {
            if (_rootIdentity == null) return;
            WorkspaceRootGuard.Verify(_rootIdentity, completo);
        }

        public void Capture(string path)
        {
            if (_finished || _committing) throw new InvalidOperationException("Transazione workflow non più modificabile.");
            VerifyRoot();
            // Marker perso (cancellato da un altro PC): nessuna ulteriore mutazione, prima di toccare qualunque file.
            if (_markerLost) throw MarkerPersoException();
            var full = Path.GetFullPath(path);
            var normalized = NormalizePath(full);
            if (!_captured.Add(normalized)) return;

            if (_ultimoBattitoUtc == null && !_markerPubblicato)
            {
                // Prima mutazione della transazione: da qui esiste uno stato potenzialmente intermedio, quindi il marker serve.
                // La verifica di concorrenza avviene subito dopo la pubblicazione e PRIMA di toccare qualunque file.
                try
                {
                    WriteSharedMarker(crea: true);
                    _markerPubblicato = true;
                    SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "Avvio salvataggio workflow", Manifest.Id);
                }
                catch
                {
                    _captured.Remove(normalized);
                    _markerPubblicato = false;
                    _ultimoBattitoUtc = null;
                    try { DeleteTechnicalFile(_sharedMarkerPath); } catch { /* il marker scaduto verrà risolto dalla barriera */ }
                    throw;
                }
            }

            var entry = new WorkflowTransactionEntry
            {
                Path = full,
                Existed = File.Exists(full),
                BackupFile = $"before-{Manifest.Entries.Count:D4}.bin"
            };

            if (entry.Existed)
            {
                var backup = Path.Combine(_transactionDirectory, entry.BackupFile);
                CopyDurable(full, backup);
                entry.BeforeSha256 = WorkflowTransactionVisibilityService.Hash(File.ReadAllBytes(backup));
            }

            // Review fix #4: le entry sono lette dal battito su un altro thread (BuildMarkerEntries): ogni mutazione sotto lo stesso lock.
            lock (_markerLock)
            {
                Manifest.Entries.Add(entry);
                Manifest.State = WorkflowTransactionState.Applying;
            }
            PersistManifest();
            // Il marker è sparito durante questo aggiornamento (un altro PC lo ha chiuso): la entry è solo catturata, il file è ancora intatto.
            if (_markerLost) throw MarkerPersoException();
        }

        public void RecordFinal(string path, string sha256, bool logicallyDeleted)
        {
            if (_finished || _committing) throw new InvalidOperationException("Transazione workflow non più modificabile.");
            VerifyRoot();
            var full = Path.GetFullPath(path);
            var entry = FindOrCapture(full);
            lock (_markerLock)
            {
                entry.FinalSha256 = sha256;
                entry.LogicallyDeleted = logicallyDeleted;
                entry.PhysicallyDeleted = false;
                entry.MutationCompleted = true;
                entry.IntendedSha256 = null;
                entry.IntendedDelete = false;
                // Firma economica (lunghezza + mtime) del file appena scritto: il pre-commit rifa l'hash solo se cambia.
                entry.FinalLength = null; entry.FinalWriteTicks = null;
                try
                {
                    var fi = new FileInfo(full);
                    if (fi.Exists) { entry.FinalLength = fi.Length; entry.FinalWriteTicks = fi.LastWriteTimeUtc.Ticks; }
                }
                catch (Exception) { /* senza firma si ricade sull'hash completo */ }
            }
            PersistManifest();
        }

        public void RecordPhysicalDelete(string path)
        {
            if (_finished || _committing) throw new InvalidOperationException("Transazione workflow non più modificabile.");
            VerifyRoot();
            var full = Path.GetFullPath(path);
            var entry = FindOrCapture(full);
            lock (_markerLock)
            {
                entry.FinalSha256 = null;
                entry.LogicallyDeleted = false;
                entry.PhysicallyDeleted = true;
                entry.MutationCompleted = true;
                entry.IntendedSha256 = null;
                entry.IntendedDelete = false;
            }
            PersistManifest();
        }

        /// <summary>
        /// Intenzione di scrittura registrata PRIMA di File.Move (review P1.9). Il rollback la usa se la conferma finale manca.
        /// </summary>
        public void RecordWriteIntent(string path, string sha256Atteso)
        {
            if (_finished || _committing) throw new InvalidOperationException("Transazione workflow non più modificabile.");
            VerifyRoot();
            var full = Path.GetFullPath(path);
            var entry = FindOrCapture(full);
            lock (_markerLock)
            {
                entry.IntendedSha256 = sha256Atteso;
                entry.IntendedDelete = false;
            }
            PersistManifest();
        }

        /// <summary>
        /// Intenzione di eliminazione fisica registrata PRIMA di File.Delete (review P1.9).
        /// </summary>
        public void RecordDeleteIntent(string path)
        {
            if (_finished || _committing) throw new InvalidOperationException("Transazione workflow non più modificabile.");
            VerifyRoot();
            var full = Path.GetFullPath(path);
            var entry = FindOrCapture(full);
            lock (_markerLock)
            {
                entry.IntendedSha256 = null;
                entry.IntendedDelete = true;
            }
            PersistManifest();
        }

        private WorkflowTransactionEntry FindOrCapture(string full)
        {
            var normalized = NormalizePath(full);
            var entry = Manifest.Entries.LastOrDefault(e => NormalizePath(e.Path).Equals(normalized, PathComparison));
            if (entry != null) return entry;
            Capture(full);
            return Manifest.Entries.Last(e => NormalizePath(e.Path).Equals(normalized, PathComparison));
        }

        public void MarkFault(Exception ex)
        {
            ArgumentNullException.ThrowIfNull(ex);
            Interlocked.CompareExchange(ref _fault, ex, null);
        }

        public void DeferCommit(Action action)
        {
            if (!CanDefer) throw new InvalidOperationException("Il commit della transazione è già iniziato.");
            _afterCommit.Add(action);
        }

        public void DeferRollback(Action action)
        {
            if (!CanDefer) throw new InvalidOperationException("Il commit/rollback della transazione è già iniziato.");
            _afterRollback.Add(action);
        }

        public void Commit()
        {
            if (_finished) return;
            _committing = true;
            WorkflowTransactionCommitReceipt receipt;
            try
            {
                if (_fault != null)
                    throw new IOException(
                        "La transazione TestLoom contiene una mutazione obbligatoria fallita. Commit bloccato: verrà eseguito il rollback per preservare lo stato precedente.",
                        _fault);

                // Ultimo controllo prima del punto di commit: stessa radice (id workspace incluso) e marker ancora al suo posto.
                VerifyRoot(completo: true);
                // Review fix #2: un marker cancellato da un altro PC (es. ripristino D4 dopo un battito in ritardo) NON va mai ricreato dal
                // battito: _markerLost lo ricorda anche se il file fosse ricomparso. Senza il nostro marker il commit non è sicuro.
                if (_markerLost) throw MarkerPersoException();
                if (_markerPubblicato)
                {
                    var stato = VerificaMarkerCondiviso();
                    if (stato == EsitoMarkerCondiviso.Perso) { DichiaraMarkerPerso(); throw MarkerPersoException(); }
                    // Inconcludente (radice non raggiungibile ora, p.es. disconnessione SMB breve): non e' una prova di perdita, ma senza
                    // marker verificabile il commit non e' sicuro. Commit rifiutato (rollback), SENZA dichiarare il marker perso.
                    if (stato == EsitoMarkerCondiviso.Inconcludente)
                        throw new IOException("Commit annullato: la cartella condivisa non è raggiungibile e il marker del salvataggio non è verificabile in questo momento. Riprova.");
                }
                // Prima di pubblicare la ricevuta ogni file gestito deve avere ancora i byte scritti da questa transazione.
                VerificaStatoFinaleAnteCommit();

                receipt = BuildCommitReceipt();
                if (receipt.Entries.Count > 0)
                {
                    // Punto di commit: la ricevuta pubblicata nel ledger è l'unica prova del commit. Un errore qui non dimostra che la
                    // ricevuta manchi: l'esito lo decide la verifica nel ledger (vedi Rollback), non questo metodo.
                    _pubblicazioneTentata = true;
                    WorkflowCommitLedgerService.Publish(_paths, receipt);
                }
                else
                {
                    // Senza record visibility-managed non esiste ricevuta: il commit è il manifest Committed.
                    Manifest.State = WorkflowTransactionState.Committed;
                    Manifest.CompletedUtc = receipt.CompletedUtc;
                    PersistManifest();
                }
            }
            catch
            {
                _committing = false;
                throw;
            }

            CompletaCommit(receipt.CompletedUtc);
        }

        private static WorkspaceRootChangedException MarkerPersoException() => new(
            "Il marker del salvataggio non è più presente nella cartella condivisa: la cartella è stata sostituita o il salvataggio è stato chiuso da un altro PC. Commit annullato.");

        /// <summary>
        /// Rilegge e rifà l'hash di ogni path mutato dalla transazione contro l'hash finale registrato (review fix #2): se un altro PC ha
        /// ripristinato o modificato un file dopo la nostra write, il ledger non deve dichiarare committato uno stato che non esiste più.
        /// </summary>
        [ThreadStatic] private static long _verificheHashAnteCommit;

        /// <summary>Solo test: numero di file per cui il pre-commit (sul thread corrente) ha dovuto rifare l'hash completo.</summary>
        internal static long VerificheHashAnteCommit => _verificheHashAnteCommit;

        private static string HashFileStreaming(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        }

        private void VerificaStatoFinaleAnteCommit()
        {
            foreach (var e in Manifest.Entries)
            {
                if (!e.MutationCompleted) continue;
                var nome = Path.GetFileName(e.Path);
                if (e.PhysicallyDeleted)
                {
                    if (File.Exists(e.Path))
                        throw new IOException($"Commit annullato: '{nome}' è ricomparso dopo l'eliminazione della transazione (modificato da un altro PC).");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(e.FinalSha256)) continue;
                string? hash;
                try
                {
                    // Percorso veloce: stessa lunghezza e stesso mtime registrati subito dopo la nostra scrittura = nessuno ha riscritto il file.
                    // Se differiscono (o la firma non c'e') si rifa l'hash, in streaming (nessun file caricato interamente in memoria).
                    var info = new FileInfo(e.Path);
                    if (info.Exists && e.FinalLength is long len && e.FinalWriteTicks is long ticks &&
                        info.Length == len && info.LastWriteTimeUtc.Ticks == ticks)
                        continue;
                    _verificheHashAnteCommit++;
                    hash = info.Exists ? HashFileStreaming(e.Path) : null;
                }
                catch (Exception ex) when (ex is not (FileNotFoundException or DirectoryNotFoundException))
                { throw new IOException($"Commit annullato: '{nome}' non è verificabile prima del commit.", ex); }
                if (hash == null || !string.Equals(hash, e.FinalSha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Commit annullato: '{nome}' non contiene più i byte scritti dalla transazione (modificato o ripristinato da un altro PC).");
            }
        }

        /// <summary>
        /// Passi successivi al commit avvenuto (ricevuta pubblicata oppure manifest committed). Non riportano errori come commit
        /// fallito: la ricevuta nel ledger è già l'esito autorevole e i passi residui vengono completati dalla recovery.
        /// Le azioni differite partono una sola volta.
        /// </summary>
        private void CompletaCommit(DateTime completedUtc)
        {
            if (Manifest.State != WorkflowTransactionState.Committed)
            {
                Manifest.State = WorkflowTransactionState.Committed;
                Manifest.CompletedUtc = completedUtc;
                try { PersistManifest(); }
                catch (Exception ex) { CrashLogService.Registra($"Manifest committed transazione {Manifest.Id:N}", ex); }
            }

            // La receipt rende il dominio verificabile senza più bisogno del marker pending.
            var markerRimosso = true;
            try { CloseSharedMarker(); }
            catch (Exception ex)
            {
                markerRimosso = false;
                CrashLogService.Registra($"Pulizia marker transazione committed {Manifest.Id:N}", ex);
            }

            var outboxRegistrata = PhaseDMasterPendingBatchOutbox.SegnaCommittata(_paths, Manifest.Id);

            if (ReferenceEquals(Current.Value, this)) Current.Value = null;
            foreach (var action in _afterCommit)
            {
                try { action(); }
                catch (Exception ex) { CrashLogService.Registra($"Effetto post-commit transazione {Manifest.Id:N}", ex); }
            }
            _afterCommit.Clear();

            // Con il marker ancora presente la directory resta: la recovery riprova la pulizia senza ripristinare nulla.
            if (markerRimosso && outboxRegistrata) DeleteDirectoryBestEffort(_transactionDirectory);
            _finished = true;
        }

        private WorkflowTransactionCommitReceipt BuildCommitReceipt()
        {
            var completedUtc = DateTime.UtcNow;
            var entries = Manifest.Entries
                .Where(e => !string.IsNullOrWhiteSpace(e.FinalSha256) && RequiresVisibility(e.Path))
                .Select(e => new WorkflowTransactionCommitEntry
                {
                    RelativePath = WorkflowTransactionVisibilityService.NormalizeRelativePath(_paths.Root, e.Path),
                    FinalSha256 = e.FinalSha256!,
                    LogicallyDeleted = e.LogicallyDeleted
                })
                .OrderBy(e => e.RelativePath, PathComparer)
                .ToList();

            return new WorkflowTransactionCommitReceipt
            {
                Id = Manifest.Id,
                StartedUtc = Manifest.StartedUtc,
                CompletedUtc = completedUtc,
                DeviceId = Manifest.DeviceId,
                Device = Environment.MachineName,
                Description = Manifest.Description,
                Entries = entries
            };
        }

        /// <summary>
        /// Esito autorevole del punto di commit: unica base per il ripristino. Un errore di lettura del ledger produce
        /// Sconosciuto, mai "ricevuta assente".
        /// </summary>
        public EsitoRicevutaCommit VerificaRicevutaCommit(out string? dettaglio) =>
            VerificaRicevutaCommit(out dettaglio, out _);

        private EsitoRicevutaCommit VerificaRicevutaCommit(out string? dettaglio, out bool irregolarita)
        {
            irregolarita = false;
            if (!_pubblicazioneTentata)
            {
                dettaglio = null;
                return EsitoRicevutaCommit.AssenteCertificata;
            }
            return WorkflowCommitLedgerService.VerificaRicevutaDettagliata(
                _paths, Manifest.DeviceId, Manifest.Id, Manifest.StartedUtc, out dettaglio, out irregolarita);
        }

        public void CleanupCommitted()
        {
            CloseSharedMarker();
            if (PhaseDMasterPendingBatchOutbox.SegnaCommittata(_paths, Manifest.Id))
                DeleteDirectoryBestEffort(_transactionDirectory);
            _finished = true;
        }

        public void Rollback()
        {
            try { RollbackCore(); }
            finally
            {
                // Review fix #1: QUALUNQUE uscita non conclusiva del rollback (esito Sconosciuto -> WorkflowVerificaPendenteException,
                // PersistManifest fallito, errori di ripristino, eccezioni impreviste) deve fermare il battito. Altrimenti il timer
                // tiene vivo il marker per sempre e blocca tutti i PC. Il marker resta (barriera per gli altri) e scade da solo.
                if (!_finished) FermaBattito();
            }
        }

        private void RollbackCore()
        {
            if (_finished) return;

            if (Manifest.State == WorkflowTransactionState.RolledBack)
            {
                // Rollback già concluso (crash o delete del marker fallita dopo la fine): nulla da ripristinare. Rifare il rollback
                // fallirebbe contro lo stato già ripristinato e produrrebbe un blocco permanente (RC4). Chiude solo gli artefatti.
                CloseSharedMarker();
                PhaseDMasterPendingBatchOutbox.Scarta(_paths, Manifest.Id);
                DeleteDirectoryBestEffort(_transactionDirectory);
                _finished = true;
                return;
            }

            var esito = VerificaRicevutaCommit(out var dettaglio, out var irregolarita);
            if (esito == EsitoRicevutaCommit.Committed)
            {
                // Ricevuta nel ledger: il commit è avvenuto. Nessuna before-image va ripristinata; i passi post-commit si completano.
                CompletaCommit(DateTime.UtcNow);
                return;
            }
            if (esito == EsitoRicevutaCommit.Sconosciuto)
            {
                // Esito indeterminato: la ricevuta potrebbe esistere in un ledger non leggibile e annullare le scritture
                // perderebbe un commit riuscito. Nessun file, manifest o marker viene toccato: il prossimo tentativo riverifica.
                // Eccezione: se il ledger è illeggibile per un'irregolarità PERMANENTE (righe corrotte, non un errore di I/O) il PC non deve
                // restare bloccato per sempre. Decidono gli hash dei file, mai la sola assenza della ricevuta (vedi sotto).
                if (!irregolarita) throw new WorkflowVerificaPendenteException(dettaglio);
                RisolviEsitoSconosciutoConProvaHash();
            }

            _committing = false;
            Manifest.State = WorkflowTransactionState.RollingBack;
            PersistManifest();

            var errori = new List<Exception>();
            InternalIoDepth.Value++;
            try
            {
                foreach (var entry in Manifest.Entries.AsEnumerable().Reverse())
                {
                    try
                    {
                        if (Manifest.MutationTrackingVersion >= CurrentMutationTrackingVersion)
                            RollbackTrackedEntry(entry);
                        else
                            RollbackLegacyEntryConservatively(entry);
                    }
                    catch (Exception ex)
                    {
                        errori.Add(ex);
                        CrashLogService.Registra($"Rollback transazione {Manifest.Id:N}: {entry.Path}", ex);
                    }
                }
            }
            finally { InternalIoDepth.Value--; }

            if (errori.Count > 0)
            {
                // Review fix #5: la recovery quarantena (RecoverPending) solo se TUTTI gli errori sono conflitti di ownership. Un solo
                // errore non-conflitto (I/O, before-image mancante/corrotta) significa che il ripristino è ancora possibile/atteso:
                // la causa riportata è allora il primo errore NON conflitto, mai un conflitto che ne maschererebbe la natura.
                var firstError = errori.All(e => e is WorkflowRollbackConflictException)
                    ? errori[0]
                    : errori.First(e => e is not WorkflowRollbackConflictException);
                Manifest.State = WorkflowTransactionState.RecoveryRequired;
                PersistManifest();
                // Il proprietario non sta più applicando nulla: il battito deve smettere, altrimenti il marker resterebbe "vivo" per sempre e
                // bloccherebbe anche la recovery di questo stesso PC. Il marker resta (blocca gli altri) e scade da solo.
                FermaBattito();
                throw new IOException("Rollback del salvataggio TestLoom incompleto. La recovery area è stata conservata e la scrittura deve restare bloccata fino al ripristino.", firstError);
            }

            foreach (var action in _afterRollback)
            {
                try { action(); }
                catch (Exception ex) { CrashLogService.Registra($"Effetto post-rollback transazione {Manifest.Id:N}", ex); }
            }

            Manifest.State = WorkflowTransactionState.RolledBack;
            Manifest.CompletedUtc = DateTime.UtcNow;
            PersistManifest();
            CloseSharedMarker();
            PhaseDMasterPendingBatchOutbox.Scarta(_paths, Manifest.Id);
            DeleteDirectoryBestEffort(_transactionDirectory);
            _finished = true;
        }

        /// <summary>
        /// Ricevuta non provabile per ledger corrotto ma file leggibili: l'unica prova è lo stato dei file rispetto agli hash registrati.
        /// Il rollback procede (ogni ripristino resta comunque protetto dall'hash atteso per entry) SOLO se non può annullare un commit:
        ///  - nessun file è allo stato finale: non c'è nulla da annullare;
        ///  - alcuni file sono allo stato finale e altri alla before-image, nessuno diverso: un commit richiede tutti i file allo stato
        ///    finale, quindi la transazione non è committata.
        /// Se invece tutti i file sono allo stato finale (potrebbe essere un commit riuscito), o un file ha un contenuto diverso, non si
        /// ripristina nulla e non si pubblica nessuna ricevuta: la transazione va in quarantena locale con le before-image (nessuna perdita,
        /// nessun blocco permanente) e i dati restano come sono, esattamente come per un PC esterno (AppliedFully).
        /// </summary>
        private void RisolviEsitoSconosciutoConProvaHash()
        {
            int soloPrima = 0, soloDopo = 0, altri = 0;
            foreach (var e in Manifest.Entries)
            {
                var senzaMutazione = !e.MutationCompleted && e.IntendedSha256 == null && !e.IntendedDelete;
                if (senzaMutazione && !e.PhysicallyDeleted) continue;   // solo Capture: nessuna prova da leggere
                string? hash = null;
                try { hash = File.Exists(e.Path) ? HashCurrent(e.Path) : null; }
                catch { altri++; continue; }

                var prima = e.Existed ? hash != null && string.Equals(hash, e.BeforeSha256, StringComparison.OrdinalIgnoreCase) : hash == null;
                var attesoHash = e.FinalSha256 ?? e.IntendedSha256;
                var dopo = e.PhysicallyDeleted || e.IntendedDelete
                    ? hash == null
                    : attesoHash != null && hash != null && string.Equals(hash, attesoHash, StringComparison.OrdinalIgnoreCase);
                if (prima && dopo) continue;
                if (prima) soloPrima++;
                else if (dopo) soloDopo++;
                else altri++;
            }

            if (altri == 0 && (soloDopo == 0 || soloPrima > 0))
            {
                DiagnosticTraceService.Registra("Transazione.RollbackSuProvaHash",
                    $"id={Manifest.Id:N}; ricevuta non provabile (ledger irregolare); file prima={soloPrima} dopo={soloDopo}");
                return;
            }

            var msg = "Ricevuta di commit non provabile (ledger con righe illeggibili) e i file potrebbero essere già nello stato committato: " +
                      "nessun ripristino, la transazione viene messa in quarantena con le before-image.";
            throw new IOException(msg, new WorkflowRollbackConflictException(msg));
        }

        private void RollbackTrackedEntry(WorkflowTransactionEntry entry)
        {
            // Intenzione registrata prima dello spostamento o della delete senza conferma finale (review P1.9): decide il contenuto reale.
            if (entry.IntendedSha256 != null || entry.IntendedDelete)
            {
                RollbackIntentoPendente(entry);
                return;
            }

            // Capture da sola non prova che TestLoom abbia toccato il target. È il caso cruciale di una WriteAtomic
            // create-only fallita perché un altro PC ha creato il file tra Capture e File.Move: non dobbiamo
            // cancellare quel file nel tentativo di "annullare" una mutazione che non è mai avvenuta.
            if (!entry.MutationCompleted) return;

            if (entry.PhysicallyDeleted)
            {
                // La nostra delete è ancora l'ultimo stato solo se il path è rimasto assente. Una ricreazione
                // concorrente appartiene a qualcun altro e non può essere sovrascritta dalla before-image.
                if (File.Exists(entry.Path))
                    throw new WorkflowRollbackConflictException($"Rollback bloccato: '{Path.GetFileName(entry.Path)}' è stato ricreato dopo la delete della transazione.");
                if (entry.Existed) RestoreBeforeImage(entry);
                return;
            }

            if (string.IsNullOrWhiteSpace(entry.FinalSha256))
                throw new InvalidDataException($"Manifest transazionale incompleto per '{Path.GetFileName(entry.Path)}': hash finale assente.");
            if (!File.Exists(entry.Path))
            {
                // Rollback ripreso dopo un'interruzione: un file creato da noi e già rimosso è lo stato desiderato.
                if (!entry.Existed) return;
                throw new WorkflowRollbackConflictException($"Rollback bloccato: '{Path.GetFileName(entry.Path)}' non è più presente dopo la write della transazione.");
            }

            var currentHash = HashCurrent(entry.Path);
            if (!string.Equals(currentHash, entry.FinalSha256, StringComparison.OrdinalIgnoreCase))
            {
                // Rollback ripreso: la before-image è già stata ripristinata prima dell'interruzione (idempotenza).
                if (entry.Existed && string.Equals(currentHash, entry.BeforeSha256, StringComparison.OrdinalIgnoreCase)) return;
                throw new WorkflowRollbackConflictException($"Rollback bloccato: '{Path.GetFileName(entry.Path)}' è stato modificato da un'altra postazione dopo la write TestLoom.");
            }

            if (entry.Existed) RestoreBeforeImage(entry);
            else File.Delete(entry.Path); // hash provato: stiamo eliminando esattamente il file creato da noi.
        }

        /// <summary>
        /// Intenzione registrata prima dello spostamento o della delete senza conferma finale (review P1.9): il processo può essere
        /// caduto dopo l'operazione sul file. Si decide sul contenuto reale. Il contenuto prodotto da noi (intenzione o ultima mutazione
        /// confermata) viene annullato; il before-image, o l'assenza originale, significa che la mutazione non è avvenuta; qualunque
        /// altro contenuto blocca la recovery senza toccare il file.
        /// </summary>
        private void RollbackIntentoPendente(WorkflowTransactionEntry entry)
        {
            var nome = Path.GetFileName(entry.Path);
            var presente = File.Exists(entry.Path);
            var hash = presente ? HashCurrent(entry.Path) : null;
            var nostro = hash != null &&
                (string.Equals(hash, entry.IntendedSha256, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(hash, entry.FinalSha256, StringComparison.OrdinalIgnoreCase));

            if (nostro)
            {
                if (entry.Existed) RestoreBeforeImage(entry);
                else File.Delete(entry.Path); // hash provato: stiamo eliminando esattamente il file prodotto da noi.
                return;
            }

            if (presente && entry.Existed && string.Equals(hash, entry.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                return; // mutazione non avvenuta: il contenuto è già l'originale.

            if (!presente)
            {
                if (!entry.Existed) return; // non esisteva prima e non esiste ora.
                if (entry.IntendedDelete)
                {
                    RestoreBeforeImage(entry); // eliminazione avvenuta: si riporta il before-image.
                    return;
                }
                throw new WorkflowRollbackConflictException($"Rollback bloccato: '{nome}' non è più presente dopo l'intenzione registrata dalla transazione.");
            }

            // Creato da un altro PC dopo la nostra Capture (create-only fallito): non è nostro e non va toccato.
            if (!entry.Existed && entry.FinalSha256 == null) return;
            throw new WorkflowRollbackConflictException($"Rollback bloccato: '{nome}' contiene un contenuto non riconducibile alla transazione.");
        }

        private void RollbackLegacyEntryConservatively(WorkflowTransactionEntry entry)
        {
            // Manifest v0: per i record visibility-managed FinalSha256 era già scritto e consente ownership
            // forte. Per master/side-effect storici non esiste invece un marker post-write: in caso ambiguo
            // preferiamo RecoveryRequired a qualunque cancellazione/ripristino potenzialmente distruttivo.
            if (!string.IsNullOrWhiteSpace(entry.FinalSha256))
            {
                if (!File.Exists(entry.Path))
                    throw new WorkflowRollbackConflictException($"Recovery legacy ambigua: '{Path.GetFileName(entry.Path)}' è assente.");
                if (!string.Equals(HashCurrent(entry.Path), entry.FinalSha256, StringComparison.OrdinalIgnoreCase))
                    throw new WorkflowRollbackConflictException($"Recovery legacy bloccata: '{Path.GetFileName(entry.Path)}' non contiene più l'output della transazione.");
                if (entry.Existed) RestoreBeforeImage(entry);
                else File.Delete(entry.Path);
                return;
            }

            if (entry.Existed)
            {
                if (!File.Exists(entry.Path))
                    throw new WorkflowRollbackConflictException($"Recovery legacy ambigua: '{Path.GetFileName(entry.Path)}' è stato eliminato dopo Capture.");
                if (!string.IsNullOrWhiteSpace(entry.BeforeSha256) &&
                    string.Equals(HashCurrent(entry.Path), entry.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                    return; // nessuna mutazione visibile: before-image è già al suo posto.
                throw new WorkflowRollbackConflictException($"Recovery legacy ambigua per '{Path.GetFileName(entry.Path)}': nessun marker di ownership post-write.");
            }

            if (File.Exists(entry.Path))
                throw new WorkflowRollbackConflictException($"Recovery legacy ambigua: '{Path.GetFileName(entry.Path)}' è comparso dopo una Capture che lo vedeva assente.");
        }

        private void RestoreBeforeImage(WorkflowTransactionEntry entry)
        {
            var backup = Path.Combine(_transactionDirectory, entry.BackupFile);
            if (!File.Exists(backup))
                throw new FileNotFoundException("Before-image della transazione non disponibile.", backup);
            if (!string.IsNullOrWhiteSpace(entry.BeforeSha256))
            {
                var backupHash = WorkflowTransactionVisibilityService.Hash(File.ReadAllBytes(backup));
                if (!string.Equals(backupHash, entry.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Before-image corrotta per '{Path.GetFileName(entry.Path)}'.");
            }
            RestoreDurable(backup, entry.Path);
        }

        private static string HashCurrent(string path) =>
            WorkflowTransactionVisibilityService.Hash(File.ReadAllBytes(path));

        private void AbortPrepared()
        {
            if (_finished) return;
            if (Manifest.Entries.Count != 0 || Manifest.State != WorkflowTransactionState.Prepared) return;

            try { CloseSharedMarker(); }
            catch (Exception ex) { CrashLogService.Registra($"Ritiro marker transazione preparata {Manifest.Id:N}", ex); }
            DeleteDirectoryBestEffort(_transactionDirectory);
            _finished = true;
        }

        private bool IsTransactionTechnicalPath(string fullPath)
        {
            var shared = Path.Combine(_paths.Root, "_ditm", "transactions");
            var normalizedShared = Path.GetFullPath(shared).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(normalizedShared, PathComparison);
        }

        private void PersistManifest()
        {
            InternalIoDepth.Value++;
            try { WriteObjectDurable(_manifestPath, Manifest); }
            finally { InternalIoDepth.Value--; }
            AggiornaMarkerProveSeCambiate();
            RinnovaMarkerSeNecessario();
        }

        /// <summary>
        /// Il marker condiviso deve sempre contenere la prova di cosa la transazione ha toccato PRIMA che lo faccia: è ciò che permette
        /// a un altro PC di chiudere una transazione abbandonata senza il proprietario. Best-effort: se la scrittura fallisce il marker
        /// resta valido ma meno informativo, e il lettore ricade sul comportamento conservativo.
        /// </summary>
        private void AggiornaMarkerProveSeCambiate()
        {
            if (_finished || _ultimoBattitoUtc == null) return;
            if (string.Equals(_markerProofSignature, MarkerProofSignature(), StringComparison.Ordinal)) return;
            try { WriteSharedMarker(); }
            catch (Exception ex) { CrashLogService.Registra($"Aggiornamento prove marker transazione {Manifest.Id:N}", ex); }
        }

        /// <summary>
        /// Scrive il marker condiviso. <paramref name="crea"/> è true SOLO per la pubblicazione iniziale (primo Capture). Battiti e aggiornamenti
        /// riscrivono il marker solo se il file esiste ancora ed è il nostro (review fix #2): un marker cancellato da un altro PC (ripristino D4,
        /// chiusura di un marker scaduto) non viene mai ricreato da un battito in ritardo, che farebbe sembrare ancora valido un salvataggio
        /// già chiuso. In quel caso la transazione dichiara il marker perso (<see cref="_markerLost"/>) e non è più committabile.
        /// Snapshot delle entry, firma delle prove e scrittura avvengono nella STESSA sezione critica che protegge Capture/Record*
        /// (review fix #4): il marker con N entry non può più sovrascrivere quello con N+1 dichiarandolo aggiornato.
        /// </summary>
        private void WriteSharedMarker(bool crea = false)
        {
            // Fix D3: la verifica di presenza (che puo' includere l'attesa di ~1 s per confermare un'assenza due volte) avviene FUORI da
            // _markerLock. Prima il Thread.Sleep teneva il lock e Capture/Record* (thread UI) restavano bloccati fino a 1 s mentre il timer di
            // battito confermava un'assenza. La semantica e' invariata (assenza confermata due volte, radice raggiungibile); tutte le decisioni
            // di stato (_markerClosed/_markerLost) sono riverificate DENTRO il lock subito prima di scrivere, quindi un battito in ritardo
            // non puo' ricreare un marker chiuso.
            if (_markerClosed || _markerLost) return;
            if (!crea)
            {
                var esitoMarker = VerificaMarkerCondiviso();
                if (esitoMarker == EsitoMarkerCondiviso.Perso) { DichiaraMarkerPerso(); return; }
                // Inconcludente: radice irraggiungibile o assenza non confermata. Nessun battito ora (mai ricreare il file), nessuna dichiarazione di perdita.
                if (esitoMarker == EsitoMarkerCondiviso.Inconcludente) return;
            }

            lock (_markerLock)
            {
                // Dopo la chiusura il marker non deve mai più essere (ri)scritto: un battito in ritardo che ricrea il file appena
                // cancellato produrrebbe esattamente il marker orfano dell'incidente del 2026-12-11.
                if (_markerClosed || _markerLost) return;

                var stato = Manifest.State;
                var marker = new WorkflowTransactionMarker
                {
                    Id = Manifest.Id,
                    DeviceId = Manifest.DeviceId,
                    StartedUtc = Manifest.StartedUtc,
                    Device = Environment.MachineName,
                    MachineName = Environment.MachineName,
                    OperatorName = SafeOperatorName(),
                    Description = Manifest.Description,
                    HeartbeatUtc = DateTime.UtcNow,
                    LeaseSeconds = (int)MarkerLease.TotalSeconds,
                    SchemaVersion = 2,
                    Phase = stato switch
                    {
                        WorkflowTransactionState.RolledBack => "RolledBack",
                        WorkflowTransactionState.Committed => "Committed",
                        _ => "Active"
                    },
                    Entries = BuildMarkerEntries()
                };
                var firma = MarkerProofSignature(stato);
                MarkerWriteTestHook?.Invoke();
                InternalIoDepth.Value++;
                try { WriteObjectDurable(_sharedMarkerPath, marker); }
                finally { InternalIoDepth.Value--; }
                _ultimoBattitoUtc = marker.HeartbeatUtc;
                _markerProofSignature = firma;
                if (!_battitoFermo && _heartbeatTimer == null)
                {
                    _heartbeatTimer = new Timer(_ => BattitoPeriodico(), null, MarkerHeartbeatInterval, MarkerHeartbeatInterval);
                    Interlocked.Increment(ref _timerBattitoAttivi);
                }
            }
        }

        private bool _markerLost;

        /// <summary>Il marker condiviso è stato cancellato/sostituito da un altro PC: ferma il battito, la transazione non è più committabile.</summary>
        public bool MarkerPerso => _markerLost;

        private void DichiaraMarkerPerso()
        {
            lock (_markerLock)
            {
                if (_markerLost) return;
                _markerLost = true;
                _battitoFermo = true;
                DisponiTimerBattito();
            }
            CrashLogService.Registra($"Marker transazione {Manifest.Id:N} non più presente: battito fermato, commit non più possibile",
                new IOException("Marker condiviso cancellato o sostituito da un altro PC."));
        }

        /// <summary>
        /// Vero se il marker condiviso esiste ed è il nostro. Un marker presente ma temporaneamente illeggibile (contesa del client di
        /// sincronizzazione) NON è una cancellazione: conta come presente. Solo assenza o Id diverso significano "perso".
        /// </summary>
        private enum EsitoMarkerCondiviso { Nostro, Perso, Inconcludente }

        /// <summary>Attesa fra le due verifiche di assenza del marker (default ~1 s). Sostituibile nei test.</summary>
        internal static TimeSpan AttesaConfermaAssenzaMarker { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Il marker e' PERSO solo se la radice condivisa e' raggiungibile (Directory.Exists) E la sua assenza (o Id diverso) e' confermata
        /// due volte a ~1 s di distanza. Radice non raggiungibile (disconnessione SMB breve, share che torna) = inconcludente: non si annulla nulla.
        /// </summary>
        private EsitoMarkerCondiviso VerificaMarkerCondiviso()
        {
            var primo = LeggiMarkerCondivisoUnaVolta();
            if (primo != EsitoMarkerCondiviso.Perso) return primo;
            if (!RadiceRaggiungibile()) return EsitoMarkerCondiviso.Inconcludente;
            Thread.Sleep(AttesaConfermaAssenzaMarker);
            if (!RadiceRaggiungibile()) return EsitoMarkerCondiviso.Inconcludente;
            var secondo = LeggiMarkerCondivisoUnaVolta();
            return secondo == EsitoMarkerCondiviso.Perso && RadiceRaggiungibile() ? EsitoMarkerCondiviso.Perso
                : secondo == EsitoMarkerCondiviso.Nostro ? EsitoMarkerCondiviso.Nostro : EsitoMarkerCondiviso.Inconcludente;
        }

        private bool RadiceRaggiungibile()
        {
            try { return Directory.Exists(_paths.Root); }
            catch { return false; }
        }

        /// <summary>Una lettura del marker. Un marker presente ma temporaneamente illeggibile (contesa del client di sincronizzazione) NON e' una cancellazione.</summary>
        private EsitoMarkerCondiviso LeggiMarkerCondivisoUnaVolta()
        {
            try
            {
                if (!File.Exists(_sharedMarkerPath)) return EsitoMarkerCondiviso.Perso;
                var m = JsonSerializer.Deserialize<WorkflowTransactionMarker>(JsonIo.ReadAllBytesShared(_sharedMarkerPath), JsonIo.Options);
                return m == null || m.Id == Manifest.Id ? EsitoMarkerCondiviso.Nostro : EsitoMarkerCondiviso.Perso;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return EsitoMarkerCondiviso.Perso; }
            catch { return File.Exists(_sharedMarkerPath) ? EsitoMarkerCondiviso.Nostro : EsitoMarkerCondiviso.Perso; }
        }

        private readonly object _markerLock = new();
        private bool _markerClosed;
        private Timer? _heartbeatTimer;

        /// <summary>Battito indipendente dalle mutazioni: un proprietario vivo ma lento non deve mai sembrare morto agli altri PC.</summary>
        internal void BattitoPeriodico()
        {
            try
            {
                if (_finished || _markerClosed || _markerLost || _battitoFermo) return;
                WriteSharedMarker();
            }
            catch (Exception ex) { CrashLogService.Registra($"Battito periodico marker {Manifest.Id:N}", ex); }
        }

        /// <summary>Ferma i battiti senza rimuovere il marker (rollback incompleto): il marker scade e la recovery può riprendere.</summary>
        private void FermaBattito()
        {
            lock (_markerLock)
            {
                _battitoFermo = true;
                DisponiTimerBattito();
            }
        }

        private void DisponiTimerBattito()
        {
            lock (_markerLock)
            {
                if (_heartbeatTimer == null) return;
                _heartbeatTimer.Dispose();
                _heartbeatTimer = null;
                Interlocked.Decrement(ref _timerBattitoAttivi);
            }
        }

        private bool _battitoFermo;

        /// <summary>Chiude il marker in modo definitivo e atomico rispetto al battito: dopo questa chiamata il file non può ricomparire.</summary>
        private void CloseSharedMarker()
        {
            lock (_markerLock)
            {
                _markerClosed = true;
                DisponiTimerBattito();
                DeleteTechnicalFile(_sharedMarkerPath);
            }
        }

        private string? _markerProofSignature;
        private bool _markerPubblicato;

        private static string? SafeOperatorName()
        {
            try { var n = OperatorNameProvider?.Invoke(); return string.IsNullOrWhiteSpace(n) ? null : n; }
            catch { return null; }
        }

        private List<WorkflowTransactionMarkerEntry> BuildMarkerEntries()
        {
            var list = new List<WorkflowTransactionMarkerEntry>(Manifest.Entries.Count);
            foreach (var e in Manifest.Entries)
            {
                string rel;
                try { rel = WorkflowTransactionVisibilityService.NormalizeRelativePath(_paths.Root, e.Path); }
                catch { rel = e.Path; }
                var image = BeforeImageForMarker(e);
                list.Add(new WorkflowTransactionMarkerEntry
                {
                    RelativePath = rel,
                    Existed = e.Existed,
                    BeforeSha256 = e.BeforeSha256,
                    ExpectedSha256 = e.FinalSha256 ?? e.IntendedSha256,
                    ExpectedAbsent = e.PhysicallyDeleted || e.IntendedDelete,
                    BeforeImageBase64 = image,
                    // File oltre i limiti di dimensione: nessun ripristino automatico possibile da un altro PC (serve il Master).
                    BeforeImageOmitted = e.Existed && image == null ? true : null
                });
            }
            return list;
        }

        /// <summary>
        /// Before-image (base64) del file, pubblicata NEL marker condiviso insieme all'hash: un altro PC, se il proprietario non torna, può
        /// ripristinare lo stato precedente solo dopo aver provato per hash che nessuno ha toccato i file (vedi ForeignTransactionResolver).
        /// Limiti per file e totali: oltre, l'immagine non viene pubblicata e per quel file vale il comportamento di sempre (quarantena senza
        /// ripristino). Additivo: i marker schema 2 senza il campo restano validi. L'integrità è verificata sull'hash prima del ripristino.
        /// </summary>
        /// <summary>Lettura del file di backup per la before-image del marker. Sostituibile nei test per simulare un errore transitorio di I/O.</summary>
        internal static Func<string, byte[]> LeggiBackupPerMarker { get; set; } = File.ReadAllBytes;

        private string? BeforeImageForMarker(WorkflowTransactionEntry e)
        {
            if (!e.Existed || string.IsNullOrWhiteSpace(e.BeforeSha256) || string.IsNullOrWhiteSpace(e.BackupFile)) return null;
            if (_beforeImagesMarker.TryGetValue(e.BackupFile, out var cached)) return cached;
            string? base64 = null;
            try
            {
                var backup = Path.Combine(_transactionDirectory, e.BackupFile);
                var info = new FileInfo(backup);
                if (info.Exists && info.Length <= MaxBeforeImageBytes && _beforeImagesMarkerBytes + info.Length <= MaxBeforeImagesTotalBytes)
                {
                    var bytes = LeggiBackupPerMarker(backup);
                    if (string.Equals(WorkflowTransactionVisibilityService.Hash(bytes), e.BeforeSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        base64 = Convert.ToBase64String(bytes);
                        _beforeImagesMarkerBytes += bytes.Length;
                    }
                }
            }
            catch (Exception ex)
            {
                // Errore transitorio (file bloccato, I/O): NON si memorizza null, altrimenti BeforeImageOmitted varrebbe per tutta la
                // transazione. Si ritenta al prossimo aggiornamento del marker.
                CrashLogService.Registra($"Before-image per marker condiviso {Manifest.Id:N}", ex);
                return null;
            }
            _beforeImagesMarker[e.BackupFile] = base64;
            return base64;
        }

        private string MarkerProofSignature() => MarkerProofSignature(Manifest.State);

        private string MarkerProofSignature(WorkflowTransactionState stato)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append((int)stato).Append('|');
            foreach (var e in Manifest.Entries)
                sb.Append(e.Path).Append(':').Append(e.BeforeSha256).Append(':').Append(e.FinalSha256 ?? e.IntendedSha256)
                  .Append(':').Append(e.PhysicallyDeleted || e.IntendedDelete).Append(';');
            return sb.ToString();
        }

        /// <summary>
        /// Battito del lease (review P2.4): il marker condiviso riporta l'ultimo segno di vita del proprietario, così un altro PC
        /// distingue una transazione viva da una abbandonata. Al massimo un battito ogni <see cref="MarkerHeartbeatInterval"/>.
        /// Best-effort: un battito mancato non altera i dati e, al peggio, rende il marker scaduto: il lettore verifica il ledger.
        /// </summary>
        private void RinnovaMarkerSeNecessario()
        {
            if (_finished || _ultimoBattitoUtc is not DateTime ultimo) return;
            if (DateTime.UtcNow - ultimo < MarkerHeartbeatInterval) return;
            try { WriteSharedMarker(); }
            catch (Exception ex) { CrashLogService.Registra($"Battito marker transazione {Manifest.Id:N}", ex); }
        }
    }

    private static WorkflowTransactionManifest? ReadManifest(string path)
    {
        try
        {
            var bytes = JsonIo.ReadAllBytesShared(path);   // vede anche un file che il proprietario tiene aperto
            return JsonSerializer.Deserialize<WorkflowTransactionManifest>(bytes, JsonIo.Options);
        }
        catch { return null; }
    }

    private static void WriteObjectDurable<T>(string path, T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonIo.Options);
        WriteBytesDurable(path, bytes);
    }

    private static void WriteBytesDurable(string path, ReadOnlySpan<byte> bytes)
    {
        var dir = Path.GetDirectoryName(path)!;
        WorkspaceRootGuard.CreateDirectoryUnderRoot(dir);   // marker/ripristini sulla radice condivisa non la ricreano mai
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                       FileOptions.WriteThrough | FileOptions.SequentialScan))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            // Windows rifiuta la sostituzione finché un altro programma (antivirus, seconda finestra dell'app) legge la destinazione:
            // dura pochi millisecondi, quindi si riprova per al massimo 200 ms prima di dichiarare fallito il salvataggio.
            for (var tentativo = 1; ; tentativo++)
            {
                try { File.Move(temp, path, overwrite: true); break; }
                catch (Exception ex) when (tentativo <= 8 && (ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33)))
                { Thread.Sleep(25); }
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static void CopyDurable(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
            FileOptions.WriteThrough | FileOptions.SequentialScan);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }

    private static void RestoreDurable(string backup, string target)
    {
        var bytes = File.ReadAllBytes(backup);
        WriteBytesDurable(target, bytes);
    }

    private static void DeleteTechnicalFile(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private static void DeleteDirectoryBestEffort(string path)
    {
        if (!Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) { CrashLogService.Registra($"Pulizia directory transazione {path}", ex); }
    }

    private static string TransactionsBaseDirectory() =>
        Path.Combine(WorkspaceLocalPaths.LocalApplicationDataRoot, "TestLoom", "workflow-transactions");

    /// <summary>Cartella delle transazioni locali di questo workspace, sotto la chiave corrente (stessa di LocalTestIndexStore).</summary>
    internal static string WorkspaceDirectory(string root) =>
        Path.Combine(TransactionsBaseDirectory(), WorkspaceLocalPaths.ComputeWorkspaceKey(root));

    internal static bool HasPublishedTransaction(string root, Guid id) =>
        TransactionDirectoriesForRecovery(root).Any(dir =>
            Path.GetFileName(dir).Equals($"tx-{id:N}", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Verifies and optionally removes an unpublished prepare directory. No workflow write can start until
    /// its empty Prepared manifest has been atomically moved into the tx-* recovery namespace.
    /// </summary>
    internal static bool CleanupUnpublishedPreparation(DataPaths paths, Guid id, string deviceId, bool delete)
    {
        if (HasPublishedTransaction(paths.Root, id))
            throw new InvalidDataException("La transazione ha già una directory di recovery pubblicata.");

        var preparationDir = Path.Combine(WorkspaceDirectory(paths.Root), $"prepare-{id:N}");
        if (!Directory.Exists(preparationDir)) return false;

        var entries = Directory.EnumerateFileSystemEntries(preparationDir).ToList();
        if (entries.Count != 1 || Directory.Exists(entries[0]) ||
            !Path.GetFileName(entries[0]).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("La directory di preparazione contiene dati inattesi; recovery bloccata.");

        var manifest = ReadManifest(entries[0]);
        if (manifest == null || manifest.Id != id || manifest.State != WorkflowTransactionState.Prepared ||
            manifest.Entries.Count != 0 || !SameRoot(manifest.WorkspaceRoot, paths.Root) ||
            !manifest.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("La directory di preparazione non contiene un manifest Prepared vuoto e coerente.");

        if (delete) Directory.Delete(preparationDir, recursive: true);
        return true;
    }

    /// <summary>
    /// Directory tx-* da recuperare per questo workspace: quelle sotto la chiave corrente e, se esiste, la cartella della chiave
    /// grezza precedente alla 6.7.1 (vedi <see cref="WorkspaceLocalPaths.CartellaLegacyDaLeggere"/>). Una transazione interrotta
    /// scritta sotto la vecchia chiave NON viene ignorata: viene letta e recuperata nel posto in cui si trova (nessuno spostamento).
    /// </summary>
    internal static IReadOnlyList<string> TransactionDirectoriesForRecovery(string root)
    {
        var result = new List<string>();
        var current = WorkspaceDirectory(root);
        if (Directory.Exists(current))
            result.AddRange(Directory.EnumerateDirectories(current, "tx-*", SearchOption.TopDirectoryOnly));
        var legacy = WorkspaceLocalPaths.CartellaLegacyDaLeggere(TransactionsBaseDirectory(), root);
        if (legacy != null && Directory.Exists(legacy))
            result.AddRange(Directory.EnumerateDirectories(legacy, "tx-*", SearchOption.TopDirectoryOnly));
        return result;
    }

    private static string SharedMarkerPath(string root, Guid id) =>
        Path.Combine(root, "_ditm", "transactions", $"{id:N}.pending.json");

    private static string NormalizeRoot(string root)
    {
        var full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }

    private static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path);
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }

    private static bool SameRoot(string a, string b) => string.Equals(NormalizeRoot(a), NormalizeRoot(b), PathComparison);
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}

/// <summary>
/// Transazione workflow il cui esito di commit non è ancora verificabile (ricevuta nel ledger non leggibile). Non è un
/// fallimento definitivo: la transazione resta pendente, nessun file viene ripristinato e le scritture restano bloccate
/// finché un nuovo tentativo di recupero non la risolve.
/// </summary>
public sealed class WorkflowVerificaPendenteException : IOException
{
    public WorkflowVerificaPendenteException(string? dettaglio)
        : base(string.Format(LocalizationService.Instance.Traduci("TxVerificaPendenteFmt"), dettaglio ?? LocalizationService.Instance.Traduci("TxLedgerIllegibile")))
    {
    }
}

public enum WorkflowTransactionState
{
    Prepared,
    Applying,
    RollingBack,
    RecoveryRequired,
    RolledBack,
    Committed
}

public sealed class WorkflowTransactionManifest
{
    public Guid Id { get; set; }
    public string DeviceId { get; set; } = "";
    public string WorkspaceRoot { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public WorkflowTransactionState State { get; set; }
    public int MutationTrackingVersion { get; set; }
    public List<WorkflowTransactionEntry> Entries { get; set; } = new();
}

/// <summary>Il file è stato modificato da un'altra postazione dopo la nostra write: il rollback non deve sovrascrivere il lavoro altrui.</summary>
public sealed class WorkflowRollbackConflictException(string message) : IOException(message);

public sealed class WorkflowTransactionEntry
{
    public string Path { get; set; } = "";
    public bool Existed { get; set; }
    public string BackupFile { get; set; } = "";
    public string? BeforeSha256 { get; set; }
    public string? FinalSha256 { get; set; }
    public bool LogicallyDeleted { get; set; }
    public bool MutationCompleted { get; set; }
    public bool PhysicallyDeleted { get; set; }

    /// <summary>Hash del contenuto che lo spostamento in corso deve produrre, registrato prima di File.Move (review P1.9). Null senza intenzione.</summary>
    public string? IntendedSha256 { get; set; }

    /// <summary>Intenzione di eliminazione fisica registrata prima di File.Delete (review P1.9).</summary>
    public bool IntendedDelete { get; set; }

    /// <summary>Lunghezza del file subito dopo la scrittura della transazione (solo memoria): il pre-commit rifa l'hash solo se lunghezza o mtime differiscono.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long? FinalLength { get; set; }

    /// <summary>Ultima modifica (UTC ticks) subito dopo la scrittura della transazione (solo memoria).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long? FinalWriteTicks { get; set; }
}

public sealed class WorkflowTransactionMarker
{
    public Guid Id { get; set; }
    public string DeviceId { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public string Device { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>Operatore che ha avviato il salvataggio (additivo, schema v2; assente nei marker precedenti).</summary>
    public string? OperatorName { get; set; }

    /// <summary>Nome del PC che ha avviato il salvataggio (additivo; come Device, esplicito).</summary>
    public string? MachineName { get; set; }

    /// <summary>Ultimo segno di vita del proprietario (review P2.4). Assente nei marker delle versioni precedenti, che restano bloccanti.</summary>
    public DateTime? HeartbeatUtc { get; set; }

    /// <summary>Durata del lease a partire da <see cref="HeartbeatUtc"/>, in secondi. Assente nei marker delle versioni precedenti.</summary>
    public int? LeaseSeconds { get; set; }

    /// <summary>
    /// 0/assente = marker legacy (nessuna prova sugli esiti). 2 = il marker riporta fase ed entry con gli hash prima/dopo, così
    /// QUALUNQUE PC può dimostrare se la transazione ha mutato lo stato condiviso senza dipendere dalle before-image locali del proprietario.
    /// </summary>
    public int SchemaVersion { get; set; }

    /// <summary>Active, RolledBack o Committed. Un marker residuo in RolledBack/Committed è solo la cancellazione non ancora sincronizzata.</summary>
    public string? Phase { get; set; }

    /// <summary>Elenco dei file toccati con hash prima/atteso. Solo per <see cref="SchemaVersion"/> &gt;= 2.</summary>
    public List<WorkflowTransactionMarkerEntry>? Entries { get; set; }
}

public sealed class WorkflowTransactionMarkerEntry
{
    /// <summary>Percorso relativo alla radice dati (separatore normalizzato).</summary>
    public string RelativePath { get; set; } = "";
    public bool Existed { get; set; }
    public string? BeforeSha256 { get; set; }

    /// <summary>Hash finale confermato oppure, in mancanza, hash dell'intenzione di scrittura.</summary>
    public string? ExpectedSha256 { get; set; }

    /// <summary>True se la mutazione prevista è la cancellazione fisica del file.</summary>
    public bool ExpectedAbsent { get; set; }

    /// <summary>
    /// Before-image del file in base64 (additivo, opzionale: assente nei marker precedenti e per file oltre il limite di dimensione).
    /// Permette a un altro PC di ripristinare lo stato precedente per hash-precondizione se il proprietario non torna.
    /// </summary>
    public string? BeforeImageBase64 { get; set; }

    /// <summary>
    /// True se il file esisteva ma la before-image NON è stata pubblicata (oltre i limiti di dimensione): in caso di stato misto un altro PC non
    /// può ripristinarlo e serve un operatore Master. Additivo; assente (null) quando la before-image è presente o il file non esisteva.
    /// </summary>
    public bool? BeforeImageOmitted { get; set; }
}
