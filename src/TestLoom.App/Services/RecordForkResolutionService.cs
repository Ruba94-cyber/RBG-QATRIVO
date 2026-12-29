using System.Text.Json;
using System.Text.Json.Nodes;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Risoluzione Master di un fork NC/CR/Segnalazione rilevato dal <see cref="DomainRecordJournalService"/>.
/// Nessun merge automatico: il Master sceglie una versione completa. La scelta passa sempre dai normali
/// controlli di revisione del repository (dentro uno scope di risoluzione che sblocca solo quel record) e
/// produce un nuovo commit; le altre versioni restano pubblicate in <c>_ditm/conflicts/records</c>.
/// </summary>
public static class RecordForkResolutionService
{
    public sealed record Outcome(string Message, string? ChosenHash);

    private static (DomainRecoveryCategory Categoria, string? Percorso) Localizza(AppState state, RecordFork fork) => fork.Domain switch
    {
        DomainRecordJournalService.NonConformitaDomain => (DomainRecoveryCategory.NonConformita,
            ConflictResolutionService.PercorsoCanonico(state, DomainRecoveryCategory.NonConformita, fork.EntityUid)),
        DomainRecordJournalService.ChangeRequestDomain => (DomainRecoveryCategory.ChangeRequest,
            ConflictResolutionService.PercorsoCanonico(state, DomainRecoveryCategory.ChangeRequest, fork.EntityUid)),
        DomainRecordJournalService.SegnalazioneDomain => (DomainRecoveryCategory.Segnalazione,
            ConflictResolutionService.PercorsoCanonico(state, DomainRecoveryCategory.Segnalazione, fork.EntityUid)),
        _ => throw new InvalidOperationException($"Dominio non supportato: {fork.Domain}")
    };

