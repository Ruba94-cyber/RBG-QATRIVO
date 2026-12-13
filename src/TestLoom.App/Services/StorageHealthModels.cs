namespace TestLoom.App.Services;

/// <summary>Un marker di transazione workflow osservato in _ditm/transactions (sola lettura).</summary>
public sealed record TransactionMarkerInfo(
    Guid Id,
    string Device,
    string Description,
    DateTime StartedUtc,
    DateTime? HeartbeatUtc,
    bool Expired,
    bool Readable,
    string Verdict,
    bool Own = false,
    string Operator = "",
    string Machine = "");

/// <summary>Una riga del registro operativo della diagnostica (in memoria, ultime N voci).</summary>
public sealed record HealthLogEntry(DateTime Utc, string Kind, string Message);

/// <summary>Fotografia immutabile dello stato di salute dello storage. Prodotta in background, letta dalla UI senza I/O.</summary>
public sealed record StorageHealthSnapshot
{
    public DateTime CheckedUtc { get; init; }
    public TimeSpan Duration { get; init; }
    public string Trigger { get; init; } = "";
    public bool Light { get; init; }
    public string Root { get; init; } = "";

    public SharedRootCondition RootCondition { get; init; } = SharedRootCondition.Ok;
    public string RootDetail { get; init; } = "";
    /// <summary>Radice vuota e mai verificata come piena su questo PC: puo' essere una vera nuova installazione.</summary>
    public bool RootLooksNew { get; init; }

    public IReadOnlyList<TransactionMarkerInfo> Markers { get; init; } = Array.Empty<TransactionMarkerInfo>();
    public int TransactionsInRecovery { get; init; }
    public int TransactionsInProgressElsewhere { get; init; }
    public bool MarkersConsistent { get; init; } = true;
    public string MarkersMessage { get; init; } = "";
    public int QuarantinedTransactions { get; init; }
    public int ResolvedThisRun { get; init; }

    public bool LedgerVisible { get; init; } = true;
    public bool JournalTailDamaged { get; init; }
    public string JournalTailDetail { get; init; } = "";

    public bool OneDriveManaged { get; init; }
    public bool OneDriveGateActive { get; init; }
    public string OneDriveGateReason { get; init; } = "";
    public int PendingUploads { get; init; }
    public bool PendingUploadsKnown { get; init; }
    /// <summary>Nomi (relativi alla cartella dati, al massimo 5) dei file annotati come da caricare su OneDrive.</summary>
    public IReadOnlyList<string> PendingUploadFiles { get; init; } = Array.Empty<string>();
    public bool ControlFilesHydrated { get; init; } = true;
    public int PendingLocalDrafts { get; init; }
    /// <summary>Bozze locali recenti (ultimi giorni). Solo queste fanno parlare di "salvataggio rimasto a meta'" o tengono lo stato in "sync in sospeso":
    /// le bozze vecchie restano consultabili ma non sono piu' un'emergenza. Null = non misurato (si usa il totale).</summary>
    public int? RecentLocalDrafts { get; init; }
    public DateTime? OldestLocalDraftUtc { get; init; }
    public DateTime? NewestLocalDraftUtc { get; init; }
    public int ActiveLocalDrafts => RecentLocalDrafts ?? PendingLocalDrafts;

    public StatoCatalogoOperatori CatalogState { get; init; } = StatoCatalogoOperatori.Completo;
    public string CatalogDetail { get; init; } = "";

    public bool VersionCompatible { get; init; } = true;
    public string VersionDetail { get; init; } = "";
    public long? LocalFreeBytes { get; init; }
    public long? RootFreeBytes { get; init; }

    public DateTime? LastVerifiedReadUtc { get; init; }
    public DateTime? LastSaveUtc { get; init; }
    public DateTime? LastBackupUtc { get; init; }
    public DateTime? RecentIoErrorUtc { get; init; }
    public bool RecentIoError { get; init; }

    /// <summary>Salvataggi interrotti da ALTRI PC (in attesa di risoluzione o risolti): avviso non bloccante.</summary>
    public IReadOnlyList<AbandonedNotice> Abandoned { get; init; } = Array.Empty<AbandonedNotice>();
    /// <summary>Note non lette su un salvataggio di QUESTO PC interrotto e gia' gestito/da gestire.</summary>
    public IReadOnlyList<IncidentNotice> IncidentNotices { get; init; } = Array.Empty<IncidentNotice>();
    /// <summary>tx-*/prepare-* locali rimasti su disco.</summary>
    public int LocalTransactionLeftovers { get; init; }
    /// <summary>Vero se va mostrato il banner con i passi per chi ha causato l'interruzione.</summary>
    public bool NeedsIncidentGuide => IncidentNotices.Count > 0 || LocalTransactionLeftovers > 0 || ActiveLocalDrafts > 0;

