namespace TestLoom.App.Services;

/// <summary>Batch master pianificato e non ancora pubblicato nel journal Phase D, legato alla transazione dei record di dominio.</summary>
internal sealed class PhaseDMasterPendingBatch
{
    public int Schema { get; set; } = 1;
    public Guid TransactionId { get; set; }
    public DateTime StartedUtc { get; set; }
    public string DeviceId { get; set; } = "";
    public Guid BatchId { get; set; } = Guid.NewGuid();
    public string? LocalBaseDirectory { get; set; }
    public bool Committata { get; set; }
    public List<PhaseDMasterMutation> Mutations { get; set; } = new();
}

internal enum EsitoTestaMaster { Invariata, Superata, Concorrente, ChiaveOccupata }

/// <summary>Esito di un passaggio sull'outbox. <see cref="InSospeso"/> conta i batch di transazioni committate non ancora pubblicati.</summary>
internal sealed class EsitoOutboxMaster
{
    public List<Guid> Pubblicati { get; } = new();
    /// <summary>Transazioni pubblicate con voci cambiate nel frattempo (conflitto da risolvere o voce non applicata).</summary>
    public List<Guid> ConAvvisi { get; } = new();
    public int InSospeso { get; set; }
    /// <summary>Batch che non si potranno mai pubblicare da questo PC: messi da parte (file conservato) con le voci da ricontrollare.</summary>
    public List<(Guid Id, string Voci)> MessiDaParte { get; } = new();
    public string? UltimoErrore { get; set; }
}

/// <summary>
/// Outbox LOCALE (fuori OneDrive) dei batch master differiti di Unisci/Rinomina/Dividi. Il batch viene scritto PRIMA del commit
/// dei record; dopo il commit viene pubblicato e rimosso. Se la pubblicazione fallisce o il processo muore, il passaggio
/// successivo pubblica i batch delle transazioni committate, scarta quelli annullati e lascia quelli indecidibili.
/// La ripetizione e' idempotente: le mutation mantengono il proprio MutationId e quelle gia' nel journal non si riaccodano.
/// </summary>
internal static class PhaseDMasterPendingBatchOutbox
{
    private static readonly object Gate = new();

    /// <summary>Solo test (filtrati per radice): prima della verifica delle teste, dopo la preparazione e prima dell'append.</summary>
    internal static Action<string>? PrimaDellaVerificaTestHook;
    internal static Action<string>? DopoPreparazioneTestHook;
    internal static Action<string>? PrimaDellaPubblicazioneTestHook;

    public static string Cartella(string root) =>
        Path.Combine(WorkspaceLocalPaths.GetWorkspaceDirectory(root), "master-batch-outbox");

    private static string FileDi(string root, Guid txId) => Path.Combine(Cartella(root), $"{txId:N}.json");

    public static void Salva(DataPaths paths, PhaseDMasterPendingBatch batch)
    {
        Directory.CreateDirectory(Cartella(paths.Root));
        JsonIo.WriteAtomic(FileDi(paths.Root, batch.TransactionId), batch);
    }

    private static PhaseDMasterPendingBatch? Leggi(string file) =>
        File.Exists(file) ? JsonIo.TryRead<PhaseDMasterPendingBatch>(file, out _) : null;

    public static bool InAttesa(DataPaths paths, Guid txId) => File.Exists(FileDi(paths.Root, txId));

    public static bool ECommittata(DataPaths paths, Guid txId) => Leggi(FileDi(paths.Root, txId))?.Committata == true;

    /// <summary>Chiamata dalla transazione a commit avvenuto (anche in recovery). False = stato non registrato: la directory
    /// della transazione va conservata, e' l'unica prova residua del commit.</summary>
    public static bool SegnaCommittata(DataPaths paths, Guid txId)
    {
        try
        {
            var file = FileDi(paths.Root, txId);
            if (!File.Exists(file)) return true;
            var batch = Leggi(file);
            if (batch == null) return false;
            if (batch.Committata) return true;
            batch.Committata = true;
            JsonIo.WriteAtomic(file, batch);
            return true;
        }
        catch (Exception ex)
        {
            CrashLogService.Registra($"Outbox master: registrazione commit {txId:N}", ex);
            return false;
        }
    }