    /// <summary>
    /// Risoluzione guidata di un fork NC/CR/Segnalazione sul RECORD REALE: la versione corrente e i rami in conflitto vengono
    /// confrontati campo per campo (o, se non confrontabili, scelti per intero in sola lettura). Le versioni originali vanno
    /// nel recovery-bin prima del salvataggio; il fork si chiude solo dopo il salvataggio riuscito. Un ramo di eliminazione
    /// non e' unibile: resta il comando "Usa questa versione" (<see cref="ApplyBranch"/>).
    /// </summary>
    public static async Task<Outcome?> RisolviConEditorAsync(AppState state, RecordFork fork)
    {
        var journal = Journal(state);
        if (fork.Branches.Any(b => b.IsDelete))
            throw new InvalidOperationException(T(
                "Una delle versioni è un'eliminazione, quindi non c'è nulla da confrontare campo per campo: scegli se eliminare il record o tenere una delle versioni.",
                "One of the versions is a deletion, so there is nothing to compare field by field: choose whether to delete the record or keep one of the versions.",
                "Une des versions est une suppression : il n'y a rien à comparer champ par champ. Choisissez de supprimer l'enregistrement ou de garder une des versions."));
        var (categoria, percorso) = Localizza(state, fork);
        if (percorso == null || !File.Exists(percorso))
            throw new IOException("Il record corrente non è disponibile localmente: aggiorna l'elenco e riprova.");
        var operatore = state.Config.OperatoreAttivo;
        WorkspaceWritePolicy.EnsureCanWrite(state.Paths, "Risoluzione di un conflitto fra postazioni");

        var mine = JsonIo.ReadAllBytesShared(percorso);
        var rami = new List<(RecordForkBranch Ramo, byte[] Bytes)>();
        foreach (var b in fork.Branches.OrderBy(x => x.Utc).GroupBy(x => x.NewHash ?? x.EventId).Select(g => g.First()))
        {
            var json = journal.TryReadBranchPayload(fork, b)
                ?? throw new InvalidOperationException(
                    T("Una delle versioni non è ancora arrivata su questo PC. Nessuna modifica è stata fatta. Apri TestLoom sul PC che l'ha salvata, attendi la sincronizzazione e riprova.",
                        "One of the versions has not reached this PC yet. Nothing was changed. Open TestLoom on the PC that saved it, wait for synchronization and try again.",
                        "Une des versions n'est pas encore arrivée sur ce PC. Rien n'a été modifié. Ouvrez TestLoom sur le PC qui l'a enregistrée, attendez la synchronisation et réessayez."));
            rami.Add((b, System.Text.Encoding.UTF8.GetBytes(json)));
        }

        var titolo = $"{ConflictResolutionService.EtichettaTipo(categoria)} {fork.EntityId}";
        var percorsoUi = await ConflictResolutionService.EseguiPercorsoAsync(ConflictResolutionService.KindOf(categoria), titolo, mine,
            rami.Select(r => (r.Bytes, DescriviVersione(r.Ramo),
                string.Format(T("Salvata il {0:dd/MM/yyyy HH:mm} dal PC {1}", "Saved on {0:dd/MM/yyyy HH:mm} from PC {1}", "Enregistrée le {0:dd/MM/yyyy HH:mm} depuis le PC {1}"), r.Ramo.Utc.ToLocalTime(), r.Ramo.DeviceId))).ToList(), operatore);
        if (percorsoUi == null) return null;

        var hashRami = fork.Branches.Select(b => b.NewHash).OfType<string>().ToList();
        return await Task.Run(() =>
        {
            using var scope = journal.BeginResolution(fork.Domain, fork.EntityUid, hashRami);
            foreach (var (_, bytes) in rami)
                DomainRecoveryService.ArchivePayload(state.Paths, percorso, categoria, bytes, operatore,
                    percorsoUi.Changed ? "ramo in conflitto: scartato o incorporato nella risoluzione" : "ramo in conflitto scartato (tenuta la versione corrente)");
            if (percorsoUi.Changed)
                DomainRecoveryService.ArchivePayload(state.Paths, percorso, categoria, mine, operatore, "versione corrente prima della risoluzione del conflitto");

            string? hashScelto;
            string? avviso = null;
            if (percorsoUi.Changed)
            {
                avviso = ConflictResolutionService.SalvaVersioneRisolta(state, categoria, fork.EntityUid, percorso,
                    percorsoUi.FinalBytes!, percorsoUi.Model, ModelloLeggibile(mine, categoria), ConflictResolutionService.RevisioneDi(mine), operatore);
                hashScelto = percorsoUi.Model != null ? EntityStateFingerprint.Compute(percorsoUi.Model) : null;
            }
            else hashScelto = CurrentHash(state, fork);

            journal.MarkResolved(fork, hashScelto, operatore);
            try
            {
                var hashSet = new HashSet<string>(hashRami, StringComparer.OrdinalIgnoreCase);
                VisibleConflictWriteGuard.ArchiviaCopieRisolte(state.Paths, percorso, fork.EntityUid,
                    copia => DomainRecordJournalService.HashDiCopia(fork.Domain, copia) is { } h && hashSet.Contains(h),
                    categoria, operatore);
            }
            catch (Exception ex) { CrashLogService.Registra("Risoluzione fork: archiviazione copie dei rami", ex); }
            state.RegistraAudit("RisoluzioneConflittoRecord", fork.EntityId,
                $"domain={fork.Domain}; uid={fork.EntityUid:N}; scelta={(percorsoUi.Changed ? "unione/versione-intera" : "corrente")}");
            return new Outcome((percorsoUi.Changed
                ? T("Conflitto risolto: la versione scelta è stata salvata. Le versioni originali sono nel cestino di recupero.", "Conflict resolved: the chosen version was saved. The original versions are in the recovery bin.", "Conflit résolu : la version choisie a été enregistrée. Les versions d'origine sont dans la corbeille de récupération.")
                : T("Conflitto chiuso mantenendo la versione corrente. Le altre versioni sono nel cestino di recupero.", "Conflict closed keeping the current version. The other versions are in the recovery bin.", "Conflit clos en gardant la version actuelle. Les autres versions sont dans la corbeille de récupération.")) +
                (avviso == null ? "" : " " + avviso), hashScelto);
        });
    }

