using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Raccoglie le mutation Phase D di più cataloghi all'interno di un'unica operazione logica
/// (es. Unisci/Rinomina/Dividi in <see cref="MasterUnioneService"/>) senza accodarle subito a
/// current.ndjson. Se la transazione dei record di dominio o un catalogo successivo fallisce,
/// Dispose() scarta tutto senza lasciare mutazioni Phase D permanenti; solo dopo tx.Commit()
/// <see cref="PubblicaBatchUnico"/> pubblica tutte le mutation in un'unica riga NDJSON atomica.
/// </summary>
internal sealed class PhaseDMasterDeferredBatchScope : IDisposable
{
    private sealed class CatalogEntry
    {
        public required DataPaths Paths { get; init; }
        public string? LocalBaseDirectory { get; init; }
        public required bool IsPatchOnly { get; init; }
        public required object OriginalBaseline { get; init; }
        public required object StagedItems { get; set; }
        public required List<PhaseDMasterMutation> Mutations { get; set; }
        public required Action VerifyPublished { get; set; }
    }

    private static readonly AsyncLocal<PhaseDMasterDeferredBatchScope?> CurrentScope = new();

    private readonly PhaseDMasterDeferredBatchScope? _previous;
    private readonly Dictionary<string, CatalogEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _published;
    private bool _disposed;

    private PhaseDMasterDeferredBatchScope(PhaseDMasterDeferredBatchScope? previous)
    {
        _previous = previous;
    }

    public static PhaseDMasterDeferredBatchScope? Current => CurrentScope.Value;

    public static PhaseDMasterDeferredBatchScope Begin()
    {
        var scope = new PhaseDMasterDeferredBatchScope(CurrentScope.Value);
        CurrentScope.Value = scope;
        return scope;
    }

    private void AssicuraAperto()
    {
        if (_published || _disposed)
            throw new InvalidOperationException("Scope Phase D già pubblicato o chiuso: impossibile accodare nuove mutazioni.");
    }

    private static string KeyOf(string root, string catalog) =>
        Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "|" + catalog;

    /// <summary>Se il catalogo è già stato modificato in questo scope, restituisce una copia privata
    /// dell'ultima lista staged così eventuali passaggi successivi (es. RipristinaInvarianteEcuAssociate)
    /// partono dalle modifiche già pianificate invece di rileggere il vecchio stato su disco.</summary>
    public bool TryGetStagedItems<T>(string root, string catalog, out List<T> clonedItems) where T : MasterEntity
    {
        if (_entries.TryGetValue(KeyOf(root, catalog), out var entry) && !entry.IsPatchOnly && entry.StagedItems is List<T> typed)
        {
            clonedItems = EntityStateFingerprint.Clone(typed);
            return true;
        }
        clonedItems = null!;
        return false;
    }

    /// <summary>Pianifica (senza scrivere sul journal) le mutation di un catalogo Phase D.
    /// Se lo stesso catalogo viene salvato più volte nello stesso scope, ricalcola il diff
    /// rispetto alla baseline originale catturata al primo salvataggio.</summary>
    public void Stage<T>(
        PhaseDMasterRepositoryEngine<T> engine,
        string root,
        string catalog,
        List<T> desiredItems,
        IReadOnlyList<T> baselineItems,
        bool allowSilentRemoteMerge,
        string? baselineSourceFingerprint) where T : MasterEntity
    {
        AssicuraAperto();
        var key = KeyOf(root, catalog);
        List<T> effectiveBaseline;
        if (_entries.TryGetValue(key, out var existing))
        {
            if (existing.IsPatchOnly)
                throw new InvalidOperationException($"Impossibile mischiare Stage e StagePatch sul catalogo Phase D '{catalog}' nello stesso scope.");
            effectiveBaseline = existing.OriginalBaseline is List<T> prevBaseline
                ? prevBaseline
                : EntityStateFingerprint.Clone(baselineItems.ToList());
        }
        else
            effectiveBaseline = EntityStateFingerprint.Clone(baselineItems.ToList());

        var desiredClone = EntityStateFingerprint.Clone(desiredItems);
        var mutations = engine.PianificaPatch(desiredClone, effectiveBaseline, allowSilentRemoteMerge, baselineSourceFingerprint);

        var entry = new CatalogEntry
        {
            Paths = engine.Percorsi,
            LocalBaseDirectory = engine.DirectoriaLocaleBase,
            IsPatchOnly = false,
            OriginalBaseline = effectiveBaseline,
            StagedItems = desiredClone,
            Mutations = mutations,
            VerifyPublished = null!
        };
        entry.VerifyPublished = () => engine.VerificaPubblicate(entry.Mutations);
        _entries[key] = entry;
    }

