namespace TestLoom.App.Services;

/// <summary>Stato operativo unico mostrato all'utente (chip di stato). Uno solo alla volta.</summary>
public enum OperationalState
{
    /// <summary>Tutto leggibile e scrivibile, nessuna modifica locale in attesa.</summary>
    Online,
    /// <summary>Modifiche locali persistite, in attesa di riconciliazione/caricamento.</summary>
    SyncPending,
    /// <summary>Cartella condivisa non raggiungibile: il lavoro locale resta consentito, nulla viene scritto sul condiviso.</summary>
    OfflineWorking,
    /// <summary>TestLoom sta ripristinando/riverificando da solo (transazione abbandonata, catalogo incompleto, errore I/O recente...).</summary>
    Recovering,
    /// <summary>Conflitto su entita' specifiche: solo quelle sono interessate.</summary>
    ConflictDetected,
    /// <summary>Non si puo' operare in sicurezza (cartella non verificabile, versione incompatibile, disco esaurito).</summary>
    Critical
}

/// <summary>Condizione della radice condivisa dopo il confronto con lo stato atteso locale.</summary>
public enum SharedRootCondition
{
    Ok,
    /// <summary>Assente, rinominata, spostata o non leggibile: nessun dato condiviso e' verificabile adesso.</summary>
    Unreachable,
    /// <summary>La sonda non ha risposto nel tetto di tempo (rete lenta): incerto, non una perdita.</summary>
    Slow,
    /// <summary>Raggiungibile ma con meno contenuto di quanto era stato verificato (vuota, chiavi mancanti, identita' diversa):
    /// MAI trattata come nuova installazione.</summary>
    NotVerifiable
}

/// <summary>Motivo strutturato dello stato (la UI lo traduce); evita di far dipendere i test dal testo.</summary>
public enum OperationalReason
{
    None,
    NotChecked,
    RootNotVerifiable,
    VersionIncompatible,
    DiskCritical,
    RootUnreachable,
    RootSlow,
    CatalogIncomplete,
    TransactionRecovering,
    JournalTailDamaged,
    RecentIoError,
    OneDriveGate,
    Conflicts,
    PendingUploads,
    PendingLocalDrafts
}

/// <summary>Evidenza di sincronizzazione OneDrive: "Verified" solo con prove affidabili.</summary>
public enum SyncEvidence
{
    /// <summary>Cartella non gestita da OneDrive (rete/locale): il concetto non si applica.</summary>
    NotApplicable,
    /// <summary>Nessun upload pendente, file di controllo idratati e lettura verificata recente.</summary>
    Verified,
    /// <summary>"sincronizzazione non verificata": manca almeno una prova.</summary>
    NotVerified
}

/// <summary>Ingressi puri del valutatore: nessun I/O. I default descrivono un workspace sano.</summary>
public sealed record OperationalInputs
{
    public bool Checked { get; init; } = true;
    public SharedRootCondition Root { get; init; } = SharedRootCondition.Ok;
    public bool VersionIncompatible { get; init; }
    public bool LocalDiskCritical { get; init; }
    public bool RootDiskCritical { get; init; }
    /// <summary>Marker scaduti/illeggibili non ancora risolti (TestLoom li sta rivalutando).</summary>
    public int TransactionsInRecovery { get; init; }
    /// <summary>Marker di altri PC con lease valido: normale salvataggio in corso, non cambia lo stato.</summary>
    public int TransactionsInProgressElsewhere { get; init; }
    public bool CatalogIncomplete { get; init; }
    public bool JournalTailDamaged { get; init; }
    public bool RecentIoError { get; init; }
    public bool OneDriveGateActive { get; init; }
    public IReadOnlyList<string> ConflictEntities { get; init; } = Array.Empty<string>();
    public int PendingUploads { get; init; }
    public bool PendingUploadsKnown { get; init; }
    public int PendingLocalDrafts { get; init; }
    public bool OneDriveManaged { get; init; }
    public bool ControlFilesHydrated { get; init; } = true;
    public DateTime? LastVerifiedReadUtc { get; init; }
    public DateTime NowUtc { get; init; } = DateTime.UtcNow;
}