    private static bool ModelloLeggibile(byte[] bytes, DomainRecoveryCategory c)
    {
        try
        {
            var t = RecordMergeEngine.ModelType(ConflictResolutionService.KindOf(c));
            return t != null && JsonNode.Parse(bytes) is JsonObject o && o.Deserialize(t, JsonIo.Options) != null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { return false; }
    }

    /// <summary>Il JSON autorevole attuale è quello corretto: chiude il fork senza modificare il record.</summary>
    public static Outcome KeepCurrent(AppState state, RecordFork fork, string operatorName)
    {
        var journal = Journal(state);
        var hash = CurrentHash(state, fork);
        var nonCopiate = ArchiviaVersioniScartate(state, journal, fork, hash, archiviaCorrente: false, operatorName);
        journal.MarkResolved(fork, hash, operatorName);
        state.RegistraAudit("RisoluzioneConflittoRecord", fork.EntityId,
            $"domain={fork.Domain}; uid={fork.EntityUid:N}; scelta=corrente; hash={hash ?? "assente"}");
        return new Outcome(T(
            "Conflitto chiuso: resta la versione corrente. Una copia delle altre versioni è nel cestino di recupero.",
            "Conflict closed: the current version stays. A copy of the other versions is in the recovery bin.",
            "Conflit clos : la version actuelle reste. Une copie des autres versions est dans la corbeille de récupération.") + AvvisoNonCopiate(nonCopiate), hash);
    }

    /// <summary>Applica come nuova revisione la versione completa di un ramo (o l'eliminazione, se il ramo è un Delete).</summary>
    public static Outcome ApplyBranch(AppState state, RecordFork fork, RecordForkBranch branch, string operatorName)
    {
        var journal = Journal(state);
        if (!fork.Branches.Any(b => b.EventId == branch.EventId))
            throw new InvalidOperationException("Il ramo scelto non appartiene a questo conflitto.");

        using var scope = journal.BeginResolution(fork.Domain, fork.EntityUid,
            fork.Branches.Where(b => !b.IsDelete).Select(b => b.NewHash).OfType<string>());
        string? chosenHash;
        int nonCopiate;
        if (branch.IsDelete)
        {
            // La versione corrente la archivia l'eliminazione stessa (copia ripristinabile, non "versione scartata").
            nonCopiate = ArchiviaVersioniScartate(state, journal, fork, CurrentHash(state, fork), archiviaCorrente: false, operatorName);
            DeleteCurrent(state, fork, operatorName);
            chosenHash = null;
        }
        else
        {
            var json = journal.TryReadBranchPayload(fork, branch)
                ?? throw new InvalidOperationException(
                    T("Una delle versioni non è ancora arrivata su questo PC. Nessuna modifica è stata fatta. Apri TestLoom sul PC che l'ha salvata, attendi la sincronizzazione e riprova.",
                        "One of the versions has not reached this PC yet. Nothing was changed. Open TestLoom on the PC that saved it, wait for synchronization and try again.",
                        "Une des versions n'est pas encore arrivée sur ce PC. Rien n'a été modifié. Ouvrez TestLoom sur le PC qui l'a enregistrée, attendez la synchronisation et réessayez."));
            nonCopiate = ArchiviaVersioniScartate(state, journal, fork, branch.NewHash, archiviaCorrente: true, operatorName);
            chosenHash = SaveBranch(state, fork, json, operatorName);
            // La versione scelta e' ora il canonico: la sua copia OneDrive visibile va archiviata (recovery-bin), altrimenti
            // bloccherebbe ogni salvataggio successivo. Le altre copie di ramo restano dove sono e non bloccano (ramo chiuso).
            if (branch.NewHash is { } hashScelto)
                ArchiviaCopiaScelta(state, fork, hashScelto, operatorName);
        }
        journal.MarkResolved(fork, chosenHash, operatorName);
        state.RegistraAudit("RisoluzioneConflittoRecord", fork.EntityId,
            $"domain={fork.Domain}; uid={fork.EntityUid:N}; scelta={branch.EventId}; device={branch.DeviceId}; delete={branch.IsDelete}");
        return new Outcome((branch.IsDelete
            ? T("Record eliminato. Una copia completa è nel cestino di recupero, da cui si può ripristinare.",
                "Record deleted. A full copy is in the recovery bin and can be restored from there.",
                "Enregistrement supprimé. Une copie complète est dans la corbeille de récupération et peut être restaurée.")
            : T("Conflitto chiuso: la versione scelta è ora quella corrente. Una copia delle altre è nel cestino di recupero.",
                "Conflict closed: the chosen version is now the current one. A copy of the others is in the recovery bin.",
                "Conflit clos : la version choisie est désormais la version actuelle. Une copie des autres est dans la corbeille de récupération.")) + AvvisoNonCopiate(nonCopiate), chosenHash);
    }

    private static string T(string it, string en, string fr) => LocalizationService.Instance.Scegli(it, en, fr);

    private static string PercorsoRecord(AppState state, RecordFork fork) => fork.Domain switch
    {
        DomainRecordJournalService.NonConformitaDomain => state.Paths.NonConformitaFile(fork.EntityId),
        DomainRecordJournalService.ChangeRequestDomain => state.Paths.ChangeRequestFile(fork.EntityId),
        DomainRecordJournalService.SegnalazioneDomain => state.Paths.SegnalazioneFile(fork.EntityUid),
        _ => throw new InvalidOperationException($"Dominio non supportato: {fork.Domain}")
    };

    /// <summary>
    /// Copia nel recovery-bin, PRIMA di chiudere il conflitto, le versioni che la scelta scarta: dopo la chiusura non sono piu'
    /// selezionabili dall'app e senza copia chi si accorge di un errore non avrebbe dove rileggerle. Un errore di archiviazione
    /// ferma la risoluzione. I rami il cui contenuto non e' ancora arrivato non sono archiviabili (l'utente ne e' avvisato
    /// nella conferma).
    /// </summary>
    /// <returns>Quante versioni non sono state copiate perche' il loro contenuto non e' ancora arrivato su questo PC.</returns>
    private static int ArchiviaVersioniScartate(AppState state, DomainRecordJournalService journal, RecordFork fork,
        string? hashTenuto, bool archiviaCorrente, string operatorName)
    {
        var (categoria, percorsoAttuale) = Localizza(state, fork);
        var percorso = percorsoAttuale ?? PercorsoRecord(state, fork);
        var giaCopiati = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (hashTenuto != null) giaCopiati.Add(hashTenuto);
        if (archiviaCorrente && CurrentHash(state, fork) is { } corrente && giaCopiati.Add(corrente) && File.Exists(percorso))
            DomainRecoveryService.ArchivePayload(state.Paths, percorso, categoria, JsonIo.ReadAllBytesShared(percorso), operatorName,
                "versione corrente sostituita nella risoluzione del conflitto");
        var nonArrivate = 0;
        foreach (var ramo in fork.Branches.Where(b => !b.IsDelete))
        {
            if (ramo.NewHash != null && !giaCopiati.Add(ramo.NewHash)) continue;
            if (journal.TryReadBranchPayload(fork, ramo) is not { } json) { nonArrivate++; continue; }
            DomainRecoveryService.ArchivePayload(state.Paths, percorso, categoria, System.Text.Encoding.UTF8.GetBytes(json),
                operatorName, "versione scartata nella risoluzione del conflitto");
        }
        return nonArrivate;
    }

    private static string AvvisoNonCopiate(int n) => n == 0 ? "" : " " + GuidaDecisioni.AvvisoNonCopiate(n);

    /// <summary>False se su questo PC il record risulta eliminato: "mantenere" significa allora lasciarlo eliminato.</summary>
    public static bool RecordPresente(AppState state, RecordFork fork) => CurrentHash(state, fork) != null;

    /// <summary>Versioni che la scelta scarterebbe senza poterle copiare, perche' il contenuto non e' ancora arrivato.</summary>
    public static int VersioniNonArrivate(AppState state, RecordFork fork, RecordForkBranch? scelto)
    {
        var journal = Journal(state);
        var tenuto = scelto == null ? CurrentHash(state, fork) : scelto.NewHash;
        return fork.Branches.Where(b => !b.IsDelete && b.EventId != scelto?.EventId && (b.NewHash == null || !string.Equals(b.NewHash, tenuto, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(b => b.NewHash ?? b.EventId, StringComparer.OrdinalIgnoreCase).Count(g => journal.TryReadBranchPayload(fork, g.First()) == null);
    }

    /// <summary>Cosa si perde scegliendo una versione: per ogni versione scartata, i campi con il valore che resta e quello
    /// che si perde. <paramref name="scelto"/> null = si tiene la versione corrente. Solo lettura.</summary>
    public static string DescriviPerdita(AppState state, RecordFork fork, RecordForkBranch? scelto)
    {
        var journal = Journal(state);
        var (categoria, percorso) = Localizza(state, fork);
        var kind = ConflictResolutionService.KindOf(categoria);
        var corrente = percorso != null && File.Exists(percorso) ? JsonIo.ReadAllBytesShared(percorso) : null;
        var hashCorrente = CurrentHash(state, fork);
        byte[]? Leggi(RecordForkBranch b) => journal.TryReadBranchPayload(fork, b) is { } j ? System.Text.Encoding.UTF8.GetBytes(j) : null;
        var tenuta = scelto == null ? corrente : Leggi(scelto);
        var visti = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if ((scelto == null ? hashCorrente : scelto.NewHash) is { } hashTenuto) visti.Add(hashTenuto);
        var blocchi = new List<string>();
        if (scelto != null && corrente != null && (hashCorrente == null || visti.Add(hashCorrente)))
            blocchi.Add(T("Versione corrente:", "Current version:", "Version actuelle :") + "\n" + GuidaDecisioni.CampiPersi(kind, tenuta, corrente));
        foreach (var b in fork.Branches.Where(b => b.EventId != scelto?.EventId))
        {
            if (b.NewHash != null && !visti.Add(b.NewHash)) continue;
            var dettaglio = b.IsDelete
                ? scelto == null && corrente == null ? T("• Nulla: il record è già eliminato.", "• Nothing: the record is already deleted.", "• Rien : l'enregistrement est déjà supprimé.")
                    : T("• L'eliminazione richiesta non viene eseguita: il record resta.", "• The requested deletion is not carried out: the record stays.", "• La suppression demandée n'est pas effectuée : l'enregistrement reste.")
                : scelto == null && corrente == null
                    ? T("• Tutto: il record resta eliminato e questa versione non torna in uso.", "• Everything: the record stays deleted and this version is not used again.", "• Tout : l'enregistrement reste supprimé et cette version n'est plus utilisée.")
                : Leggi(b) is { } altra ? GuidaDecisioni.CampiPersi(kind, tenuta, altra) : GuidaDecisioni.ContenutoNonArrivato;
            blocchi.Add(DescriviVersione(b) + ":\n" + dettaglio);
        }
        return blocchi.Count == 0
            ? T("• Nulla: tutte le versioni hanno gli stessi dati.", "• Nothing: all versions have the same data.", "• Rien : toutes les versions ont les mêmes données.")
            : string.Join("\n", blocchi);
    }

    /// <summary>Chi ha salvato la versione e quando; il nome del PC solo se la persona non e' nota.</summary>
    public static string DescriviVersione(RecordForkBranch b)
    {
        var chi = string.IsNullOrWhiteSpace(b.Operator) ? "PC " + b.DeviceId : b.Operator;
        return string.Format(b.IsDelete
            ? T("Eliminazione di {0} ({1:dd/MM/yyyy HH:mm})", "Deletion by {0} ({1:dd/MM/yyyy HH:mm})", "Suppression par {0} ({1:dd/MM/yyyy HH:mm})")
            : T("Versione di {0} ({1:dd/MM/yyyy HH:mm})", "Version by {0} ({1:dd/MM/yyyy HH:mm})", "Version de {0} ({1:dd/MM/yyyy HH:mm})"),
            chi, b.Utc.ToLocalTime());
    }

    /// <summary>Archivia nel recovery-bin le copie OneDrive visibili il cui contenuto e' il ramo scelto (mai cancellazione
    /// definitiva). Un errore non annulla la risoluzione gia' salvata: la copia resta e, essendo un ramo chiuso, non blocca.</summary>
    private static void ArchiviaCopiaScelta(AppState state, RecordFork fork, string hashScelto, string operatorName)
    {
        var (path, categoria) = fork.Domain switch
        {
            DomainRecordJournalService.NonConformitaDomain => (state.Paths.NonConformitaFile(fork.EntityId), DomainRecoveryCategory.NonConformita),
            DomainRecordJournalService.ChangeRequestDomain => (state.Paths.ChangeRequestFile(fork.EntityId), DomainRecoveryCategory.ChangeRequest),
            DomainRecordJournalService.SegnalazioneDomain => (state.Paths.SegnalazioneFile(fork.EntityUid), DomainRecoveryCategory.Segnalazione),
            _ => throw new InvalidOperationException($"Dominio non supportato: {fork.Domain}")
        };
        try
        {
            VisibleConflictWriteGuard.ArchiviaCopieRisolte(state.Paths, path, fork.EntityUid,
                copia => string.Equals(DomainRecordJournalService.HashDiCopia(fork.Domain, copia), hashScelto, StringComparison.OrdinalIgnoreCase),
                categoria, operatorName);
        }
        catch (Exception ex) { CrashLogService.Registra("Risoluzione fork: archiviazione copia scelta", ex); }
    }

    private static DomainRecordJournalService Journal(AppState state)
    {
        if (!state.EMaster) throw new UnauthorizedAccessException("Solo un Master può risolvere un conflitto fra postazioni.");
        return state.RecordJournal ?? throw new InvalidOperationException("Journal dei record non disponibile.");
    }

    private static string? CurrentHash(AppState state, RecordFork fork) => fork.Domain switch
    {
        DomainRecordJournalService.NonConformitaDomain => Hash(state.NonConformita.GetByUid(fork.EntityUid)),
        DomainRecordJournalService.ChangeRequestDomain => Hash(state.ChangeRequests.GetAll(includeArchiviate: true)
            .FirstOrDefault(c => c.Uid == fork.EntityUid)),
        DomainRecordJournalService.SegnalazioneDomain => Hash(state.Segnalazioni.Get(fork.EntityUid)),
        _ => throw new InvalidOperationException($"Dominio non supportato: {fork.Domain}")
    };

    private static string? Hash(object? value) => value == null ? null : EntityStateFingerprint.Compute(value);

    private static void DeleteCurrent(AppState state, RecordFork fork, string operatorName)
    {
        switch (fork.Domain)
        {
            case DomainRecordJournalService.NonConformitaDomain:
                if (state.NonConformita.GetByUid(fork.EntityUid) is { } nc) state.NonConformita.Elimina(nc, operatorName);
                break;
            case DomainRecordJournalService.ChangeRequestDomain:
                if (state.ChangeRequests.GetAll(includeArchiviate: true).FirstOrDefault(c => c.Uid == fork.EntityUid) is { } cr)
                    state.ChangeRequests.EliminaDefinitivamente(cr, operatorName);
                break;
            default:
                throw new InvalidOperationException("L'eliminazione guidata non è prevista per questo tipo di record.");
        }
    }

    private static string SaveBranch(AppState state, RecordFork fork, string json, string operatorName)
    {
        var entry = new ChangelogEntry
        {
            Data = DateTime.Now, Operatore = operatorName, Campo = "risoluzione conflitto fra postazioni",
            ValoreNuovo = "versione scelta dal Master"
        };
        switch (fork.Domain)
        {
            case DomainRecordJournalService.NonConformitaDomain:
            {
                var chosen = Parse<NonConformita>(json, fork);
                var current = state.NonConformita.GetByUid(fork.EntityUid);
                chosen.RevisioneDati = current?.RevisioneDati ?? chosen.RevisioneDati;
                chosen.Changelog.Add(entry);
                state.NonConformita.Save(chosen, current?.RevisioneDati);
                return EntityStateFingerprint.Compute(chosen);
            }
            case DomainRecordJournalService.ChangeRequestDomain:
            {
                var chosen = Parse<ChangeRequest>(json, fork);
                var current = state.ChangeRequests.GetAll(includeArchiviate: true).FirstOrDefault(c => c.Uid == fork.EntityUid);
                chosen.RevisioneDati = current?.RevisioneDati ?? chosen.RevisioneDati;
                chosen.Changelog.Add(entry);
                state.ChangeRequests.Save(chosen, current?.RevisioneDati);
                return EntityStateFingerprint.Compute(chosen);
            }
            case DomainRecordJournalService.SegnalazioneDomain:
            {
                var chosen = Parse<SegnalazioneDaClassificare>(json, fork);
                var current = state.Segnalazioni.Get(fork.EntityUid);
                chosen.RevisioneDati = current?.RevisioneDati ?? chosen.RevisioneDati;
                state.Segnalazioni.Save(chosen, current?.RevisioneDati);
                return EntityStateFingerprint.Compute(chosen);
            }
            default:
                throw new InvalidOperationException($"Dominio non supportato: {fork.Domain}");
        }
    }

    private static T Parse<T>(string json, RecordFork fork) where T : class
    {
        var value = JsonIo.TryParse<T>(json, out var error)
            ?? throw new InvalidDataException($"Versione del ramo non leggibile: {error}");
        var uid = (Guid?)typeof(T).GetProperty("Uid")?.GetValue(value);
        if (uid != fork.EntityUid) throw new InvalidDataException("La versione del ramo appartiene a un record diverso.");
        return value;
    }
}
