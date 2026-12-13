using System.Security.Cryptography;
using System.Text.Json;

namespace TestLoom.App.Services;

public enum ForeignTransactionOutcome
{
    /// <summary>Il proprietario ha dichiarato nel marker RolledBack/Committed: il marker è solo una cancellazione non sincronizzata.</summary>
    ClosedByOwner,

    /// <summary>Nessuna entry dichiarata risulta modificata rispetto alla before-image: la transazione non ha lasciato mutazioni.</summary>
    AbortedProven,

    /// <summary>Tutte le entry dichiarate sono nello stato finale atteso: dati completi e coerenti anche se la ricevuta non è visibile.</summary>
    AppliedFully,

    /// <summary>Alcune entry sono nello stato finale e altre no, o hanno un contenuto diverso da entrambi: stato misto, serve riconciliazione.</summary>
    Partial,

    /// <summary>Marker senza prove (versioni precedenti): non si può dimostrare nulla sugli esiti.</summary>
    Unproven,

    /// <summary>Stato misto ripristinato da un altro PC con le before-image del marker, dopo aver provato per hash che nessuno aveva toccato i file.</summary>
    RestoredFromBeforeImage
}

/// <summary>
/// Esito del tentativo di ripristino per conto di un proprietario assente. Attempted: almeno un file è stato modificato (se non Restored, va riprovato).
/// Deferred: nessun giudizio definitivo (file/marker modificati da poco o verifica non più valida): il marker NON va messo in quarantena, si riprova al giro successivo.
/// </summary>
public sealed record ForeignRestoreResult(bool Restored, bool Attempted, string Detail, IReadOnlyList<string> RestoredPaths, bool Viable = false, bool Deferred = false);

/// <summary><see cref="DetailKey"/>/<see cref="DetailArgs"/>: chiave di localizzazione e argomenti del dettaglio (additivi): la UI mostra il testo nella
/// lingua corrente; <see cref="Detail"/> (italiano) resta per log, evidenza e note precedenti senza chiave.</summary>
public sealed record ForeignTransactionResolution(
    ForeignTransactionOutcome Outcome,
    string Detail,
    IReadOnlyList<string> AffectedPaths,
    string? DetailKey = null,
    IReadOnlyList<string>? DetailArgs = null);