public sealed record OperationalStateResult(
    OperationalState State,
    OperationalReason Reason,
    IReadOnlyList<string> AffectedEntities,
    SyncEvidence Sync)
{
    /// <summary>Vero se questo PC puo' continuare a lavorare (anche solo in locale).</summary>
    public bool LocalWorkAllowed => State != OperationalState.Critical;
}

/// <summary>
/// Funzione pura: ingressi -> uno stato operativo. Ordine di precedenza (la prima regola che scatta vince):
/// 1 non ancora verificato = Recovering; 2 radice non verificabile / versione incompatibile / disco esaurito = Critical;
/// 3 radice irraggiungibile = OfflineWorking; 4 radice lenta, transazioni in recovery, catalogo incompleto, coda del journal
/// danneggiata, errore I/O recente, OneDrive non allineato = Recovering; 5 conflitti = ConflictDetected (con le entita');
/// 6 upload pendenti o bozze locali = SyncPending; altrimenti Online.
/// Non afferma MAI che OneDrive e' sincronizzato senza prove: vedi <see cref="Sync"/>.
/// </summary>
public static class OperationalStateEvaluator
{
    /// <summary>Una lettura verificata piu' vecchia di questo valore non e' evidenza di sincronizzazione (3 cicli da 30 s).</summary>
    public static readonly TimeSpan EtaMassimaLetturaVerificata = TimeSpan.FromSeconds(90);

    public static OperationalStateResult Evaluate(OperationalInputs i)
    {
        ArgumentNullException.ThrowIfNull(i);
        var sync = ValutaSync(i);
        var entita = i.ConflictEntities ?? Array.Empty<string>();

        OperationalStateResult R(OperationalState s, OperationalReason r, bool conEntita = false) =>
            new(s, r, conEntita ? entita : Array.Empty<string>(), sync);

        if (!i.Checked) return R(OperationalState.Recovering, OperationalReason.NotChecked);

        if (i.Root == SharedRootCondition.NotVerifiable) return R(OperationalState.Critical, OperationalReason.RootNotVerifiable);
        if (i.VersionIncompatible) return R(OperationalState.Critical, OperationalReason.VersionIncompatible);
        if (i.LocalDiskCritical || i.RootDiskCritical) return R(OperationalState.Critical, OperationalReason.DiskCritical);

        if (i.Root == SharedRootCondition.Unreachable) return R(OperationalState.OfflineWorking, OperationalReason.RootUnreachable, conEntita: true);

        if (i.Root == SharedRootCondition.Slow) return R(OperationalState.Recovering, OperationalReason.RootSlow);
        if (i.TransactionsInRecovery > 0) return R(OperationalState.Recovering, OperationalReason.TransactionRecovering);
        if (i.CatalogIncomplete) return R(OperationalState.Recovering, OperationalReason.CatalogIncomplete);
        if (i.JournalTailDamaged) return R(OperationalState.Recovering, OperationalReason.JournalTailDamaged);
        if (i.RecentIoError) return R(OperationalState.Recovering, OperationalReason.RecentIoError);
        if (i.OneDriveGateActive) return R(OperationalState.Recovering, OperationalReason.OneDriveGate);

        if (entita.Count > 0) return R(OperationalState.ConflictDetected, OperationalReason.Conflicts, conEntita: true);

        if (i.PendingUploads > 0) return R(OperationalState.SyncPending, OperationalReason.PendingUploads);
        if (i.PendingLocalDrafts > 0) return R(OperationalState.SyncPending, OperationalReason.PendingLocalDrafts);

        return R(OperationalState.Online, OperationalReason.None);
    }

    private static SyncEvidence ValutaSync(OperationalInputs i)
    {
        if (!i.OneDriveManaged) return SyncEvidence.NotApplicable;
        var lettura = i.LastVerifiedReadUtc is DateTime l && i.NowUtc - l <= EtaMassimaLetturaVerificata && l <= i.NowUtc + TimeSpan.FromMinutes(5);
        var verificato = i.Checked && i.Root == SharedRootCondition.Ok && i.PendingUploadsKnown && i.PendingUploads == 0 &&
                         i.PendingLocalDrafts == 0 && i.ControlFilesHydrated && lettura && i.TransactionsInRecovery == 0;
        return verificato ? SyncEvidence.Verified : SyncEvidence.NotVerified;
    }
}