    /// <summary>Transazione annullata: il batch non va mai pubblicato (rinominato, non cancellato).</summary>
    public static void Scarta(DataPaths paths, Guid txId)
    {
        try
        {
            var file = FileDi(paths.Root, txId);
            if (File.Exists(file)) File.Move(file, Path.ChangeExtension(file, ".scartato"), overwrite: true);
        }
        catch (Exception ex) { CrashLogService.Registra($"Outbox master: scarto {txId:N}", ex); }
    }

    /// <summary>Confronta la testa corrente di ogni voce con la base su cui la mutation e' stata pianificata.</summary>
    public static IReadOnlyList<(PhaseDMasterMutation Mutation, EsitoTestaMaster Esito)> Classifica(
        string root, string? localBaseDirectory, string deviceId, IReadOnlyList<PhaseDMasterMutation> mutations)
    {
        var reader = new PhaseDMasterScalableReader(root, localBaseDirectory);
        var result = new List<(PhaseDMasterMutation, EsitoTestaMaster)>();
        foreach (var gruppo in mutations.GroupBy(m => m.Catalog))
        {
            var uids = gruppo.Select(m => m.EntityUid).ToHashSet();
            var stato = reader.LoadPatchState(gruppo.Key, uids,
                gruppo.Select(m => m.BusinessKey).Where(k => !string.IsNullOrWhiteSpace(k)).ToList());
            foreach (var m in gruppo)
            {
                var baseVector = new Dictionary<string, long>(m.VersionVector, StringComparer.Ordinal);
                if (baseVector.TryGetValue(deviceId, out var own))
                {
                    if (own <= 1) baseVector.Remove(deviceId);
                    else baseVector[deviceId] = own - 1;
                }
                stato.Heads.TryGetValue(m.EntityUid, out var head);
                var invariata = head == null
                    ? baseVector.Count == 0
                    : !head.HasConflict && PhaseDVersionVector.Equivalent(head.VersionVector, baseVector);
                var esito = invariata ? EsitoTestaMaster.Invariata
                    : head != null && (PhaseDVersionVector.Equivalent(head.VersionVector, m.VersionVector) ||
                                       PhaseDVersionVector.Dominates(head.VersionVector, m.VersionVector))
                        ? EsitoTestaMaster.Superata
                        : EsitoTestaMaster.Concorrente;
                if (m.Operation == PhaseDMasterMutationOperation.Upsert && !PhaseDMasterKeyCollisionTolerance.IsTolerant(m.Catalog) &&
                    stato.BusinessKeyOwners.TryGetValue(m.BusinessKey, out var owner) && owner != m.EntityUid && !uids.Contains(owner))
                    esito = EsitoTestaMaster.ChiaveOccupata;
                result.Add((m, esito));
            }
        }
        return result;
    }

    /// <summary>Pubblica (o scarta) i batch in outbox. Non lancia: gli errori restano in <see cref="EsitoOutboxMaster"/>.</summary>
    public static EsitoOutboxMaster PubblicaPendenti(DataPaths paths)
    {
        var esito = new EsitoOutboxMaster();
        try
        {
            var cartella = Cartella(paths.Root);
            if (!Directory.Exists(cartella)) return esito;
            lock (Gate)
                foreach (var file in Directory.EnumerateFiles(cartella, "*.json").ToList())
                    Elabora(paths, file, esito);
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Outbox master: passaggio", ex);
            esito.UltimoErrore = ex.Message;
        }
        return esito;
    }

