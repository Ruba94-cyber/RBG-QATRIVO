using System.Text.Json;

namespace TestLoom.App.Services;

/// <summary>
/// Barriera cross-PC per i commit logici multi-file. WorkflowTransactionService pubblica un marker sotto
/// _ditm/transactions prima della prima mutazione e lo rimuove soltanto dopo commit/rollback. Finché quel
/// marker è visibile, un altro client non deve né scrivere né ricaricare i JSON di dominio: altrimenti può
/// osservare il breve stato intermedio Test aggiornato / NC-CR-Segnalazioni ancora vecchie.
///
/// Lease (review P2.4): il proprietario rinnova il marker con un battito (HeartbeatUtc). Un marker di un altro PC
/// il cui battito è scaduto viene sbloccato SOLO dopo aver verificato il ledger del proprietario: ricevuta presente
/// = commit avvenuto e marker residuo rimosso; ricevuta assente o ledger non verificabile = il marker resta
/// bloccante. Le before-image sono locali al PC proprietario: senza la sua recovery non è sicuro proseguire su uno
/// stato forse incompleto. I marker delle versioni precedenti (senza lease) restano sempre bloccanti.
/// </summary>
public static class SharedWorkflowTransactionGuard
{
    /// <summary>
    /// Backoff brevi (stessi valori di JsonIo) usati prima di dichiarare un marker illeggibile. Su cartella
    /// condivisa il client di sincronizzazione puo' tenere un handle sul .pending.json per frazioni di
    /// secondo: senza retry quella contesa transitoria congelava l'intero workspace fino al giro di refresh
    /// successivo, e potenzialmente all'infinito se la contesa si ripresentava ogni volta.
    /// </summary>
    private static readonly int[] MarkerReadRetryDelaysMs = [75, 225];

    public static bool CanReadConsistently(DataPaths paths, out string message) =>
        CanReadConsistently(paths, out message, out _);

    /// <summary>
    /// Come sopra; <paramref name="salvataggioDiQuestaApp"/> e' vero se l'UNICO blocco e' un salvataggio ancora in corso in questo processo
    /// (visto da un altro thread): la fotografia non va letta ora, ma il workspace non e' in sola lettura. Un marker di un altro PC prevale sempre.
    /// </summary>
    public static bool CanReadConsistently(DataPaths paths, out string message, out bool salvataggioDiQuestaApp)
    {
        // Lettura: un marker scaduto ma confermato dal ledger non blocca, però il marker non viene rimosso qui.
        var blocking = FindBlocking(paths, WorkflowTransactionService.ActiveId, rimuoviScaduti: false);
        message = blocking.Message;
        salvataggioDiQuestaApp = blocking.SalvataggioDiQuestaApp;
        return !blocking.Blocked;
    }

    /// <summary>
    /// Come <see cref="CanReadConsistently"/> ma per decidere se si può SCRIVERE senza effetti collaterali (nessuna quarantena/rimozione):
    /// un marker illeggibile o senza Id blocca (fail-closed) finché la scrittura vera non lo mette in quarantena con evidenza.
    /// </summary>
    public static bool CanWriteConsistently(DataPaths paths, out string message)
    {
        var blocking = FindBlocking(paths, WorkflowTransactionService.ActiveId, rimuoviScaduti: false, bloccaIllegibili: true);
        message = blocking.Message;
        return !blocking.Blocked;
    }

    public static void EnsureNoBlockingTransaction(DataPaths paths, string operation, Guid? ignoreId = null)
    {
        var blocking = FindBlocking(paths, ignoreId ?? WorkflowTransactionService.ActiveId, rimuoviScaduti: true);
        if (!blocking.Blocked) return;
        throw new IOException($"{operation} bloccata: {blocking.Message}");
    }