    /// <summary>Pianifica (senza scrivere sul journal) un patch mirato su un catalogo Phase D
    /// (es. <see cref="RequisitoDtcArchivio"/> durante <see cref="MasterUnioneService.Unisci{T}"/>)
    /// differendone la pubblicazione a <see cref="PubblicaBatchUnico"/>.</summary>
    public void StagePatch<T>(
        PhaseDMasterRepositoryEngine<T> engine,
        string root,
        string catalog,
        IReadOnlyList<T> desiredWindow,
        IReadOnlyList<T> baselineWindow,
        bool allowSilentRemoteMerge,
        string? baselineSourceFingerprint,
        IReadOnlySet<Guid>? recreateOverTombstoneUids) where T : MasterEntity
    {
        AssicuraAperto();
        var key = KeyOf(root, catalog);
        if (_entries.TryGetValue(key, out var existingCheck) && !existingCheck.IsPatchOnly)
            throw new InvalidOperationException($"Impossibile mischiare Stage e StagePatch sul catalogo Phase D '{catalog}' nello stesso scope.");

        var mutations = engine.PianificaPatch(desiredWindow, baselineWindow, allowSilentRemoteMerge, baselineSourceFingerprint, recreateOverTombstoneUids);
        if (mutations.Count == 0) return;

        if (_entries.TryGetValue(key, out var existing))
        {
            var perUid = new Dictionary<Guid, PhaseDMasterMutation>();
            foreach (var m in existing.Mutations) perUid[m.EntityUid] = m;
            foreach (var m in mutations) perUid[m.EntityUid] = m;
            existing.Mutations = perUid.Values.ToList();
            existing.VerifyPublished = () => engine.VerificaPubblicate(existing.Mutations);
        }
        else
        {
            var entry = new CatalogEntry
            {
                Paths = engine.Percorsi,
                LocalBaseDirectory = engine.DirectoriaLocaleBase,
                IsPatchOnly = true,
                OriginalBaseline = EntityStateFingerprint.Clone(baselineWindow.ToList()),
                StagedItems = EntityStateFingerprint.Clone(desiredWindow.ToList()),
                Mutations = mutations,
                VerifyPublished = null!
            };
            entry.VerifyPublished = () => engine.VerificaPubblicate(entry.Mutations);
            _entries[key] = entry;
        }
    }

    /// <summary>Pubblica tutte le mutation raccolte in un'unica riga NDJSON atomica, scollega lo scope
    /// corrente (così eventuali operazioni post-commit come la rimozione dell'archivio guasto sorgente
    /// non restano intrappolate nello scope già pubblicato) e ne verifica la visibilità.</summary>
    public void PubblicaBatchUnico()
    {
        if (_published) return;
        _published = true;
        if (ReferenceEquals(CurrentScope.Value, this))
            CurrentScope.Value = _previous;

        var tutte = _entries.Values.SelectMany(e => e.Mutations).ToList();
        if (tutte.Count == 0) return;

        var prima = _entries.Values.First();
        AssicuraStessoWorkspace(prima);
        PhaseDMasterBatchWriter.Pubblica(prima.Paths, prima.LocalBaseDirectory, tutte);
        foreach (var entry in _entries.Values)
            entry.VerifyPublished();
    }

    private DataPaths? _outboxPaths;
    private Guid _outboxTransazione;

    /// <summary>Da chiamare subito PRIMA di tx.Commit(): se una voce pianificata e' cambiata nel frattempo annulla (la
    /// transazione fa rollback), altrimenti rende durevole il batch nell'outbox locale.</summary>
    public void PreparaCommit(DataPaths paths, Guid transactionId, DateTime startedUtc)
    {
        AssicuraAperto();
        var tutte = _entries.Values.SelectMany(e => e.Mutations).ToList();
        if (tutte.Count == 0) return;
        var prima = _entries.Values.First();
        AssicuraStessoWorkspace(prima);
        var deviceId = DeviceIdentityService.GetOrCreate();

        PhaseDMasterPendingBatchOutbox.PrimaDellaVerificaTestHook?.Invoke(paths.Root);
        var cambiate = PhaseDMasterPendingBatchOutbox.Classifica(prima.Paths.Root, prima.LocalBaseDirectory, deviceId, tutte)
            .Where(x => x.Esito != EsitoTestaMaster.Invariata)
            .Select(x => x.Mutation.Catalog).Distinct().ToList();
        if (cambiate.Count > 0) throw new MasterModificatoPrimaDelCommitException(string.Join(", ", cambiate));

        PhaseDMasterPendingBatchOutbox.Salva(paths, new PhaseDMasterPendingBatch
        {
            TransactionId = transactionId,
            StartedUtc = startedUtc,
            DeviceId = deviceId,
            LocalBaseDirectory = prima.LocalBaseDirectory,
            Mutations = tutte
        });
        _outboxPaths = paths;
        _outboxTransazione = transactionId;
        PhaseDMasterPendingBatchOutbox.DopoPreparazioneTestHook?.Invoke(paths.Root);
    }

