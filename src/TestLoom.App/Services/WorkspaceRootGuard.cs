namespace TestLoom.App.Services;

/// <summary>
/// La radice condivisa è cambiata o sparita durante un'operazione (cartella rinominata/spostata, sostituita, disconnessa).
/// È una DirectoryNotFoundException (quindi un IOException): i percorsi esistenti la trattano come radice persa (SharedWriteLossMonitor)
/// e come errore di salvataggio recuperabile (rollback, bozza locale, coda locale persistente). Nessun dato è stato scritto sulla nuova radice.
/// </summary>
public sealed class WorkspaceRootChangedException : DirectoryNotFoundException
{
    public WorkspaceRootChangedException(string message) : base(message) { }
}

/// <summary>Identità della radice condivisa al momento dell'apertura di una transazione.</summary>
internal sealed record WorkspaceRootIdentity(string Root, Guid? WorkspaceId, DateTime CreationUtc);

/// <summary>
/// Protezione contro le "radici fantasma" (RCA D7). Se la cartella condivisa viene rinominata/spostata a metà salvataggio, un semplice
/// Directory.CreateDirectory(parent) la ricrea vuota e la transazione "riesce" su una radice che nessun altro PC vede.
///  - Le radici già aperte da questo processo sono registrate: per un percorso sotto una radice registrata che non esiste più la cartella
///    NON viene ricreata (si lancia <see cref="WorkspaceRootChangedException"/>); una radice nuova nasce solo da DataPaths.EnsureStructure.
///  - Una transazione cattura l'identità della radice (id del workspace se presente + data di creazione della cartella) e la riverifica
///    prima di ogni mutazione, dopo ogni scrittura e prima del commit: una radice diversa dall'originale fa fallire la transazione.
/// </summary>
internal static class WorkspaceRootGuard
{
    /// <summary>Tolleranza sul confronto della data di creazione (fallback usato solo senza id del workspace): su OneDrive/SMB la data
    /// di creazione di una cartella puo' variare di poco (arrotondamenti, sincronizzazione dei metadati) senza che la cartella sia cambiata.</summary>
    internal static readonly TimeSpan CreationTolerance = TimeSpan.FromSeconds(2);
    private static readonly int[] IdReadBackoffMs = { 20, 60, 150 };
    private static readonly object Gate = new();
    private static readonly HashSet<string> Radici = new(StringComparer.OrdinalIgnoreCase);

    private static string Normalizza(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Registra una radice esistente e già stabilita: da ora non viene mai più ricreata implicitamente.</summary>
    public static void Register(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        lock (Gate) Radici.Add(Normalizza(root));
    }

    /// <summary>Radice registrata che contiene <paramref name="path"/> (la più specifica), o null.</summary>
    private static string? RadiceDi(string path)
    {
        var full = Normalizza(path);
        string? best = null;
        lock (Gate)
        {
            foreach (var r in Radici)
            {
                var sotto = full.Equals(r, StringComparison.OrdinalIgnoreCase) ||
                            full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (sotto && (best == null || r.Length > best.Length)) best = r;
            }
        }
        return best;
    }

    /// <summary>Come Directory.CreateDirectory, ma non ricrea mai una radice registrata sparita.</summary>
    public static void CreateDirectoryUnderRoot(string dir)
    {
        if (!Directory.Exists(dir))
        {
            var radice = RadiceDi(dir);
            if (radice != null && !Directory.Exists(radice))
                throw new WorkspaceRootChangedException(
                    $"La cartella condivisa '{radice}' non è più disponibile (rinominata, spostata o disconnessa): nessuna cartella viene creata al suo posto.");
        }
        Directory.CreateDirectory(dir);
    }

    public static WorkspaceRootIdentity Capture(string root)
    {
        var full = Normalizza(root);
        if (!Directory.Exists(full))
            throw new WorkspaceRootChangedException($"La cartella condivisa '{full}' non è disponibile.");
        Register(full);
        // In cattura una lettura inconcludente vale "id non noto": la guardia ripiega allora sulla data di creazione (con tolleranza).
        return new WorkspaceRootIdentity(full, ReadWorkspaceId(full, confirmAbsent: false).Id, Directory.GetCreationTimeUtc(full));
    }

    /// <summary>Controllo economico: la radice esiste ancora ed e' la stessa cartella. Con l'id del workspace noto l'identita' e' l'id
    /// (riletto solo se <paramref name="completo"/>): la data di creazione NON si usa, e' fragile su OneDrive/SMB. Senza id (workspace
    /// mai identificato) si ripiega sulla data di creazione, con tolleranza.</summary>
    public static void Verify(WorkspaceRootIdentity identity, bool completo)
    {
        if (!Directory.Exists(identity.Root))
            throw new WorkspaceRootChangedException(
                $"La cartella condivisa '{identity.Root}' non è più presente allo stesso percorso (rinominata, spostata o disconnessa). Il salvataggio è stato annullato.");
        if (identity.WorkspaceId == null)
        {
            if (!SameCreationTime(identity))
                throw new WorkspaceRootChangedException(
                    $"La cartella condivisa '{identity.Root}' è stata sostituita da un'altra cartella durante il salvataggio. Il salvataggio è stato annullato.");
            return;
        }
        if (!completo) return;
        var (attuale, esito) = ReadWorkspaceId(identity.Root, confirmAbsent: true);
        // Inconcludente (sharing violation persistente, file in consegna parziale): NON e' prova di cambio. Si fallisce solo con
        // un id diverso o con l'id definitivamente assente (file sparito dopo piu' prove: radice sostituita da una priva di identita').
        if (esito == IdRead.Inconclusive) return;
        if (attuale != identity.WorkspaceId)
            throw new WorkspaceRootChangedException(
                $"L'identità della cartella condivisa '{identity.Root}' è cambiata durante il salvataggio. Il salvataggio è stato annullato.");
    }

    private static bool SameCreationTime(WorkspaceRootIdentity identity)
    {
        try { return (Directory.GetCreationTimeUtc(identity.Root) - identity.CreationUtc).Duration() <= CreationTolerance; }
        catch (IOException) { return true; }              // inconcludente: non e' prova di sostituzione
        catch (UnauthorizedAccessException) { return true; }
    }

    internal enum IdRead { Present, Absent, Inconclusive }

    /// <summary>Legge l'id del workspace con ritentativi brevi sugli errori di I/O. Present = id valido; Absent = il file non c'e' (dopo
    /// piu' prove); Inconclusive = errore di I/O persistente o contenuto non ancora valido (consegna parziale).</summary>
    internal static (Guid? Id, IdRead Esito) ReadWorkspaceId(string root, bool confirmAbsent)
    {
        string file;
        try { file = WorkspaceIdentityService.SharedIdFile(new DataPaths(root)); }
        catch (Exception) { return (null, IdRead.Inconclusive); }
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(file))
                {
                    if (!confirmAbsent || attempt >= IdReadBackoffMs.Length) return (null, IdRead.Absent);   // assente anche dopo le ripetizioni
                }
                else
                {
                    using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }   // apribile?
                    var id = WorkspaceIdentityService.TryReadSharedId(new DataPaths(root));
                    return id is Guid g ? (g, IdRead.Present) : (null, IdRead.Inconclusive);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= IdReadBackoffMs.Length) return (null, IdRead.Inconclusive);
            }
            Thread.Sleep(IdReadBackoffMs[attempt]);
        }
    }
}