    /// <summary>
    /// Recovery is allowed to ignore its own marker only after the owner's lease has expired. A second
    /// process can encounter the same transaction directory while the owner is still applying writes;
    /// process-local active-transaction state cannot identify that case.
    /// </summary>
    public static void EnsureRecoveryMarkerNotLive(DataPaths paths, Guid transactionId, string? transactionDeviceId)
    {
        var markerPath = Path.Combine(paths.Root, "_ditm", "transactions", $"{transactionId:N}.pending.json");
        var lettura = ReadMarker(markerPath);
        if (lettura.Vanished) return;
        if (!lettura.Ok || lettura.Marker == null || lettura.Marker.Id == Guid.Empty)
        {
            // Marker illeggibile/senza Id: non è la prova di un proprietario vivo. Dopo l'osservazione monotona viene messo in quarantena con
            // evidenza (review fix #3) e la recovery può proseguire; prima di allora resta fail-closed.
            var motivoIllegibile = lettura.Ok ? "il marker condiviso non ha un Id valido" : lettura.Message;
            if (RisolviMarkerIllegibile(paths, markerPath, motivoIllegibile)) return;
            throw new IOException($"Recovery transazione workflow bloccata: {motivoIllegibile}");
        }

        var marker = lettura.Marker;
        if (marker.Id != transactionId)
            throw new IOException("Recovery transazione workflow bloccata: il marker condiviso non corrisponde alla transazione da recuperare.");

        var identityLease = marker.HeartbeatUtc.HasValue || marker.LeaseSeconds.HasValue;
        if (transactionDeviceId != null && identityLease && string.IsNullOrWhiteSpace(marker.DeviceId))
            throw new IOException("Recovery transazione workflow bloccata: identità del marker condiviso incompleta.");
        if (transactionDeviceId != null && !string.IsNullOrWhiteSpace(marker.DeviceId) &&
            !marker.DeviceId.Equals(transactionDeviceId, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Recovery transazione workflow bloccata: il marker appartiene a un dispositivo diverso dal manifest.");

        if (MarkerScaduto(marker)) return;

        var device = string.IsNullOrWhiteSpace(marker.Device) ? "device sconosciuto" : marker.Device;
        var description = string.IsNullOrWhiteSpace(marker.Description) ? "salvataggio workflow" : marker.Description;
        throw new IOException(
            $"Recovery transazione workflow bloccata: il marker della transazione è ancora attivo (device {device}, " +
            $"avviato {marker.StartedUtc.ToLocalTime():g}, {description}). Nessun dato viene ripristinato finché il proprietario non completa il commit.");
    }

    private static BarrierResult FindBlocking(DataPaths paths, Guid? ignoreId, bool rimuoviScaduti, bool bloccaIllegibili = false)
    {
        try
        {
            var dir = Path.Combine(paths.Root, "_ditm", "transactions");
            if (!Directory.Exists(dir)) return BarrierResult.Clear;

            var proprioInCorso = BarrierResult.Clear;
            var ignoreName = ignoreId.HasValue ? $"{ignoreId.Value:N}.pending.json" : null;
            foreach (var file in Directory.EnumerateFiles(dir, "*.pending.json", SearchOption.TopDirectoryOnly)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (ignoreName != null && Path.GetFileName(file).Equals(ignoreName, StringComparison.OrdinalIgnoreCase))
                    continue;

                // La LETTURA ritenta solo la contesa di I/O e non è mai bloccata da un marker illeggibile (review fix #3): serve solo a
                // dichiarare "ci sono scritture in corso", e un file vuoto/troncato/non idratato non lo dimostra.
                var lettura = ReadMarker(file, ritentaAncheContenuto: rimuoviScaduti || bloccaIllegibili);
                if (lettura.Vanished)
                {
                    // Il marker è sparito tra l'enumerazione e la lettura: il commit/recovery proprietario
                    // lo ha rimosso. Nessun marker = nessuna barriera, non è una condizione di errore.
                    continue;
                }
                var marker = lettura.Marker;
                if (!lettura.Ok || marker == null || marker.Id == Guid.Empty)
                {
                    if (!rimuoviScaduti && !bloccaIllegibili) continue;
                    // Valutazione di scrittura senza effetti: un segnaposto illeggibile oltre il timeout non blocca (vedi MarkerPlaceholderOltreTimeout).
                    if (!rimuoviScaduti && CloudPlaceholder.EPlaceholder(file) && MarkerPlaceholderOltreTimeout(paths, file)) continue;
                    var messaggioIllegibile = !lettura.Ok
                        ? lettura.Message
                        : string.Format(LocalizationService.Instance.Traduci("TxMarkerNonValidoFmt"), Path.GetFileName(file));
                    if (!rimuoviScaduti) return new BarrierResult(true, messaggioIllegibile);   // solo valutazione: nessun effetto collaterale
                    // SCRITTURA: un marker che resta illeggibile e IMMUTATO (lunghezza+mtime) per tutta la finestra di osservazione monotona
                    // viene messo in quarantena con evidenza (mai cancellato senza evidenza); prima di allora blocca come prima.
                    if (RisolviMarkerIllegibile(paths, file, messaggioIllegibile)) continue;
                    var attesaIdratazione = MotivoAttesaMarkerIllegibile(paths, file);
                    return new BarrierResult(true, attesaIdratazione == null ? messaggioIllegibile
                        : messaggioIllegibile + " " + attesaIdratazione);
                }

                if (ignoreId.HasValue && marker.Id == ignoreId.Value) continue;

                if (MarkerScaduto(marker) || MarkerSuperatoDaOsservazione(file, marker))
                {
                    // LETTURA: un marker il cui proprietario non dà più segni di vita NON deve mai congelare la visualizzazione né il
                    // refresh (dati, login, elenco Test). Lo stato condiviso resta leggibile (i JSON di dominio sono sempre integri dal
                    // 6.4.2); la risoluzione e l'eventuale blocco riguardano solo le SCRITTURE, che in attesa finiscono nella coda locale.
                    // Il blocco di lettura resta soltanto per un marker VIVO (battito recente), cioè per la breve finestra di commit.
                    if (!rimuoviScaduti) continue;

                    var esito = WorkflowCommitLedgerService.VerificaRicevuta(paths, marker.DeviceId, marker.Id, out var dettaglio, marker.StartedUtc);
                    if (esito == EsitoRicevutaCommit.Committed)
                    {
                        // Il proprietario ha pubblicato la ricevuta ed è caduto prima di rimuovere il marker: il commit è avvenuto e il
                        // marker è solo residuo. La rimozione avviene nei percorsi di scrittura, non in quelli di sola lettura.
                        if (!rimuoviScaduti) continue;
                        try
                        {
                            File.Delete(file);
                            continue;
                        }
                        catch (Exception ex)
                        {
                            CrashLogService.Registra($"Rimozione marker scaduto {Path.GetFileName(file)}", ex);
                            return new BarrierResult(true,
                                MessaggioMarkerScaduto(marker, LocalizationService.Instance.Traduci("TxMarkerNonRimovibile")));
                        }
                    }

                    var proprietarioLocale = !string.IsNullOrWhiteSpace(marker.DeviceId) &&
                        marker.DeviceId.Equals(DeviceIdentityService.GetOrCreate(), StringComparison.OrdinalIgnoreCase);
                    var recoveryLocaleDisponibile = proprietarioLocale &&
                        WorkflowTransactionService.HasPublishedTransaction(paths.Root, marker.Id);

                    if (esito == EsitoRicevutaCommit.AssenteCertificata && proprietarioLocale && !recoveryLocaleDisponibile)
                    {
                        try
                        {
                            // Preparazione abbandonata prima di qualunque mutazione: la dimostra il solo proprietario.
                            if (WorkflowTransactionService.CleanupUnpublishedPreparation(
                                    paths, marker.Id, marker.DeviceId, delete: rimuoviScaduti))
                            {
                                if (rimuoviScaduti) File.Delete(file);
                                continue;
                            }
                        }
                        catch (Exception ex)
                        {
                            CrashLogService.Registra($"Verifica preparazione marker {Path.GetFileName(file)}", ex);
                        }
                    }

                    // Un marker proprio con directory tx-* ancora presente è di competenza di RecoverPending (before-image locali).
                    if (!recoveryLocaleDisponibile)
                    {
                        var risoluzione = ForeignTransactionResolver.Evaluate(paths.Root, marker);
                        // File coinvolti non ancora scaricati da OneDrive (placeholder) o radice irraggiungibile: nessuna risoluzione distruttiva
                        // (la cancellazione del marker si propagherebbe al cloud). Si attende e si segnala.
                        if (rimuoviScaduti && risoluzione.Outcome != ForeignTransactionOutcome.ClosedByOwner)
                        {
                            var nonIdratati = ForeignTransactionResolver.EntryNonIdratate(paths, marker);
                            if (nonIdratati.Count > 0 || !RadiceRaggiungibile(paths))
                            {
                                DiagnosticTraceService.Registra("Transazione.AttesaIdratazione", $"id={marker.Id:N}; file non scaricati={nonIdratati.Count}");
                                return new BarrierResult(true, MessaggioMarkerScaduto(marker,
                                    LocalizationService.Instance.Traduci("TxMarkerAttesaIdratazione")));
                            }
                        }
                        // ClosedByOwner è una dichiarazione del proprietario stesso: valida subito. AbortedProven/AppliedFully sono prove
                        // sullo stato dei file, ma un proprietario VIVO e lento (o visto con un orologio sfasato) è indistinguibile da uno
                        // morto finché il marker cambia: serve quindi che resti immutato per una finestra di osservazione monotona.
                        var sicura = risoluzione.Outcome == ForeignTransactionOutcome.ClosedByOwner;
                        var graziaScaduta = false;
                        if (!sicura)
                        {
                            // Senza prova sugli esiti non si sblocca mai sull'età assoluta: serve che il marker resti IMMUTATO per tutta la
                            // finestra di osservazione monotona locale (insensibile a clock skew) e che il ledger sia leggibile.
                            var conProva = risoluzione.Outcome is ForeignTransactionOutcome.AbortedProven or ForeignTransactionOutcome.AppliedFully;
                            var grazia = conProva ? GraziaConProva
                                : esito == EsitoRicevutaCommit.AssenteCertificata ? GraziaProvaMancante : GraziaLedgerNonVisibile;
                            // Stato misto ripristinabile con le before-image del marker: la finestra è più lunga, perché ripristinare
                            // sovrascrive file. Un ledger o dei file in ritardo di sincronizzazione (proprietario che ha davvero
                            // committato) non devono mai essere scambiati per un proprietario perso.
                            if (risoluzione.Outcome == ForeignTransactionOutcome.Partial && esito == EsitoRicevutaCommit.AssenteCertificata &&
                                ForeignTransactionResolver.TryRestoreBeforeImages(paths, marker, () => true, soloVerifica: true).Viable)
                                grazia = GraziaRipristinoBeforeImage;
                            graziaScaduta = Osservatore.EScaduto(file + "#esito", Impronta(file, marker), grazia);
                        }

                        if (sicura || graziaScaduta)
                        {
                            if (!rimuoviScaduti) continue;
                            var motivo = sicura ? "prova" : "osservazione-immutata";

                            // Stato misto (es. Test aggiornato, NC no) con ricevuta CERTIFICATAMENTE assente e marker immutato per tutta la
                            // finestra di osservazione: il proprietario non torna e la coppia non deve restare a metà. Si ripristina la
                            // before-image pubblicata nel marker, solo se gli hash provano che nessuno ha toccato i file dopo la transazione.
                            var serveMaster = false;
                            if (!sicura && risoluzione.Outcome == ForeignTransactionOutcome.Partial && esito == EsitoRicevutaCommit.AssenteCertificata)
                            {
                                var fattibile = ForeignTransactionResolver.TryRestoreBeforeImages(paths, marker, () => true, soloVerifica: true).Viable;
                                if (fattibile)
                                {
                                    // Review fix #6: il ledger "AssenteCertificata" e lo stato dei file sono visti attraverso la copia locale di
                                    // OneDrive, che può essere ferma. Ripristinare = sovrascrivere file: serve la prova di una vista fresca
                                    // (nessun caricamento pendente + handshake recente); altrimenti non si tocca nulla e si attende.
                                    var attesaSync = ProvaSincronizzazione(paths, marker);
                                    if (attesaSync != null)
                                        return new BarrierResult(true, MessaggioMarkerScaduto(marker,
                                            string.Format(LocalizationService.Instance.Traduci("TxRinvioSyncFmt"), attesaSync)));
                                    if (MtimeRecente(file))
                                        return new BarrierResult(true, MessaggioMarkerScaduto(marker,
                                            string.Format(LocalizationService.Instance.Traduci("TxRinvioMarkerRecenteFmt"), MtimeRecenteMinimo.TotalMinutes.ToString("0.#"))));
                                }

                                var rip = ForeignTransactionResolver.TryRestoreBeforeImages(paths, marker, () => AncoraValido(paths, file, marker),
                                    ora: OraUtc, mtimeRecenteMinimo: MtimeRecenteMinimo);
                                if (rip.Restored)
                                {
                                    risoluzione = new ForeignTransactionResolution(ForeignTransactionOutcome.RestoredFromBeforeImage,
                                        rip.Detail, rip.RestoredPaths, "TxDetRipristinatiFmt", [rip.RestoredPaths.Count.ToString()]);
                                    motivo = "ripristino-before-image";
                                }
                                else if (rip.Attempted || rip.Deferred)
                                {
                                    // Ripristino interrotto o rinviato (file/marker modificati da poco, verifica non più valida): il marker resta e
                                    // blocca; il prossimo giro riprende (le operazioni sono idempotenti e ogni file è riverificato per hash).
                                    return new BarrierResult(true, MessaggioMarkerScaduto(marker, rip.Detail));
                                }
                                else
                                {
                                    DiagnosticTraceService.Registra("Transazione.RipristinoNonPossibile", $"id={marker.Id:N}; {rip.Detail}");
                                    // Review fix #17: lo stato misto resta visibile e non può essere ripristinato da qui (es. before-image oltre il
                                    // limite di dimensione): l'evidenza e la nota di incidente dicono che serve un operatore Master.
                                    serveMaster = true;
                                    risoluzione = risoluzione with
                                    {
                                        Detail = risoluzione.Detail + "; stato misto NON ripristinato automaticamente (" + rip.Detail +
                                                 "): serve un operatore Master per riconciliare i file elencati",
                                        DetailKey = "TxDetNonRipristinabileMaster",
                                        DetailArgs = []
                                    };
                                }
                            }
                            if (ForeignTransactionResolver.Quarantine(paths, file, marker, risoluzione, motivo, serveMaster)) continue;
                            return new BarrierResult(true,
                                MessaggioMarkerScaduto(marker, LocalizationService.Instance.Traduci("TxMarkerNonRimovibile")));
                        }
                    }

                    var motivoBlocco = esito == EsitoRicevutaCommit.AssenteCertificata
                        ? LocalizationService.Instance.Traduci("TxMotivoRicevutaAssente")
                        : dettaglio ?? LocalizationService.Instance.Traduci("TxLedgerIncoerente");
                    return new BarrierResult(true, MessaggioMarkerScaduto(marker, motivoBlocco));
                }

                var attivo = new BarrierResult(true, MessaggioMarkerAttivo(marker));
                if (!rimuoviScaduti && !bloccaIllegibili && ProprietarioLocaleAttivo(marker))
                {
                    // Lettura: un salvataggio di questa app blocca, ma si cerca ancora se c'e' anche quello di un altro PC (che prevale).
                    proprioInCorso = attivo with { SalvataggioDiQuestaApp = true };
                    continue;
                }
                // Lettura: il commit elimina il marker PRIMA di dichiarare chiusa la transazione. Se nel frattempo e' sparito non blocca piu'.
                if (!rimuoviScaduti && !bloccaIllegibili && !File.Exists(file)) continue;
                return attivo;
            }

            return proprioInCorso;
        }
        catch (Exception ex)
        {
            // Anche non riuscire a verificare la directory dei marker è una condizione di safety, non un
            // permesso implicito a procedere.
            return new BarrierResult(true,
                string.Format(LocalizationService.Instance.Traduci("TxVerificaNonPossibileFmt"), ex.Message));
        }
    }

    // ------------------------------------------------------------------ azione guidata Master: ripristina transazione abbandonata

    /// <summary>Esito dell'azione guidata. <see cref="Messaggio"/> e' localizzato (UI); <see cref="DettaglioInterno"/> e' italiano (log/audit).</summary>
    /// <remarks>
    /// <see cref="RichiedeConferma"/>: il marker e' fermo da meno di <see cref="EtaMinimaMarkerSenzaConferma"/>; nulla e' stato toccato e il pannello deve
    /// mostrare <see cref="Messaggio"/> (eta', operatore, PC) e chiedere una conferma esplicita prima di richiamare con <c>confermaMarkerRecente: true</c>.
    /// </remarks>
    public sealed record RipristinoAbbandonatoResult(bool Eseguito, string Messaggio, string DettaglioInterno, IReadOnlyList<string> File)
    {
        public bool RichiedeConferma { get; init; }
    }

    /// <summary>Sotto questa eta' (ultimo segno di vita / ultima modifica del marker) l'azione del Master richiede una conferma esplicita (fix D2).</summary>
    internal static TimeSpan EtaMinimaMarkerSenzaConferma { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Marker con lease scaduto elencati per l'azione guidata, con il verdetto sullo stato dei file (sola lettura, nessun effetto collaterale).</summary>
    public static IReadOnlyList<AbandonedTransactionInfo> ElencaTransazioniAbbandonate(DataPaths paths)
    {
        var res = new List<AbandonedTransactionInfo>();
        try
        {
            var dir = Path.Combine(paths.Root, "_ditm", "transactions");
            if (!Directory.Exists(dir)) return res;
            foreach (var file in Directory.EnumerateFiles(dir, "*.pending.json", SearchOption.TopDirectoryOnly).Take(50))
            {
                var lettura = ReadMarker(file, ritentaAncheContenuto: false);
                if (!lettura.Ok || lettura.Marker is not { } m || m.Id == Guid.Empty) continue;
                if (!MarkerScaduto(m) || ProprietarioLocaleAttivo(m)) continue;
                var ris = ForeignTransactionResolver.Evaluate(paths.Root, m);
                res.Add(new AbandonedTransactionInfo(m.Id, m.Device, m.OperatorName ?? "", m.Description, m.StartedUtc, m.HeartbeatUtc, ris.Outcome.ToString(), ris.Detail));
            }
        }
        catch (Exception ex) { CrashLogService.Registra("Elenco transazioni abbandonate", ex); }
        return res;
    }

    /// <summary>
    /// Azione ESPLICITA del Master per una transazione abbandonata, senza attendere le soglie automatiche (45 min / 12 h) ma SENZA mai forzare:
    /// marker leggibile e con lease scaduto (mai una transazione viva, nemmeno di un'altra istanza di questo PC), ricevuta nel ledger
    /// certificata assente, nessun upload pendente. Stato dei file provato per hash: ancora alla before-image/finale = marker chiuso in
    /// quarantena con evidenza; stato misto = ripristino con le before-image del marker solo se ogni hash combacia, altrimenti nulla viene toccato.
    /// </summary>
    public static RipristinoAbbandonatoResult RipristinaTransazioneAbbandonata(DataPaths paths, Guid id, string operatore, bool confermaMarkerRecente = false)
    {
        static string L(string k) => LocalizationService.Instance.Traduci(k);
        static RipristinoAbbandonatoResult No(string chiave, string interno, params object[] args) =>
            new(false, args.Length == 0 ? L(chiave) : string.Format(L(chiave), args), interno, []);
        try
        {
            var file = Path.Combine(paths.Root, "_ditm", "transactions", $"{id:N}.pending.json");
            var lettura = ReadMarker(file);
            if (lettura.Vanished) return No("TxRipNonPresente", "marker assente");
            if (!lettura.Ok || lettura.Marker == null || lettura.Marker.Id != id)
                return No("TxRipMarkerNonLeggibile", "marker non leggibile o con Id diverso");
            var marker = lettura.Marker;
            if (ProprietarioLocaleAttivo(marker) || !MarkerScaduto(marker))
                return No("TxRipMarkerVivo", "marker ancora vivo: mai forzato");
            if (!RadiceRaggiungibile(paths)) return No("TxRadiceNonRaggiungibile", "radice non raggiungibile");
            if (CloudPlaceholder.EPlaceholder(file) || ForeignTransactionResolver.EntryNonIdratate(paths, marker).Count > 0)
                return No("TxMarkerAttesaIdratazione", "file non ancora scaricati da OneDrive");
            var syncNonFerma = StorageHealthService.MotivoSincronizzazioneNonFerma(paths.Root);
            if (syncNonFerma != null) return No("TxRipSyncNonFerma", "sincronizzazione non ferma: " + syncNonFerma, syncNonFerma);
            // Fix D2: stessi controlli del percorso automatico. Il Master accorcia le ATTESE di tempo, non le prove: la copia locale di OneDrive
            // deve essere dimostrabilmente fresca (nessun caricamento pendente, handshake recente o soglie di eta' con stato locale sano) e
            // il marker non deve essere stato toccato da pochissimo (stesso rinvio dell'automatico).
            var attesaSync = ProvaSincronizzazione(paths, marker);
            if (attesaSync != null) return No("TxRipSyncNonFerma", "sincronizzazione non provata fresca: " + attesaSync, attesaSync);
            if (MtimeRecente(file))
                return No("TxRinvioMarkerRecenteFmt", "marker modificato da pochi minuti: rinviato", MtimeRecenteMinimo.TotalMinutes.ToString("0.#"));
            var etaMarker = EtaMarker(file, marker);
            if (etaMarker < EtaMinimaMarkerSenzaConferma && !confermaMarkerRecente)
            {
                var minuti = Math.Max(0, etaMarker.TotalMinutes).ToString("0.#");
                var op = string.IsNullOrWhiteSpace(marker.OperatorName) ? L("TxSconosciuto") : marker.OperatorName;
                var pc = string.IsNullOrWhiteSpace(marker.Device) ? L("TxSconosciuto") : marker.Device;
                return new(false, string.Format(L("TxRipConfermaMarkerRecenteFmt"), minuti, op, pc),
                    $"conferma esplicita richiesta: marker fermo da {minuti} min (operatore {op}, PC {pc})", [])
                { RichiedeConferma = true };
            }

            var ricevuta = WorkflowCommitLedgerService.VerificaRicevuta(paths, marker.DeviceId, marker.Id, out var dettaglioRicevuta, marker.StartedUtc);
            var risoluzione = ForeignTransactionResolver.Evaluate(paths.Root, marker);
            var motivo = "ripristino-guidato-master:" + (string.IsNullOrWhiteSpace(operatore) ? "?" : operatore) +
                         (etaMarker < EtaMinimaMarkerSenzaConferma ? $":confermato-marker-recente({etaMarker.TotalMinutes:0.#}min)" : "");

            if (ricevuta == EsitoRicevutaCommit.Committed)
            {
                // Commit avvenuto: il marker e' solo un residuo. Chiuso con evidenza, nessun dato toccato.
                var chiuso = new ForeignTransactionResolution(ForeignTransactionOutcome.ClosedByOwner, "ricevuta di commit presente nel ledger: marker residuo",
                    [], "TxDetRicevutaPresente", []);
                return ForeignTransactionResolver.Quarantine(paths, file, marker, chiuso, motivo)
                    ? new(true, L("TxRipChiuso"), "marker residuo chiuso (commit confermato dal ledger)", [])
                    : No("TxMarkerNonRimovibile", "quarantena non riuscita");
            }
            if (ricevuta != EsitoRicevutaCommit.AssenteCertificata)
                return No("TxRipRicevutaNonCertificata", "ricevuta non certificata assente: " + (dettaglioRicevuta ?? ""));

            switch (risoluzione.Outcome)
            {
                case ForeignTransactionOutcome.ClosedByOwner:
                case ForeignTransactionOutcome.AbortedProven:
                case ForeignTransactionOutcome.AppliedFully:
                    return ForeignTransactionResolver.Quarantine(paths, file, marker, risoluzione, motivo)
                        ? new(true, L("TxRipChiuso"), $"marker chiuso con evidenza ({risoluzione.Outcome}): {risoluzione.Detail}", [])
                        : No("TxMarkerNonRimovibile", "quarantena non riuscita");

                case ForeignTransactionOutcome.Partial:
                    var rip = ForeignTransactionResolver.TryRestoreBeforeImages(paths, marker, () => AncoraValido(paths, file, marker),
                        ora: OraUtc, mtimeRecenteMinimo: MtimeRecenteMinimo);
                    if (rip.Restored)
                    {
                        var ripristinata = new ForeignTransactionResolution(ForeignTransactionOutcome.RestoredFromBeforeImage, rip.Detail, rip.RestoredPaths,
                            "TxDetRipristinatiFmt", [rip.RestoredPaths.Count.ToString()]);
                        var chiusa = ForeignTransactionResolver.Quarantine(paths, file, marker, ripristinata, motivo);
                        return new(true, string.Format(L("TxRipRipristinatoFmt"), rip.RestoredPaths.Count), $"{rip.Detail}; marker chiuso={chiusa}", rip.RestoredPaths);
                    }
                    return new(false, string.Format(L("TxRipNonPossibileFmt"), rip.Detail), "ripristino non eseguito: " + rip.Detail, rip.RestoredPaths);

                default:
                    return No("TxRipSenzaProve", "marker senza prove sugli esiti: nessuna azione automatica");
            }
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Ripristino guidato transazione abbandonata", ex);
            return new(false, string.Format(LocalizationService.Instance.Traduci("TxRipErroreFmt"), ex.Message), "errore: " + ex.Message, []);
        }
    }

    /// <summary>Eta' del marker: la piu' piccola fra il tempo dall'ultimo battito (o avvio) e quello dall'ultima modifica del file.</summary>
    private static TimeSpan EtaMarker(string file, WorkflowTransactionMarker marker)
    {
        var ora = OraUtc();
        var daBattito = ora - (marker.HeartbeatUtc ?? marker.StartedUtc);
        TimeSpan daMtime;
        try { daMtime = ora - File.GetLastWriteTimeUtc(file); }
        catch (Exception) { daMtime = TimeSpan.Zero; }
        return daBattito < daMtime ? daBattito : daMtime;
    }

    /// <summary>Subito prima di ripristinare: il marker è ancora identico a quello valutato e la ricevuta è ancora certificata assente.</summary>
    private static bool AncoraValido(DataPaths paths, string file, WorkflowTransactionMarker marker)
    {
        var rilettura = ReadMarker(file);
        if (!rilettura.Ok || rilettura.Marker == null || Impronta(file, rilettura.Marker) != Impronta(file, marker)) return false;
        if (MtimeRecente(file)) return false;
        return WorkflowCommitLedgerService.VerificaRicevuta(paths, marker.DeviceId, marker.Id, out _, marker.StartedUtc)
               == EsitoRicevutaCommit.AssenteCertificata;
    }

    /// <summary>
    /// Un marker con lease è scaduto quando il suo ultimo battito è più vecchio della durata dichiarata. Un marker senza lease
    /// (versioni precedenti) non scade mai e resta bloccante, come prima.
    /// </summary>
    private static bool MarkerScaduto(WorkflowTransactionMarker marker)
    {
        if (marker.HeartbeatUtc is DateTime battito && marker.LeaseSeconds is int durata &&
            OraUtc() - battito > TimeSpan.FromSeconds(durata))
            return true;

        // Review fix #1: limite ASSOLUTO sull'età della transazione, a prescindere dal battito. Un battito che non si ferma mai (rollback
        // incompleto, processo vivo ma bloccato) non può tenere vivo il marker per sempre e congelare tutti i PC. Misurato sulla linea del tempo
        // del proprietario (ultimo battito - avvio), quindi insensibile a clock skew tra PC. Fa eccezione solo il processo proprietario locale
        // con la transazione ancora in corso in questo processo (_attive): lì il battito è dimostrabilmente vivo.
        if (marker.HeartbeatUtc is DateTime hb && hb - marker.StartedUtc > MarkerMaxAge && !ProprietarioLocaleAttivo(marker) &&
            !StessoPcConBattitoFresco(marker))
            return true;
        return false;
    }

    private static bool ProprietarioLocaleAttivo(WorkflowTransactionMarker marker) =>
        marker.Id != Guid.Empty && WorkflowTransactionService.IsLiveLocally(marker.Id) &&
        !string.IsNullOrWhiteSpace(marker.DeviceId) &&
        marker.DeviceId.Equals(DeviceIdentityService.GetOrCreate(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Una SECONDA istanza dello stesso PC (stesso DeviceId, p.es. sessione RDP) non ha la transazione in _attive, ma se il battito e' fresco
    /// (entro il lease) la transazione e' dimostrabilmente viva: il limite assoluto non si applica e il marker non e' "scaduto".
    /// </summary>
    internal static bool StessoPcConBattitoFresco(WorkflowTransactionMarker marker)
    {
        if (string.IsNullOrWhiteSpace(marker.DeviceId) ||
            !marker.DeviceId.Equals(DeviceIdentityService.GetOrCreate(), StringComparison.OrdinalIgnoreCase)) return false;
        return marker.HeartbeatUtc is DateTime battito && marker.LeaseSeconds is int durata &&
               OraUtc() - battito <= TimeSpan.FromSeconds(durata);
    }

    /// <summary>Età massima di una transazione workflow (avvio -> ultimo battito) oltre la quale il marker non conta più come vivo (fix #1).</summary>
    internal static TimeSpan MarkerMaxAge { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Marker illeggibile / senza Id, immutato (lunghezza+mtime) da questo tempo di osservazione monotona: quarantena con evidenza (fix #3). Oltre 1,5 lease (4,5 min).</summary>
    internal static TimeSpan GraziaMarkerIllegibile { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Marker o file modificati da meno di questo tempo non vengono sostituiti dal ripristino per conto di un altro PC (fix #6).</summary>
    internal static TimeSpan MtimeRecenteMinimo { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Prova che la copia locale di OneDrive non è ferma (fix #6). Restituisce null se fresca, altrimenti il motivo per cui NON ripristinare ora.
    /// Sostituibile nei test.
    /// </summary>
    internal static Func<DataPaths, WorkflowTransactionMarker, string?> ProvaSincronizzazione { get; set; } = ProvaSincronizzazionePredefinita;

    /// <summary>Handshake riuscito entro questo tempo = vista locale fresca (le altre postazioni attive hanno confermato il nostro ultimo impulso).</summary>
    internal static TimeSpan HandshakeMaxEta { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Senza altre postazioni attive l'handshake non può confermare nulla: un marker abbandonato da così tanto tempo, con nessun caricamento
    /// pendente, non può più essere "in ritardo di sincronizzazione" di un file. Evita l'attesa infinita con un solo altro PC perso.
    /// </summary>
    internal static TimeSpan EtaMarkerSenzaHandshake { get; set; } = TimeSpan.FromHours(12);

    /// <summary>
    /// Soglia ridotta quando NESSUN altro PC e' attivo (handshake fresco con Attive == 0) e non c'e' alcun upload pendente: l'handshake non
    /// potra' mai arrivare e le scritture non devono restare bloccate 12 h per un solo PC perso. Resta sempre disponibile al Master
    /// l'azione guidata "ripristina transazione abbandonata" (con audit e verifica hash).
    /// </summary>
    internal static TimeSpan EtaMarkerSenzaAltriPeer { get; set; } = TimeSpan.FromMinutes(45);

    /// <summary>Vero se l'ultimo handshake, recente, non ha trovato nessun altro PC attivo.</summary>
    internal static bool NessunAltroPeerAttivo() =>
        SyncHandshake.UltimoReport is { } report && SyncHandshake.UltimoReportUtc is DateTime quando &&
        report.Attive == 0 && OraUtc() - quando <= HandshakeMaxEta;

    /// <summary>
    /// Decisione pura (testabile): vero se il marker e' abbandonato da abbastanza tempo da non poter piu' essere "in ritardo di sincronizzazione".
    /// Fix D1: la soglia ridotta (45 min) vale SOLO se anche lo stato OneDrive di QUESTO PC e' sano (<paramref name="statoLocaleSano"/>).
    /// "Attive == 0" puo' dipendere da noi: con OneDrive in pausa/offline qui, gli impulsi degli altri PC non arrivano piu' e sembrano tutti vecchi,
    /// mentre il proprietario del marker e' vivo e sta solo scrivendo. In quel caso resta la soglia di 12 h.
    /// </summary>
    internal static bool EtaSufficienteSenzaHandshake(TimeSpan eta, bool nessunAltroPeer, bool uploadPendenti, bool statoLocaleSano) =>
        eta > EtaMarkerSenzaHandshake || (nessunAltroPeer && statoLocaleSano && !uploadPendenti && eta > EtaMarkerSenzaAltriPeer);

    /// <summary>Stato OneDrive di questo PC sano e aggiornato? Sostituibile nei test.</summary>
    internal static Func<DataPaths, bool> StatoOneDriveLocaleSano { get; set; } = StatoOneDriveLocaleSanoPredefinito;

    /// <summary>
    /// Vero solo se TUTTO dimostra che la vista locale e' aggiornata: nessun blocco/pausa/offline/client fermo (gate), nessun pendente registrato,
    /// coda di caricamento misurata per questa radice e vuota, nessuna sincronizzazione in corso (file ancora da scaricare), nessuna rete
    /// degradata ne' coda ferma, e un impulso di handshake NOSTRO scritto con successo di recente. Nel dubbio: falso (-> soglia di 12 h).
    /// </summary>
    internal static bool StatoOneDriveLocaleSanoPredefinito(DataPaths paths)
    {
        try
        {
            var root = paths.Root;
            if (OneDriveSyncGate.Attivo(root)) return false;
            var servizio = OneDriveSync.Servizio;
            if (!servizio.Applicabile(root)) return true;
            if (servizio.PendenteRegistrato(root) is { NumeroFile: > 0 }) return false;
            if (!OneDriveSync.CodaMisurataPer(root) || OneDriveSync.ModificheInCoda > 0 || OneDriveSync.AvvisoCodaFerma ||
                OneDriveSync.OfflineInformativoAttivo) return false;
            if (servizio.BulkRimanenti(root) > 0) return false;
            return SyncHandshake.UltimoImpulsoLocaleRiuscitoUtc is DateTime impulso && OraUtc() - impulso <= HandshakeMaxEta;
        }
        catch (Exception) { return false; }
    }

    internal static string? ProvaSincronizzazionePredefinita(DataPaths paths, WorkflowTransactionMarker marker)
    {
        try
        {
            var servizio = OneDriveSync.Servizio;
            // Radice non sotto OneDrive (cartella di rete/locale): la vista locale è lo storage reale, non esiste una copia in ritardo.
            if (!servizio.Applicabile(paths.Root)) return null;

            var pendente = servizio.PendenteRegistrato(paths.Root);
            if (pendente != null && pendente.NumeroFile > 0)
                return string.Format(LocalizationService.Instance.Traduci("TxSyncPendenteFmt"), pendente.NumeroFile);
            if (OneDriveSync.CodaMisurata && OneDriveSync.ModificheInCoda > 0)
                return string.Format(LocalizationService.Instance.Traduci("TxSyncCodaFmt"), OneDriveSync.ModificheInCoda);

            if (SyncHandshake.ProvaRecente(HandshakeMaxEta, OraUtc)) return null;

            var riferimento = marker.HeartbeatUtc ?? marker.StartedUtc;
            // Nessun upload pendente a questo punto (verificato sopra): senza altri PC attivi basta la soglia ridotta.
            if (EtaSufficienteSenzaHandshake(OraUtc() - riferimento, NessunAltroPeerAttivo(), uploadPendenti: false,
                    statoLocaleSano: StatoOneDriveLocaleSano(paths))) return null;
            return LocalizationService.Instance.Traduci("TxSyncHandshake");
        }
        catch (Exception ex)
        {
            return string.Format(LocalizationService.Instance.Traduci("TxSyncNonDisponibileFmt"), ex.Message);
        }
    }

    private static bool MtimeRecente(string file)
    {
        try { return OraUtc() - File.GetLastWriteTimeUtc(file) < MtimeRecenteMinimo; }
        catch { return true; }
    }

    /// <summary>
    /// Marker illeggibile (0 byte, troncato, placeholder non idratato) o senza Id: nessuna prova di vita. Vero se è stato messo in quarantena
    /// (marker rimosso, evidenza conservata). Mai per un marker di una transazione viva in questo processo, mai senza evidenza, mai se
    /// il file è cambiato (lunghezza/mtime) durante l'osservazione.
    /// </summary>
    private static bool RisolviMarkerIllegibile(DataPaths paths, string file, string motivo)
    {
        try
        {
            var nome = Path.GetFileName(file);
            var stem = nome.Split('.')[0];
            if (Guid.TryParseExact(stem, "N", out var id) && WorkflowTransactionService.IsLiveLocally(id)) return false;

            // Placeholder OneDrive non idratato o radice non raggiungibile: il file NON e' danneggiato, e' solo non disponibile ora. Metterlo in
            // quarantena (= cancellarlo) propagherebbe la cancellazione al cloud. Si attende e si segnala; l'osservazione riparte da zero.
            var attesa = MotivoAttesaMarkerIllegibile(paths, file);
            if (attesa != null)
            {
                // Fix D4: un segnaposto che resta immutato oltre la finestra di osservazione dedicata non e' piu' "in attesa di download":
                // non si mette comunque in quarantena (mai cancellare senza prova) ma non blocca piu' le scritture.
                if (MarkerPlaceholderOltreTimeout(paths, file)) return true;
                Osservatore.Rimuovi(file + "#illeggibile");
                DiagnosticTraceService.Registra("Transazione.MarkerInAttesa", $"file={nome}; {attesa}");
                return false;
            }

            var impronta = ForeignTransactionResolver.ImprontaFile(file);
            if (!Osservatore.EScaduto(file + "#illeggibile", impronta, GraziaMarkerIllegibile)) return false;
            return ForeignTransactionResolver.QuarantineUnreadableMarker(paths, file, impronta, motivo);
        }
        catch (Exception ex)
        {
            CrashLogService.Registra($"Quarantena marker illeggibile {Path.GetFileName(file)}", ex);
            return false;
        }
    }

    /// <summary>Osservazione monotona di un marker illeggibile che resta segnaposto OneDrive con impronta immutata: oltre questo tempo non blocca piu' le scritture.</summary>
    internal static TimeSpan GraziaPlaceholderIllegibile { get; set; } = TimeSpan.FromMinutes(60);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> PlaceholderIgnorati =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Marker illeggibile segnalati come segnaposto da oltre <see cref="GraziaPlaceholderIllegibile"/> e ignorati come non bloccanti
    /// (percorso completo + momento della prima segnalazione). Letti dalla diagnostica per avvisare il Master.
    /// </summary>
    internal static IReadOnlyList<(string File, DateTime SegnalatoUtc)> MarkerPlaceholderIgnorati()
    {
        var res = new List<(string, DateTime)>();
        foreach (var (file, quando) in PlaceholderIgnorati.ToArray())
        {
            if (!CloudPlaceholder.EPlaceholder(file)) { PlaceholderIgnorati.TryRemove(file, out _); continue; }
            res.Add((file, quando));
        }
        return res;
    }

    /// <summary>
    /// Scelta di sicurezza (fix D4). Il segnaposto e' un file che CloudPlaceholder.Attributi riconosce anche quando e' gia' idratato (RECALL_ON_DATA_ACCESS
    /// puo' restare sul file scaricato): se il suo contenuto e' illeggibile e la sua impronta (lunghezza+mtime) non cambia per tutta la finestra
    /// di osservazione monotona, non c'e' modo di provare ne' che sia danneggiato ne' che il proprietario sia vivo. Metterlo in quarantena
    /// significherebbe cancellarlo (e la cancellazione si propaga al cloud), quindi NON lo si tocca; ma bloccare le scritture di tutti i PC
    /// per sempre per un file che non si risolvera' da solo e' peggio: oltre il timeout il marker e' ignorato come non bloccante e le scritture
    /// proseguono, con un avviso al Master (traccia diagnostica + avviso nella salute dello storage) e il rimedio ("Mantieni sempre su questo
    /// dispositivo" sulla cartella). Un cambio di impronta, o il file che smette di essere segnaposto, azzera l'osservazione.
    /// </summary>
    private static bool MarkerPlaceholderOltreTimeout(DataPaths paths, string file)
    {
        try
        {
            var chiave = file + "#placeholder";
            if (!CloudPlaceholder.EPlaceholder(file))
            {
                Osservatore.Rimuovi(chiave);
                PlaceholderIgnorati.TryRemove(file, out _);
                return false;
            }
            if (!RadiceRaggiungibile(paths)) return false;
            if (!Osservatore.EScaduto(chiave, ForeignTransactionResolver.ImprontaFile(file), GraziaPlaceholderIllegibile)) return false;
            if (PlaceholderIgnorati.TryAdd(file, OraUtc()))
                DiagnosticTraceService.Registra("Transazione.MarkerPlaceholderIgnorato",
                    $"file={Path.GetFileName(file)}; illeggibile e segnaposto da oltre {GraziaPlaceholderIllegibile.TotalMinutes:0} min: non bloccante per le scritture, nessuna quarantena. " +
                    "Suggerito al Master: 'Mantieni sempre su questo dispositivo' sulla cartella dati.");
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Motivo localizzato per cui un marker illeggibile NON va toccato (placeholder non idratato o radice non raggiungibile), altrimenti null.</summary>
    internal static string? MotivoAttesaMarkerIllegibile(DataPaths paths, string file)
    {
        if (CloudPlaceholder.EPlaceholder(file)) return LocalizationService.Instance.Traduci("TxMarkerPlaceholder");
        if (!RadiceRaggiungibile(paths)) return LocalizationService.Instance.Traduci("TxRadiceNonRaggiungibile");
        return null;
    }

    private static bool RadiceRaggiungibile(DataPaths paths)
    {
        try
        {
            return RadiceCondivisaSonda.Verifica(paths.Root) == RadiceCondivisaSonda.Esito.Presente &&
                   Directory.Exists(Path.Combine(paths.Root, "_ditm", "transactions"));
        }
        catch (Exception) { return false; }
    }

    /// <summary>Orologio iniettabile nei test. Il lease assoluto è solo un indizio: lo sblocco richiede comunque prova o osservazione monotona.</summary>
    internal static Func<DateTime> OraUtc { get; set; } = () => DateTime.UtcNow;

    /// <summary>Osservatore monotono locale: immune a clock skew tra PC. Sostituibile nei test con un orologio simulato.</summary>
    internal static LockLeaseObservationTracker Osservatore { get; set; } = new();

    /// <summary>Marker immutato da questo tempo (nessuna prova disponibile, ricevuta certificata assente).</summary>
    internal static TimeSpan GraziaProvaMancante { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Come sopra ma con ledger del proprietario non verificabile: più prudente.</summary>
    internal static TimeSpan GraziaLedgerNonVisibile { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>Stato misto con before-image nel marker e ricevuta certificata assente: osservazione immutata prima di ripristinare i file.</summary>
    internal static TimeSpan GraziaRipristinoBeforeImage { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>I marker delle versioni precedenti (senza lease) non scadevano mai. Ora scadono se osservati immutati.</summary>
    internal static TimeSpan GraziaMarkerSenzaLease { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Marker con prova sugli esiti: osservazione immutata (> lease e > 5 battiti periodici da 30 s).</summary>
    internal static TimeSpan GraziaConProva { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Scadenza per osservazione monotona locale, indipendente dall'orologio dell'altro PC: un marker con lease è "scaduto" anche se il
    /// confronto assoluto non lo dice (orologio del proprietario indietro di ore) quando resta immutato per 1,5 lease.
    /// </summary>
    private static bool MarkerSuperatoDaOsservazione(string file, WorkflowTransactionMarker marker)
    {
        var soglia = marker.HeartbeatUtc == null || marker.LeaseSeconds is not int lease
            ? GraziaMarkerSenzaLease
            : TimeSpan.FromSeconds(lease * 1.5);
        return Osservatore.EScaduto(file + "#obs", Impronta(file, marker), soglia);
    }

    private static string Impronta(string file, WorkflowTransactionMarker marker)
    {
        long len = 0;
        try { len = new FileInfo(file).Length; } catch { /* impronta parziale: peggio, si riavvia l'osservazione */ }
        return $"{marker.Id:N}|{marker.HeartbeatUtc?.Ticks}|{marker.Phase}|{marker.Entries?.Count}|{len}";
    }

    /// <summary>Messaggio per un marker con lease valido: cosa succede, quale PC, da quando, cosa fa TestLoom da solo, cosa puo' fare l'utente.</summary>
    private static string MessaggioMarkerAttivo(WorkflowTransactionMarker marker)
    {
        var loc = LocalizationService.Instance;
        var device = string.IsNullOrWhiteSpace(marker.Device) ? loc.Traduci("TxSconosciuto") : marker.Device;
        var description = string.IsNullOrWhiteSpace(marker.Description) ? loc.Traduci("TxSalvataggioWorkflow") : marker.Description;
        var scadenza = marker.HeartbeatUtc is DateTime hb && marker.LeaseSeconds is int ls
            ? (hb + TimeSpan.FromSeconds(ls)).ToLocalTime().ToString("t")
            : loc.Traduci("TxSconosciuto");
        return string.Format(loc.Traduci("TxMarkerAttivoFmt"), device, description, marker.StartedUtc.ToLocalTime().ToString("g"), scadenza);
    }

    private static string MessaggioMarkerScaduto(WorkflowTransactionMarker marker, string motivo)
    {
        var device = string.IsNullOrWhiteSpace(marker.Device) ? LocalizationService.Instance.Traduci("TxSconosciuto") : marker.Device;
        var ultimoSegno = marker.HeartbeatUtc is DateTime battito ? battito.ToLocalTime().ToString("g") : LocalizationService.Instance.Traduci("TxSconosciuto");
        return string.Format(LocalizationService.Instance.Traduci("TxMarkerScadutoFmt"), device, ultimoSegno, motivo);
    }

    /// <summary>
    /// Legge il marker con lettura condivisa e retry brevi, distinguendo tre esiti che prima collassavano
    /// tutti su "marker illeggibile -> workspace congelato":
    ///  - marker scomparso durante la lettura (commit/recovery completato): NON blocca;
    ///  - contesa di I/O che persiste oltre la finestra di retry: blocca, ma il messaggio dice che si tratta
    ///    di contesa sul file e non di un danno, così l'utente non va a caccia di una corruzione inesistente;
    ///  - contenuto non deserializzabile anche dopo i retry: blocca come prima, marker realmente corrotto.
    /// La semantica fail-closed non cambia: in caso di dubbio si blocca sempre, non si procede mai.
    /// </summary>
    private static MarkerReadResult ReadMarker(string file, bool ritentaAncheContenuto = true)
    {
        Exception? ultimaEccezione = null;
        var contesaIo = false;

        for (var tentativo = 0; tentativo <= MarkerReadRetryDelaysMs.Length; tentativo++)
        {
            try
            {
                // ReadAllBytesShared (FileShare.ReadWrite | Delete): un handle del client di sincronizzazione
                // non deve piu' produrre da solo una sharing violation.
                var bytes = JsonIo.ReadAllBytesShared(file);
                return MarkerReadResult.Letto(
                    JsonSerializer.Deserialize<WorkflowTransactionMarker>(bytes, JsonIo.Options));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return MarkerReadResult.Scomparso;
            }
            catch (Exception ex)
            {
                ultimaEccezione = ex;
                // Una consegna parziale puo' dare anche JsonException su byte troncati: entrambi i casi
                // meritano un altro tentativo, è la classificazione finale a distinguerli.
                contesaIo = ex is IOException or UnauthorizedAccessException;
            }

            // Lettura (non bloccante comunque): si ritenta solo la contesa di I/O, che di norma e' transitoria e permette di attribuire il marker VIVO
            // al suo PC; un contenuto non deserializzabile (0 byte, troncato) non vale 300 ms a ogni refresh.
            if ((!ritentaAncheContenuto && !contesaIo) || tentativo >= MarkerReadRetryDelaysMs.Length) break;
            Thread.Sleep(MarkerReadRetryDelaysMs[tentativo]);
        }

        if (!File.Exists(file)) return MarkerReadResult.Scomparso;

        var nome = Path.GetFileName(file);
        var dettaglio = ultimaEccezione?.Message ?? "causa sconosciuta";
        return contesaIo
            ? MarkerReadResult.Bloccante(string.Format(LocalizationService.Instance.Traduci("TxMarkerContesaFmt"), nome, dettaglio))
            : MarkerReadResult.Bloccante(string.Format(LocalizationService.Instance.Traduci("TxMarkerIllegibileFmt"), nome, dettaglio));
    }

    private readonly record struct MarkerReadResult(
        WorkflowTransactionMarker? Marker,
        bool Ok,
        bool Vanished,
        string Message)
    {
        public static MarkerReadResult Letto(WorkflowTransactionMarker? marker) => new(marker, true, false, "");
        public static MarkerReadResult Scomparso => new(null, false, true, "");
        public static MarkerReadResult Bloccante(string message) => new(null, false, false, message);
    }

    private readonly record struct BarrierResult(bool Blocked, string Message, bool SalvataggioDiQuestaApp = false)
    {
        public static BarrierResult Clear => new(false, "");
    }
}