    /// <summary>Modifiche in coda locale con replay ripetutamente fallito in modo transitorio (oltre la soglia): non rifiutate, ma richiedono attenzione.</summary>
    public int PendingChangesNeedAttention { get; init; }

    public IReadOnlyList<string> ConflictEntities { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public OperationalStateResult State { get; init; } =
        new(OperationalState.Recovering, OperationalReason.NotChecked, Array.Empty<string>(), SyncEvidence.NotApplicable);

    /// <summary>Snapshot iniziale: nessuna verifica ancora completata.</summary>
    public static StorageHealthSnapshot Unchecked { get; } = new() { Trigger = "none" };
}

/// <summary>Anteprima di sola lettura di cio' che la riconciliazione automatica farebbe.</summary>
public sealed record RepairPreviewItem(Guid MarkerId, string Device, string Description, bool WouldQuarantine, string Explanation);

/// <summary>Esito dell'azione Master "accetta nuova baseline" (<see cref="StorageHealthService.AcceptNewBaselineAsync"/>).</summary>
public sealed record BaselineResult(bool Accepted, IReadOnlyList<string> RemovedKeys, string Message);

/// <summary>Esito dell'azione guidata "ripristina transazione abbandonata" (<see cref="Message"/> localizzato).</summary>
/// <remarks><see cref="NeedsConfirmation"/>: marker fermo da meno di 10 minuti, nulla toccato; <see cref="Message"/> riporta eta', operatore e PC.</remarks>
public sealed record AbandonedRestoreResult(bool Restored, string Message, IReadOnlyList<string> Files)
{
    public bool NeedsConfirmation { get; init; }
}

/// <summary>Transazione abbandonata (lease scaduto) elencata per l'azione guidata del Master.</summary>
public sealed record AbandonedTransactionInfo(Guid Id, string Device, string Operator, string Description, DateTime StartedUtc, DateTime? LastHeartbeatUtc,
    string Verdict, string Stato);

public sealed record ReconcileResult(int MarkersBefore, int MarkersAfter, int Quarantined, string Summary);

/// <summary>Sorgente dei dati vivi forniti dall'applicazione (nessun I/O richiesto ai delegati: sono letture di campi in memoria).</summary>
public sealed record StorageHealthSource(
    string Root,
    Func<IReadOnlyList<string>>? ConflictEntities = null,
    Func<DateTime?>? LastBackupUtc = null,
    Func<int>? PendingChangesNeedingAttention = null);

public sealed record StorageHealthOptions
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan CheckTimeout { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>Intervallo minimo tra due verifiche "leggere" richieste prima di operazioni critiche.</summary>
    public TimeSpan CriticalDebounce { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan CatalogRefresh { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan IoErrorMemory { get; init; } = TimeSpan.FromSeconds(60);
    public long DiskCriticalBytes { get; init; } = 50L * 1024 * 1024;
    public long DiskWarnBytes { get; init; } = 500L * 1024 * 1024;
    public string? LocalBaseDirectory { get; init; }
    /// <summary>Cicli consecutivi con la stessa coda di journal danneggiata prima di segnalarla (evita falsi allarmi per consegne OneDrive in corso).</summary>
    public int JournalDamageConfirmations { get; init; } = 2;
    /// <summary>Controlli consecutivi (a distanza di <see cref="MissingKeySpacing"/>) in cui un file chiave gia' visto deve risultare assente
    /// prima di dichiarare la cartella "non verificabile" (Critical, lavoro locale sospeso). Evita il blocco per una sostituzione
    /// transitoria del file da parte del client di sincronizzazione.</summary>
    public int MissingKeyConfirmations { get; init; } = 3;
    /// <summary>Distanza minima fra due conferme di assenza (i controlli periodici sono ogni 30 s).</summary>
    public TimeSpan MissingKeySpacing { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Attesa fra la prima prova negativa e la seconda, nello stesso controllo, per una chiave gia' vista.</summary>
    public TimeSpan MissingKeyRecheckDelay { get; init; } = TimeSpan.FromMilliseconds(150);
}