    private static void Elabora(DataPaths paths, string file, EsitoOutboxMaster esito)
    {
        var batch = Leggi(file);
        if (batch == null) return; // illeggibile ora: resta per un passaggio successivo
        var id = batch.TransactionId;
        try
        {
            if (!batch.Committata)
            {
                if (WorkflowTransactionService.IsLiveLocally(batch.TransactionId) ||
                    WorkflowTransactionService.HasPublishedTransaction(paths.Root, batch.TransactionId))
                    return; // ancora in corso o da recuperare: decidera' la recovery
                // Il commit viene registrato prima di eliminare la directory della transazione: rileggere dopo averla vista assente.
                batch = Leggi(file);
                if (batch == null) return;
                if (!batch.Committata)
                {
                    var ricevuta = WorkflowCommitLedgerService.VerificaRicevutaDettagliata(
                        paths, batch.DeviceId, batch.TransactionId, batch.StartedUtc, out _, out _);
                    if (ricevuta == EsitoRicevutaCommit.AssenteCertificata) Scarta(paths, batch.TransactionId);
                    if (ricevuta != EsitoRicevutaCommit.Committed) return;
                    batch.Committata = true;
                }
            }

            WorkspaceWritePolicy.EnsureCanWrite(paths, "Completamento catalogo master");
            if (!batch.DeviceId.Equals(DeviceIdentityService.GetOrCreate(), StringComparison.Ordinal))
            {
                // L'identita' del PC e' cambiata dopo il commit (profilo ricreato, reinstallazione): riprovare non servira' mai e
                // bloccherebbe per sempre Unisci/Rinomina/Dividi. Pubblicare con la vecchia identita' falserebbe le versioni.
                File.Move(file, Path.ChangeExtension(file, ".da-verificare"), overwrite: true);
                var voci = batch.Mutations.Select(m => $"{m.Catalog}: {m.BusinessKey}").Where(v => !v.EndsWith(": ", StringComparison.Ordinal))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                esito.MessiDaParte.Add((batch.TransactionId, string.Join("; ", voci.Take(15)) + (voci.Count > 15 ? $" (+{voci.Count - 15})" : "")));
                CrashLogService.Registra($"Outbox master: messo da parte {id:N}",
                    new InvalidDataException("Il batch master in sospeso appartiene a un'altra identita' di postazione."));
                return;
            }

            var giaScritte = PhaseDMasterJournalService.ReadAllMutations(paths.Root).Select(m => m.MutationId).ToHashSet();
            var mancanti = batch.Mutations.Where(m => !giaScritte.Contains(m.MutationId)).ToList();
            var classificate = Classifica(paths.Root, batch.LocalBaseDirectory, batch.DeviceId, mancanti);
            // Concorrente: si pubblica comunque, il conflitto lo risolve un Master. Superata o chiave occupata: non si applica.
            var daPubblicare = classificate
                .Where(x => x.Esito is EsitoTestaMaster.Invariata or EsitoTestaMaster.Concorrente)
                .Select(x => x.Mutation).ToList();
            if (daPubblicare.Count > 0)
            {
                PrimaDellaPubblicazioneTestHook?.Invoke(paths.Root);
                var riga = new PhaseDMasterMutationBatch
                {
                    BatchId = batch.BatchId,
                    DeviceId = batch.DeviceId,
                    DeviceSequence = PhaseDMasterJournalService.NextDeviceSequence(paths.Root, batch.LocalBaseDirectory),
                    CreatedUtc = DateTime.UtcNow,
                    Mutations = daPubblicare
                };
                riga.Validate();
                PhaseDMasterJournalService.Append(paths, riga);
            }
            if (classificate.Any(x => x.Esito != EsitoTestaMaster.Invariata)) esito.ConAvvisi.Add(batch.TransactionId);
            esito.Pubblicati.Add(batch.TransactionId);
            File.Delete(file);
        }
        catch (Exception ex)
        {
            CrashLogService.Registra($"Outbox master: pubblicazione {id:N}", ex);
            if (batch?.Committata == true) esito.InSospeso++;
            esito.UltimoErrore = ex.Message;
        }
    }
}