    /// <summary>Dopo il commit: pubblica il batch dall'outbox. Non lancia mai, perche' i record sono gia' aggiornati:
    /// l'esito negativo diventa un avviso. False = catalogo ancora da completare.</summary>
    public bool PubblicaDopoCommit(List<string> avvisi)
    {
        if (_published) return true;
        _published = true;
        if (ReferenceEquals(CurrentScope.Value, this))
            CurrentScope.Value = _previous;
        if (_outboxPaths == null) return true;

        PhaseDMasterPendingBatchOutbox.SegnaCommittata(_outboxPaths, _outboxTransazione);
        var esito = PhaseDMasterPendingBatchOutbox.PubblicaPendenti(_outboxPaths);
        // Il file, non l'elenco del passaggio: un giro in background puo' averlo gia' pubblicato.
        if (PhaseDMasterPendingBatchOutbox.InAttesa(_outboxPaths, _outboxTransazione))
        {
            avvisi.Add(LocalizationService.Instance.Scegli(
                "ATTENZIONE: i record sono stati aggiornati, ma il catalogo non è ancora aggiornato. Verrà completato automaticamente: non ripetere l'operazione.",
                "WARNING: the records have been updated, but the catalog is not updated yet. It will be completed automatically: do not repeat the operation.",
                "ATTENTION : les enregistrements sont mis à jour, mais le catalogue ne l'est pas encore. Il sera complété automatiquement : ne répétez pas l'opération.")
                + (esito.UltimoErrore is { } motivo ? $" ({motivo})" : ""));
            return false;
        }

        var verificato = !esito.ConAvvisi.Contains(_outboxTransazione);
        try { foreach (var entry in _entries.Values) entry.VerifyPublished(); }
        catch (Exception ex) { verificato = false; CrashLogService.Registra("Verifica batch master pubblicato", ex); }
        if (!verificato)
            avvisi.Add(LocalizationService.Instance.Scegli(
                "ATTENZIONE: record e catalogo sono aggiornati, ma un'altra postazione ha modificato il catalogo negli stessi istanti: un Master deve controllare i conflitti. Non ripetere l'operazione.",
                "WARNING: records and catalog are updated, but another workstation changed the catalog at the same moment: a Master must check the conflicts. Do not repeat the operation.",
                "ATTENTION : enregistrements et catalogue sont à jour, mais un autre poste a modifié le catalogue au même moment : un Master doit vérifier les conflits. Ne répétez pas l'opération."));
        return true;
    }

    private void AssicuraStessoWorkspace(CatalogEntry prima)
    {
        var rootNorm = Path.GetFullPath(prima.Paths.Root);
        if (_entries.Values.Any(e => !string.Equals(Path.GetFullPath(e.Paths.Root), rootNorm, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Batch Phase D cross-workspace non supportato.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(CurrentScope.Value, this))
            CurrentScope.Value = _previous;
        if (!_published) _entries.Clear();
    }
}

/// <summary>Catalogo cambiato da un'altra postazione fra la pianificazione e il commit: nulla e' stato salvato.</summary>
public sealed class MasterModificatoPrimaDelCommitException : MasterDataConflictException
{
    public MasterModificatoPrimaDelCommitException(string cataloghi) : base(LocalizationService.Instance.Scegli(
        $"Un'altra postazione ha modificato il catalogo ({cataloghi}) durante l'operazione. Nessuna modifica è stata salvata: ricarica e riprova.",
        $"Another workstation changed the catalog ({cataloghi}) during the operation. Nothing was saved: reload and retry.",
        $"Un autre poste a modifié le catalogue ({cataloghi}) pendant l'opération. Rien n'a été enregistré : rechargez et réessayez."),
        MessaggioPreformattato.Si) { }
}