/// <summary>
/// Risolve una transazione workflow abbandonata (marker con lease scaduto) SENZA il PC proprietario.
///
/// Principio: OneDrive non è un database transazionale e non garantisce che cancellazioni e creazioni dello stesso file arrivino
/// agli altri PC. Un marker residuo non dimostra quindi che la transazione sia a metà: lo dimostrano gli hash dei file toccati,
/// registrati nel marker prima di ogni mutazione. Se tutti i file sono ancora alla before-image, o tutti allo stato finale, lo
/// stato condiviso è coerente e il marker è solo una scoria. Nessun file di dominio viene mai modificato da questa classe.
/// </summary>
public static class ForeignTransactionResolver
{
    public static ForeignTransactionResolution Evaluate(string root, WorkflowTransactionMarker marker)
    {
        if (string.Equals(marker.Phase, "RolledBack", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(marker.Phase, "Committed", StringComparison.OrdinalIgnoreCase))
        {
            return new(ForeignTransactionOutcome.ClosedByOwner,
                $"il proprietario ha chiuso la transazione ({marker.Phase}); il marker è un residuo di sincronizzazione", [],
                "TxDetChiusaDalProprietarioFmt", [marker.Phase ?? ""]);
        }

        if (marker.SchemaVersion < 2 || marker.Entries == null)
            return new(ForeignTransactionOutcome.Unproven, "marker senza prove sugli esiti (versione precedente)", [], "TxDetSenzaProve", []);

        if (marker.Entries.Count == 0)
        {
            return new(ForeignTransactionOutcome.AbortedProven,
                "la transazione non aveva ancora toccato alcun file", [], "TxDetNessunFile", []);
        }

        var atBefore = 0;
        var atFinal = 0;
        var other = new List<string>();
        foreach (var e in marker.Entries)
        {
            var full = ResolveFull(root, e.RelativePath);
            var current = TryHash(full, out var readError);
            if (readError != null)
            {
                other.Add(e.RelativePath);
                continue;
            }

            var matchesBefore = e.Existed ? current == e.BeforeSha256 : current == null;
            var matchesFinal = e.ExpectedAbsent
                ? current == null
                : e.ExpectedSha256 != null && current == e.ExpectedSha256;

            if (matchesBefore && matchesFinal)
            {
                // Entry non distinguibile (contenuto identico): vale per entrambi gli esiti.
                atBefore++;
                atFinal++;
            }
            else if (matchesBefore) atBefore++;
            else if (matchesFinal) atFinal++;
            else other.Add(e.RelativePath);
        }

        var total = marker.Entries.Count;
        if (other.Count == 0 && atBefore == total)
            return new(ForeignTransactionOutcome.AbortedProven, $"{total} file ancora alla versione precedente: nessuna mutazione persistita", [],
                "TxDetAbortedProvenFmt", [total.ToString()]);
        if (other.Count == 0 && atFinal == total)
            return new(ForeignTransactionOutcome.AppliedFully, $"{total} file nello stato finale atteso: transazione applicata per intero", [],
                "TxDetAppliedFullyFmt", [total.ToString()]);

        var affected = marker.Entries.Select(x => x.RelativePath).ToList();
        return new(ForeignTransactionOutcome.Partial,
            $"stato misto: {atBefore} file alla versione precedente, {atFinal} allo stato finale, {other.Count} diversi o illeggibili", affected,
            "TxDetStatoMistoFmt", [atBefore.ToString(), atFinal.ToString(), other.Count.ToString()]);
    }

    /// <summary>
    /// Ripristina lo stato PRECEDENTE di una transazione abbandonata in stato misto (es. Test aggiornato e NC no), con le before-image
    /// pubblicate nel marker dal proprietario. Stesse garanzie del rollback del proprietario, e anzi più strette:
    ///  - si agisce solo se OGNI file è esattamente alla before-image oppure esattamente allo stato finale atteso dal marker: se anche un solo
    ///    file ha un altro contenuto qualcuno lo ha toccato dopo la transazione e non si modifica NULLA;
    ///  - ogni sovrascrittura/cancellazione è condizionata all'hash atteso, riverificato subito prima dello spostamento;
    ///  - la before-image deve avere l'hash dichiarato nel marker; senza immagine (file oltre il limite, marker senza il campo) non si fa nulla;
    ///  - il contenuto che sta per essere sostituito viene copiato in _ditm/quarantine/transactions/&lt;id&gt;.restored prima (mai cancellato alla cieca).
    /// Il chiamante deve aver già dimostrato che la ricevuta è certificata assente e che il marker è scaduto e immutato per la finestra di osservazione.
    /// <paramref name="soloVerifica"/>: valuta soltanto se il ripristino sarebbe possibile (Viable), senza toccare nulla.
    /// <paramref name="ancoraValido"/> viene valutato subito prima di mutare (marker ancora immutato, ricevuta ancora assente).
    /// </summary>
    public static ForeignRestoreResult TryRestoreBeforeImages(DataPaths paths, WorkflowTransactionMarker marker, Func<bool> ancoraValido, bool soloVerifica = false,
        Func<DateTime>? ora = null, TimeSpan? mtimeRecenteMinimo = null)
    {
        if (marker.SchemaVersion < 2 || marker.Entries is not { Count: > 0 })
            return new(false, false, "marker senza prove sugli esiti: ripristino non possibile", []);

        var piano = new List<(WorkflowTransactionMarkerEntry Entry, string Full, string? Current, byte[]? Image)>();
        foreach (var e in marker.Entries)
        {
            var full = ResolveFull(paths.Root, e.RelativePath);
            var current = TryHash(full, out var readError);
            if (readError != null) return new(false, false, $"file non leggibile ({e.RelativePath}): ripristino non possibile", []);

            var matchesBefore = e.Existed ? current != null && Same(current, e.BeforeSha256) : current == null;
            var matchesFinal = e.ExpectedAbsent ? current == null : e.ExpectedSha256 != null && current != null && Same(current, e.ExpectedSha256);
            if (matchesBefore) continue;
            if (!matchesFinal)
                return new(false, false, $"'{e.RelativePath}' ha un contenuto diverso da prima e da dopo la transazione: modificato da altri, nessun ripristino", []);

            byte[]? image = null;
            if (e.Existed)
            {
                if (string.IsNullOrEmpty(e.BeforeImageBase64) || string.IsNullOrWhiteSpace(e.BeforeSha256))
                    return new(false, false, $"before-image di '{e.RelativePath}' non disponibile nel marker: nessun ripristino", []);
                try { image = Convert.FromBase64String(e.BeforeImageBase64); }
                catch (FormatException) { return new(false, false, $"before-image di '{e.RelativePath}' illeggibile: nessun ripristino", []); }
                if (!Same(Convert.ToHexString(SHA256.HashData(image)), e.BeforeSha256))
                    return new(false, false, $"before-image di '{e.RelativePath}' non corrisponde all'hash dichiarato: nessun ripristino", []);
            }
            piano.Add((e, full, current, image));
        }
        if (piano.Count == 0) return new(false, false, "nessun file da ripristinare", []);
        if (soloVerifica) return new(false, false, $"{piano.Count} file ripristinabili con le before-image del marker", [], Viable: true);

        // Un file toccato da pochissimo tempo (sync in corso, utente al lavoro) non si sostituisce: si rinvia, senza mutare nulla.
        bool Recente(string path)
        {
            if (mtimeRecenteMinimo is not TimeSpan soglia) return false;
            try { return File.Exists(path) && (ora?.Invoke() ?? DateTime.UtcNow) - File.GetLastWriteTimeUtc(path) < soglia; }
            catch { return true; }
        }
        foreach (var p in piano)
            if (Recente(p.Full))
                return new(false, false, $"'{p.Entry.RelativePath}' è stato modificato da meno di {mtimeRecenteMinimo!.Value.TotalMinutes:0.#} minuti: ripristino rinviato", [], Deferred: true);
        if (!ancoraValido()) return new(false, false, "il marker o la ricevuta sono cambiati durante la verifica: ripristino rinviato", [], Deferred: true);

        var ripristinati = new List<string>();
        var attempted = false;
        try
        {
            var evidenza = Path.Combine(paths.Root, "_ditm", "quarantine", "transactions", $"{marker.Id:N}.restored");
            for (var i = piano.Count - 1; i >= 0; i--)
            {
                var (e, full, current, image) = piano[i];
                // Ogni mutazione è preceduta dalla riverifica di marker/ricevuta (non solo la prima) e dal controllo di "file toccato da poco".
                if (attempted && (!ancoraValido() || Recente(full)))
                    return new(false, attempted, $"marker, ricevuta o '{e.RelativePath}' cambiati durante il ripristino: interrotto, si riprende al prossimo giro", ripristinati, Deferred: true);
                // Copia di sicurezza del contenuto che verrà sostituito (create-only: un secondo PC non la sovrascrive).
                if (current != null)
                {
                    WorkspaceRootGuard.CreateDirectoryUnderRoot(evidenza);
                    var copia = Path.Combine(evidenza, $"{i:D2}-{Path.GetFileName(full)}");
                    if (!File.Exists(copia))
                    {
                        try
                        {
                            var bytes = JsonIo.ReadAllBytesShared(full);
                            if (!Same(Convert.ToHexString(SHA256.HashData(bytes)), current))
                                return new(false, attempted, $"'{e.RelativePath}' è cambiato durante il ripristino: interrotto", ripristinati);
                            using var fs = new FileStream(copia, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                            fs.Write(bytes); fs.Flush(true);
                        }
                        catch (IOException) when (File.Exists(copia)) { /* già copiato da un altro PC */ }
                    }
                }

                if (image == null)
                {
                    // Il file è stato CREATO dalla transazione e ha ancora l'hash atteso: si elimina esattamente quello.
                    if (!Same(TryHash(full, out _), current)) return new(false, attempted, $"'{e.RelativePath}' è cambiato prima della rimozione: interrotto", ripristinati);
                    attempted = true;
                    File.Delete(full);
                }
                else
                {
                    WorkspaceRootGuard.CreateDirectoryUnderRoot(Path.GetDirectoryName(full)!);
                    var tmp = full + ".restore" + Guid.NewGuid().ToString("N")[..8];
                    try
                    {
                        using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
                        {
                            stream.Write(image);
                            stream.Flush(true);
                        }
                        // Precondizione riverificata subito prima dello spostamento: mai sovrascrivere un hash diverso da quello atteso.
                        if (!Same(TryHash(full, out _), current))
                            return new(false, attempted, $"'{e.RelativePath}' è cambiato prima del ripristino: interrotto", ripristinati);
                        attempted = true;
                        File.Move(tmp, full, overwrite: current != null);
                    }
                    finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
                    var dopo = TryHash(full, out _);
                    if (!Same(dopo, e.BeforeSha256)) return new(false, attempted, $"verifica dopo il ripristino di '{e.RelativePath}' non riuscita", ripristinati);
                }
                ripristinati.Add(e.RelativePath);
                try { JsonIo.DopoScritturaRiuscita?.Invoke(full); } catch { /* registro scritture: informativo */ }
            }
        }
        catch (Exception ex)
        {
            CrashLogService.Registra($"Ripristino per conto del proprietario {marker.Id:N}", ex);
            return new(false, attempted, $"errore durante il ripristino: {ex.Message}", ripristinati);
        }
        return new(true, attempted, $"{ripristinati.Count} file ripristinati alla versione precedente con le before-image del marker", ripristinati);
    }

    /// <summary>
    /// Percorsi relativi delle entry del marker il cui file e' un placeholder OneDrive non ancora scaricato. Finche' ce ne sono, lo stato dei
    /// file non e' valutabile (non "assente", non "diverso"): il chiamante non deve quarantenare ne' ripristinare.
    /// </summary>
    public static IReadOnlyList<string> EntryNonIdratate(DataPaths paths, WorkflowTransactionMarker marker)
    {
        var res = new List<string>();
        foreach (var e in marker.Entries ?? [])
        {
            try { if (CloudPlaceholder.EPlaceholder(ResolveFull(paths.Root, e.RelativePath))) res.Add(e.RelativePath); }
            catch (Exception) { /* percorso non valutabile: non e' una prova di placeholder */ }
        }
        return res;
    }

    private static bool Same(string? a, string? b) => a != null && b != null && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Sposta il marker in _ditm/quarantine/transactions con il verdetto e gli hash osservati, poi lo elimina dalla cartella viva.
    /// L'evidenza non viene mai persa; se non può essere scritta il marker NON viene rimosso.
    /// </summary>
    public static bool Quarantine(DataPaths paths, string markerFile, WorkflowTransactionMarker marker,
        ForeignTransactionResolution resolution, string reason, bool requiresMaster = false)
    {
        try
        {
            var dir = Path.Combine(paths.Root, "_ditm", "quarantine", "transactions");
            WorkspaceRootGuard.CreateDirectoryUnderRoot(dir);   // mai ricreare una radice condivisa sparita (fantasma)
            var device = SafeName(DeviceIdentityService.GetOrCreate());
            var evidence = new
            {
                QuarantinedUtc = DateTime.UtcNow,
                QuarantinedByDevice = device,
                QuarantinedByMachine = Environment.MachineName,
                Reason = reason,
                Outcome = resolution.Outcome.ToString(),
                resolution.Detail,
                resolution.AffectedPaths,
                // Stato misto lasciato visibile perché non ripristinabile (before-image assente/oltre il limite, file modificati da altri):
                // serve un operatore Master. File senza before-image pubblicata nel marker: elencati per la riconciliazione.
                RequiresMaster = requiresMaster,
                PathsWithoutBeforeImage = requiresMaster
                    ? (marker.Entries ?? []).Where(x => x.Existed && string.IsNullOrEmpty(x.BeforeImageBase64)).Select(x => x.RelativePath).ToList()
                    : new List<string>(),
                Marker = marker,
                MarkerFile = Path.GetFileName(markerFile)
            };
            // Nome deterministico per transazione: due PC che risolvono insieme producono UNA sola evidenza (CreateNew).
            var target = Path.Combine(dir, $"{marker.Id:N}.json");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(evidence, JsonIo.Options);
            try
            {
                using var created = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                created.Write(bytes, 0, bytes.Length);
                created.Flush(true);
            }
            catch (IOException) when (File.Exists(target)) { /* un altro PC ha già registrato l'evidenza */ }

            try { File.Delete(markerFile); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }

            ScriviNotaIncidente(paths, marker, resolution, reason, device, requiresMaster);

            DiagnosticTraceService.Registra("Transazione.MarkerRisolto",
                $"id={marker.Id:N}; esito={resolution.Outcome}; motivo={reason}; dettaglio={resolution.Detail}");
            return true;
        }
        catch (Exception ex)
        {
            CrashLogService.Registra($"Quarantena marker transazione {marker.Id:N}", ex);
            return false;
        }
    }

    /// <summary>
    /// Nota di incidente per il PC proprietario del marker (best effort, create-only, mai sovrascritta): dice chi, dove, quando,
    /// l'esito e i passi consigliati. Vive in _ditm/incident-notices/&lt;deviceId&gt;/&lt;id&gt;.json; il proprietario la marca "letta" solo
    /// in locale, nulla viene mai cancellato dal condiviso.
    /// </summary>
    private static void ScriviNotaIncidente(DataPaths paths, WorkflowTransactionMarker marker, ForeignTransactionResolution resolution,
        string reason, string resolverDevice, bool requiresMaster)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(marker.DeviceId)) return;
            var dir = Path.Combine(paths.Root, "_ditm", "incident-notices", SafeName(marker.DeviceId));
            WorkspaceRootGuard.CreateDirectoryUnderRoot(dir);
            var target = Path.Combine(dir, $"{marker.Id:N}.json");
            if (File.Exists(target)) return;
            var nota = new IncidentNoticeFile
            {
                Id = marker.Id,
                DeviceId = marker.DeviceId,
                OperatorName = marker.OperatorName,
                MachineName = string.IsNullOrWhiteSpace(marker.MachineName) ? marker.Device : marker.MachineName,
                StartedUtc = marker.StartedUtc,
                ResolvedUtc = DateTime.UtcNow,
                ResolvedByMachine = Environment.MachineName,
                Outcome = resolution.Outcome.ToString(),
                Detail = resolution.Detail,
                Reason = reason,
                DetailKey = resolution.DetailKey,
                DetailArgs = resolution.DetailArgs?.ToList() ?? new List<string>(),
                RequiresMaster = requiresMaster,
                RecommendedSteps = requiresMaster
                    ? ["KeepOpenUntilQueueEmpty", "DoNotShutDown", "RecoverDraft", "ContactMaster", "ExportDiagnostics"]
                    : ["KeepOpenUntilQueueEmpty", "DoNotShutDown", "RecoverDraft", "ExportDiagnostics"]
            };
            using var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            fs.Write(JsonSerializer.SerializeToUtf8Bytes(nota, JsonIo.Options));
        }
        catch (IOException) { /* gia' scritta da un altro PC o cartella non scrivibile: la nota e' informativa */ }
        catch (Exception ex) { CrashLogService.Registra("Nota di incidente", ex); }
    }

    /// <summary>Impronta grezza di un file (lunghezza + mtime): stabile finché nessuno lo riscrive. Usata per l'osservazione di marker illeggibili.</summary>
    internal static string ImprontaFile(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.Exists ? $"{info.Length}|{info.LastWriteTimeUtc.Ticks}" : "assente";
        }
        catch { return "illeggibile"; }
    }

    /// <summary>
    /// Mette in quarantena un marker che non si riesce a leggere (0 byte, troncato, placeholder non idratato) o senza Id valido, SOLO dopo che il
    /// chiamante ha osservato l'impronta immutata per l'intera finestra. I byte grezzi (anche vuoti) e la ragione vengono scritti per primi in
    /// _ditm/quarantine/transactions (create-only); senza evidenza il marker non viene toccato. Subito prima della delete l'impronta viene
    /// riverificata: un marker riscritto nel frattempo non viene rimosso.
    /// </summary>
    internal static bool QuarantineUnreadableMarker(DataPaths paths, string markerFile, string impronta, string reason)
    {
        try
        {
            // Difesa in profondita': mai alcuna evidenza ne' cancellazione per un placeholder non idratato o una radice non raggiungibile.
            if (SharedWorkflowTransactionGuard.MotivoAttesaMarkerIllegibile(paths, markerFile) != null) return false;
            byte[] raw;
            try { raw = JsonIo.ReadAllBytesShared(markerFile); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
            catch (IOException) { raw = []; }   // non leggibile (placeholder non idratato/contesa): l'evidenza riporta impronta e motivo

            var dir = Path.Combine(paths.Root, "_ditm", "quarantine", "transactions");
            WorkspaceRootGuard.CreateDirectoryUnderRoot(dir);
            var device = SafeName(DeviceIdentityService.GetOrCreate());
            var tag = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(impronta)))[..8];
            var target = Path.Combine(dir, $"unreadable-{SafeName(Path.GetFileName(markerFile))}-{tag}.json");
            var evidence = new
            {
                QuarantinedUtc = DateTime.UtcNow,
                QuarantinedByDevice = device,
                QuarantinedByMachine = Environment.MachineName,
                Reason = reason,
                Outcome = "UnreadableMarker",
                MarkerFile = Path.GetFileName(markerFile),
                Fingerprint = impronta,
                RawLength = raw.Length,
                RawBase64 = Convert.ToBase64String(raw.Length > 64 * 1024 ? raw[..(64 * 1024)] : raw)
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(evidence, JsonIo.Options);
            try
            {
                using var created = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                created.Write(bytes, 0, bytes.Length);
                created.Flush(true);
            }
            catch (IOException) when (File.Exists(target)) { /* un altro PC ha già registrato la stessa evidenza */ }

            // Precondizione: il marker non è cambiato dall'osservazione. Un proprietario che lo riscrive (consegna parziale conclusa) vince.
            if (!string.Equals(ImprontaFile(markerFile), impronta, StringComparison.Ordinal)) return false;
            try { File.Delete(markerFile); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            DiagnosticTraceService.Registra("Transazione.MarkerIllegibileInQuarantena",
                $"file={Path.GetFileName(markerFile)}; impronta={impronta}; motivo={reason}");
            return true;
        }
        catch (Exception ex)
        {
            CrashLogService.Registra($"Quarantena marker illeggibile {Path.GetFileName(markerFile)}", ex);
            return false;
        }
    }

    private static string ResolveFull(string root, string relative)
    {
        if (Path.IsPathRooted(relative)) return relative;
        return Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    /// <summary>Hash del file o null se assente. readError valorizzato se la lettura fallisce per un motivo diverso dall'assenza.</summary>
    private static string? TryHash(string path, out Exception? readError)
    {
        readError = null;
        try
        {
            if (!File.Exists(path)) return null;
            return Convert.ToHexString(SHA256.HashData(JsonIo.ReadAllBytesShared(path)));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            readError = ex;
            return null;
        }
    }

    private static string SafeName(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}

/// <summary>Contenuto di una nota di incidente (additivo, schema 1).</summary>
public sealed class IncidentNoticeFile
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Id { get; set; }
    public string DeviceId { get; set; } = "";
    public string? OperatorName { get; set; }
    public string? MachineName { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime ResolvedUtc { get; set; }
    public string ResolvedByMachine { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Reason { get; set; } = "";
    public List<string> RecommendedSteps { get; set; } = new();

    /// <summary>Chiave di localizzazione del dettaglio e relativi argomenti (additivi): le note senza chiave mostrano <see cref="Detail"/> in italiano.</summary>
    public string? DetailKey { get; set; }
    public List<string> DetailArgs { get; set; } = new();

    /// <summary>True se lo stato misto è rimasto visibile e non ripristinabile automaticamente: serve un operatore Master (additivo).</summary>
    public bool RequiresMaster { get; set; }
}
