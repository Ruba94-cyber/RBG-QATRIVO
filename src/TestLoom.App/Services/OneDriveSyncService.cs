namespace TestLoom.App.Services;

/// <summary>
/// Verifica e forza la sincronizzazione OneDrive della cartella dati condivisa all'AVVIO e alla CHIUSURA dell'app.
///
/// Avvio: assicura che il client OneDrive sia in esecuzione (lo avvia se serve), scarica (hydrate) i file "solo online" necessari
/// (allegati esclusi: sono volutamente solo online, vedi <see cref="AllegatiSyncService"/>) e attende che non restino caricamenti
/// locali in sospeso, entro un timeout. Se non riesce l'app apre il workspace in sola lettura (vedi <see cref="OneDriveSyncGate"/>)
/// per non scrivere su dati non aggiornati.
///
/// Chiusura: attende (con timeout) che le modifiche locali siano caricate. Se il tempo scade, i file ancora da caricare vengono
/// persistiti in locale (<see cref="IOneDrivePendenteStore"/>) e ritentati al prossimo avvio.
///
/// Tutto asincrono e fuori dal thread UI; l'accesso al file system / client passa da <see cref="IOneDriveAccesso"/>, quindi la
/// logica è testabile con un finto OneDrive. Non lancia eccezioni verso il chiamante: un errore diventa <see cref="EsitoSyncOneDrive.Errore"/>.
/// </summary>
public sealed class OneDriveSyncService
{
    private readonly IOneDriveAccesso _accesso;
    private readonly IOneDrivePendenteStore _store;
    private readonly OneDriveSyncOptions _opzioni;
    private readonly Func<TimeSpan, CancellationToken, Task> _attesa;
    private readonly Func<DateTime> _oraUtc;

    public OneDriveSyncService(IOneDriveAccesso accesso, IOneDrivePendenteStore store, OneDriveSyncOptions? opzioni = null,
        Func<TimeSpan, CancellationToken, Task>? attesa = null, Func<DateTime>? oraUtc = null)
    {
        _accesso = accesso;
        _store = store;
        _opzioni = opzioni ?? new OneDriveSyncOptions();
        _attesa = attesa ?? Task.Delay;
        _oraUtc = oraUtc ?? (() => DateTime.UtcNow);
    }

    public OneDriveSyncOptions Opzioni => _opzioni;

    internal IOneDrivePendenteStore Store => _store;

    internal IOneDriveAccesso Accesso => _accesso;

    /// <summary>Eseguito prima di ogni verifica (avvio, chiusura): svuota il registro delle scritture recenti nello store.</summary>
    public Action? PrimaDellaVerifica { get; set; }

    /// <summary>Vero se la cartella è sotto OneDrive e quindi la verifica ha senso. Può toccare il disco: chiamare fuori dal thread UI.</summary>
    public bool Applicabile(string radice) => !string.IsNullOrWhiteSpace(radice) && SicuroDa(() => _accesso.EDentroOneDrive(radice), false);

    /// <summary>File rimasti da caricare alla chiusura precedente (null se nessuno).</summary>
    public OneDrivePendente? PendenteRegistrato(string radice) => SicuroDa(() => _store.Leggi(radice), null);

    /// <summary>Avvio: client attivo, file solo online scaricati, nessun caricamento locale in sospeso, entro <see cref="OneDriveSyncOptions.TimeoutAvvio"/>.</summary>
    public Task<RisultatoSyncOneDrive> VerificaEForzaAvvioAsync(string radice, IProgress<AvanzamentoSyncOneDrive>? progress = null,
        CancellationToken ct = default) =>
        EseguiAsync(radice, avvio: true, progress, ct);

    /// <summary>Chiusura: attende il caricamento delle modifiche locali entro <see cref="OneDriveSyncOptions.TimeoutChiusura"/>; a tempo scaduto persiste il pendente.</summary>
    public Task<RisultatoSyncOneDrive> AttendiCaricamentoChiusuraAsync(string radice, IProgress<AvanzamentoSyncOneDrive>? progress = null,
        CancellationToken ct = default) =>
        EseguiAsync(radice, avvio: false, progress, ct);

    private async Task<RisultatoSyncOneDrive> EseguiAsync(string radice, bool avvio, IProgress<AvanzamentoSyncOneDrive>? progress, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => CorpoAsync(radice, avvio, progress, ct), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new RisultatoSyncOneDrive(EsitoSyncOneDrive.Annullata, 0, 0);
        }
        catch (Exception ex)
        {
            CrashLogService.Registra(avvio ? "Sincronizzazione OneDrive all'avvio" : "Sincronizzazione OneDrive alla chiusura", ex);
            return new RisultatoSyncOneDrive(EsitoSyncOneDrive.Errore, 0, 0, ex.Message);
        }
    }

    private async Task<RisultatoSyncOneDrive> CorpoAsync(string radice, bool avvio, IProgress<AvanzamentoSyncOneDrive>? progress, CancellationToken ct)
    {
        if (!Applicabile(radice)) return new RisultatoSyncOneDrive(EsitoSyncOneDrive.NonApplicabile, 0, 0);

        // Le scritture ancora in coda nel registro entrano tra i sospetti anche se non ancora arrivate nello store.
        try { PrimaDellaVerifica?.Invoke(); } catch (Exception ex) { CrashLogService.Registra("OneDrive: svuotamento registro scritture", ex); }

        var inizio = _oraUtc();
        var scadenza = inizio + (avvio ? _opzioni.TimeoutAvvio : _opzioni.TimeoutChiusura);
        TimeSpan Trascorso() => _oraUtc() - inizio;
        var sospetti = (PendenteRegistrato(radice)?.Percorsi ?? new List<string>()).ToArray();

        progress?.Report(new AvanzamentoSyncOneDrive(FaseSyncOneDrive.Verifica, 0, 0, 0, 0, Trascorso()));

        IReadOnlyList<FileCloud> ultimiDaCaricare = Array.Empty<FileCloud>();
        var ultimaDaScaricare = 0;
        var clientAttivo = false;
        try
        {
            // 1) Client OneDrive attivo. Senza client nessun file arriva o parte: all'avvio è un blocco, alla chiusura vale "non caricato".
            clientAttivo = await AssicuraClientAsync(progress, Trascorso, scadenza, ct).ConfigureAwait(false);

            // La sonda Internet (TCP/HTTP) da sola NON blocca piu' l'avvio: con proxy/VPN/firewall da' falsi negativi. Se il client e'
            // attivo e la radice e' raggiungibile e scrivibile e' solo uno stato degradato informativo; se invece servono file di
            // controllo che non arrivano, decide l'esito di fine tempo (Offline/Timeout) piu' sotto.
            if (avvio && clientAttivo && !SicuroDa(_accesso.InternetOnline, true))
                DiagnosticTraceService.Registra("OneDrive.Avvio",
                    $"sonda Internet negativa (informativa): client attivo, radice scrivibile={SicuroDa(() => _accesso.RadiceRaggiungibileScrivibile(radice), true)}; si prosegue");

            var totale = 0;
            var sollecitati = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var logIniziale = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var scansione = _accesso.Scansiona(radice, sospetti, ct);
                var rilevanti = scansione.DaAllineare.Where(f => Rilevante(radice, f, avvio)).ToList();
                var soloOnline = rilevanti.Where(f => f.Stato == StatoFileCloud.SoloOnline).ToList();
                // Avvio: SOLO i file di controllo vanno idratati prima di dichiarare il workspace utilizzabile; il resto
                // (22000+ file di dominio) si scarica in background senza bloccare. Alla chiusura non si scarica nulla.
                var daScaricare = avvio ? soloOnline.Where(f => EDiControllo(radice, f.Percorso)).ToList() : soloOnline;
                var bulk = avvio ? soloOnline.Where(f => !EDiControllo(radice, f.Percorso)).ToList() : new List<FileCloud>();
                var daCaricare = rilevanti.Where(f => f.Stato == StatoFileCloud.InAttesaCaricamento).ToList();
                ultimaDaScaricare = daScaricare.Count;
                ultimiDaCaricare = daCaricare;
                totale = Math.Max(totale, rilevanti.Count);

                progress?.Report(new AvanzamentoSyncOneDrive(
                    daScaricare.Count > 0 ? FaseSyncOneDrive.Scaricamento : FaseSyncOneDrive.AttesaCaricamento,
                    Math.Max(0, totale - rilevanti.Count), totale, daScaricare.Count, daCaricare.Count, Trascorso()));
                if (avvio && !logIniziale)
                {
                    logIniziale = true;
                    DiagnosticTraceService.Registra("OneDrive.Avvio",
                        $"scansione: file={scansione.TotaleFile}; controllo da scaricare={daScaricare.Count}; bulk da scaricare={bulk.Count}; in coda di caricamento={daCaricare.Count}");
                }

                if (rilevanti.Count == 0)
                {
                    // Tutto allineato. Senza client attivo (nemmeno ora) non si può dire che i dati remoti siano arrivati.
                    if (!clientAttivo) clientAttivo = SicuroDa(_accesso.ClientInEsecuzione, false);
                    if (avvio && !clientAttivo) return new RisultatoSyncOneDrive(EsitoSyncOneDrive.ClientNonAttivo, 0, 0);
                    SicuroDa(() => { _store.Cancella(radice); return true; }, false);
                    return new RisultatoSyncOneDrive(EsitoSyncOneDrive.Completata, 0, 0);
                }

                // Sollecito una tantum per file: se OneDrive non ha preso in carico una modifica, la notifica lo spinge a farlo.
                foreach (var f in daCaricare)
                    if (sollecitati.Add(f.Percorso)) SicuroDa(() => { _accesso.Sollecita(f.Percorso); return true; }, false);

                // Avvio: i soli caricamenti in coda non vanno attesi (la coda di OneDrive puo' contenere file grandi di altri
                // e i dati letti sono comunque aggiornati): si prosegue subito, il pendente resta registrato per la chiusura.
                if (avvio && clientAttivo && daScaricare.Count == 0)
                {
                    PersistiPendente(radice, daCaricare);
                    if (daCaricare.Count > 0)
                        DiagnosticTraceService.Registra("OneDrive.Pendenti",
                            string.Join(" | ", daCaricare.Take(10).Select(f => Path.GetRelativePath(radice, f.Percorso) + DettaglioPendente(f.Percorso))));
                    if (bulk.Count > 0)
                    {
                        AvviaBulk(radice, bulk);
                        DiagnosticTraceService.Registra("OneDrive.Avvio",
                            $"file di controllo allineati in {Trascorso().TotalSeconds:0.#}s; {bulk.Count} file in idratazione in background; {daCaricare.Count} in coda di caricamento: si prosegue");
                        return new RisultatoSyncOneDrive(EsitoSyncOneDrive.SincronizzazioneInCorso, bulk.Count, daCaricare.Count);
                    }
                    DiagnosticTraceService.Registra("OneDrive.Avvio", $"nessun file da scaricare; {daCaricare.Count} in coda di caricamento: si prosegue");
                    return new RisultatoSyncOneDrive(EsitoSyncOneDrive.CaricamentoInCorso, 0, daCaricare.Count);
                }

                if (_oraUtc() >= scadenza) break;

                // Avvio: richiama i file solo online (parallelismo limitato). Alla chiusura non si scarica nulla: si attende solo l'upload.
                if (avvio && daScaricare.Count > 0)
                    await ScaricaAsync(daScaricare, scadenza, ct).ConfigureAwait(false);

                var resto = scadenza - _oraUtc();
                if (resto <= TimeSpan.Zero) continue; // ultimo giro: rilegge lo stato e decide
                await _attesa(resto < _opzioni.IntervalloVerifica ? resto : _opzioni.IntervalloVerifica, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // "Chiudi senza attendere": i file ancora da caricare restano comunque registrati per il prossimo avvio.
            if (!avvio) PersistiPendente(radice, ultimiDaCaricare);
            throw;
        }

        // Tempo scaduto.
        if (!avvio) PersistiPendente(radice, ultimiDaCaricare);
        if (ultimiDaCaricare.Count > 0)
            DiagnosticTraceService.Registra("OneDrive.Pendenti",
                string.Join(" | ", ultimiDaCaricare.Take(10).Select(f => Path.GetRelativePath(radice, f.Percorso) + DettaglioPendente(f.Percorso))));
        // All'avvio i soli caricamenti in sospeso non rendono i dati obsoleti: niente blocco in sola lettura.
        if (avvio && clientAttivo && ultimaDaScaricare == 0 && ultimiDaCaricare.Count > 0)
        {
            PersistiPendente(radice, ultimiDaCaricare);
            DiagnosticTraceService.Registra("OneDrive.Avvio", $"caricamenti in sospeso senza blocco: {ultimiDaCaricare.Count} file");
            return new RisultatoSyncOneDrive(EsitoSyncOneDrive.CaricamentoInCorso, 0, ultimiDaCaricare.Count);
        }
        // Qui mancano ancora file di CONTROLLO: i dati non sono utilizzabili in sicurezza. "Offline" solo se anche la radice non
        // e' raggiungibile/scrivibile (la sola sonda di rete non basta); altrimenti Timeout. Il monitor ritenta da solo.
        var esito = !clientAttivo ? EsitoSyncOneDrive.ClientNonAttivo
            : !SicuroDa(_accesso.InternetOnline, true) && !SicuroDa(() => _accesso.RadiceRaggiungibileScrivibile(radice), true) ? EsitoSyncOneDrive.Offline
            : EsitoSyncOneDrive.Timeout;
        DiagnosticTraceService.Registra("OneDrive.Avvio", $"esito={esito}; file di controllo ancora da scaricare={ultimaDaScaricare}; in coda={ultimiDaCaricare.Count}");
        return new RisultatoSyncOneDrive(esito, ultimaDaScaricare, ultimiDaCaricare.Count);
    }

    /// <summary>Verifica il client e, se manca, prova ad avviarlo attendendo un tempo breve. Restituisce lo stato finale.</summary>
    private async Task<bool> AssicuraClientAsync(IProgress<AvanzamentoSyncOneDrive>? progress, Func<TimeSpan> trascorso, DateTime scadenza, CancellationToken ct)
    {
        if (SicuroDa(_accesso.ClientInEsecuzione, false)) return true;
        progress?.Report(new AvanzamentoSyncOneDrive(FaseSyncOneDrive.AvvioClient, 0, 0, 0, 0, trascorso()));
        if (!SicuroDa(_accesso.AvviaClient, false)) return false;
        var limite = _oraUtc() + _opzioni.AttesaAvvioClient;
        if (limite > scadenza) limite = scadenza;
        var passo = TimeSpan.FromMilliseconds(Math.Min(500, Math.Max(1, _opzioni.IntervalloVerifica.TotalMilliseconds)));
        while (_oraUtc() < limite)
        {
            ct.ThrowIfCancellationRequested();
            if (SicuroDa(_accesso.ClientInEsecuzione, false)) return true;
            await _attesa(passo, ct).ConfigureAwait(false);
        }
        return SicuroDa(_accesso.ClientInEsecuzione, false);
    }

    private async Task ScaricaAsync(IReadOnlyList<FileCloud> file, DateTime scadenza, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lavoro = Parallel.ForEachAsync(file,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _opzioni.ParallelismoDownload), CancellationToken = cts.Token },
            (f, token) => new ValueTask(Task.Run(() =>
            {
                try { _accesso.Scarica(f.Percorso, token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // Un file che non si scarica non ferma gli altri: resta nella scansione successiva e conta nel timeout.
                    DiagnosticTraceService.Registra("OneDrive.Scarica", $"file={Path.GetFileName(f.Percorso)}; errore={ex.GetType().Name}: {ex.Message}");
                }
            }, CancellationToken.None)));

        var resto = scadenza - _oraUtc();
        if (resto < TimeSpan.Zero) resto = TimeSpan.Zero;
        // Tetto reale: un richiamo bloccato (rete in stallo) non deve trattenere oltre la scadenza. Il lavoro abbandonato
        // viene annullato e termina da solo in background.
        var scaduto = Task.Delay(resto, ct);
        var finito = await Task.WhenAny(lavoro, scaduto).ConfigureAwait(false);
        if (finito != lavoro)
        {
            cts.Cancel();
            _ = lavoro.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            ct.ThrowIfCancellationRequested();
            return;
        }
        try { await lavoro.ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    /// <summary>Su conferma esplicita dell'utente ("OneDrive e' Aggiornato"): elimina il solo promemoria locale dei file da caricare.</summary>
    public void ChiudiPromemoriaSuConfermaUtente(string radice)
    {
        if (!Applicabile(radice)) return;
        SicuroDa(() => { _store.Cancella(radice); return true; }, false);
        DiagnosticTraceService.Registra("OneDrive.Pendenti", "promemoria chiuso su conferma dell'utente (OneDrive indicato come aggiornato)");
    }

    /// <summary>Esito di <see cref="ControllaESollecita"/>: cosa e' stato davvero fatto sui file annotati come da caricare.</summary>
    public sealed record EsitoPendenteOneDrive(bool NessunPendente, bool Chiuso, bool ClientAttivo, IReadOnlyList<string> Restanti, int Sollecitati, int Scomparsi = 0, bool ClienteAvviato = false);

    /// <summary>
    /// Azione reale del pulsante "Controlla e sistema ora" sul lato OneDrive: rilegge lo stato dei soli file annotati, chiude il
    /// promemoria se risultano allineati, altrimenti chiede a OneDrive di riprovare (stesso sollecito della verifica di avvio) e
    /// restituisce i nomi dei file che non sono ancora partiti. Non scrive nei dati e non afferma mai una sincronizzazione completa.
    /// </summary>
    public EsitoPendenteOneDrive ControllaESollecita(string radice, CancellationToken ct = default)
    {
        var vuoto = Array.Empty<string>();
        try
        {
            if (!Applicabile(radice)) return new EsitoPendenteOneDrive(true, false, true, vuoto, 0);
            var registrato = PendenteRegistrato(radice);
            var clientAttivo = SicuroDa(_accesso.ClientInEsecuzione, false);
            var avviato = false;
            if (!clientAttivo && registrato != null && registrato.NumeroFile > 0)
            {
                // Causa piu' comune: OneDrive spento. Si prova a riavviarlo da soli (nessun permesso di amministratore).
                avviato = SicuroDa(_accesso.AvviaClient, false);
                DiagnosticTraceService.Registra("OneDrive.Pendenti", avviato ? "client OneDrive non attivo: avviato" : "client OneDrive non attivo: avvio non riuscito");
                if (!avviato) return new EsitoPendenteOneDrive(false, false, false, registrato.Percorsi.ToArray(), 0);
                clientAttivo = true;
            }
            if (!clientAttivo) return new EsitoPendenteOneDrive(registrato == null || registrato.NumeroFile <= 0, false, false, vuoto, 0);
            if (registrato == null || registrato.NumeroFile <= 0) return new EsitoPendenteOneDrive(true, false, true, vuoto, 0);
            var scansione = _accesso.Scansiona(radice, registrato.Percorsi.ToArray(), ct);
            var restanti = scansione.DaAllineare
                .Where(f => f.Stato == StatoFileCloud.InAttesaCaricamento && Rilevante(radice, f, avvio: false))
                .ToList();
            // Un file che non esiste piu' (rinominato, temporaneo, eliminato) non ha nulla da caricare: si toglie dal promemoria.
            var scomparsi = restanti.Where(f => !SicuroDa(() => _accesso.FileEsiste(f.Percorso), true)).ToList();
            if (scomparsi.Count > 0)
            {
                restanti = restanti.Except(scomparsi).ToList();
                DiagnosticTraceService.Registra("OneDrive.Pendenti", "file non piu' presenti, tolti dal promemoria: " + string.Join(" | ", scomparsi.Take(10).Select(f => Path.GetRelativePath(radice, f.Percorso))));
            }
            if (restanti.Count == 0)
            {
                SicuroDa(() => { _store.Cancella(radice); return true; }, false);
                DiagnosticTraceService.Registra("OneDrive.Pendenti", $"promemoria chiuso dall'utente: i {registrato.NumeroFile} file registrati risultano allineati");
                return new EsitoPendenteOneDrive(false, true, true, vuoto, 0, scomparsi.Count, avviato);
            }
            if (restanti.Count < registrato.NumeroFile) PersistiPendente(radice, restanti);
            var sollecitati = 0;
            foreach (var f in restanti)
                if (SicuroDa(() => { _accesso.Sollecita(f.Percorso); return true; }, false)) sollecitati++;
            DiagnosticTraceService.Registra("OneDrive.Pendenti",
                "ancora in attesa: " + string.Join(" | ", restanti.Take(10).Select(f => Path.GetRelativePath(radice, f.Percorso) + DettaglioPendente(f.Percorso))));
            return new EsitoPendenteOneDrive(false, false, true, restanti.Select(f => Path.GetRelativePath(radice, f.Percorso)).ToList(), sollecitati, scomparsi.Count, avviato);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticTraceService.Registra("OneDrive.Pendenti", $"controllo non riuscito: {ex.GetType().Name}: {ex.Message}");
            return new EsitoPendenteOneDrive(false, false, true, vuoto, 0);
        }
    }

    /// <summary>
    /// Il pendente registrato (file da caricare annotati all'avvio o alla chiusura) si chiude solo alla verifica successiva:
    /// durante la sessione restava a "Sync in sospeso" anche dopo che OneDrive aveva finito di caricare. Questa riconciliazione
    /// rilegge lo stato dei soli file registrati e, se non risulta piu' nulla in coda, cancella il registro; se ne restano
    /// alcuni lo riduce a quelli. Mai una prova di sincronizzazione completa: non tocca i dati, solo il promemoria locale.
    /// Vero se il registro e' cambiato.
    /// </summary>
    public bool RiconciliaPendenteRegistrato(string radice, CancellationToken ct = default)
    {
        try
        {
            if (!Applicabile(radice)) return false;
            var registrato = PendenteRegistrato(radice);
            if (registrato == null || registrato.NumeroFile <= 0) return false;
            if (!SicuroDa(_accesso.ClientInEsecuzione, false)) return false;
            var scansione = _accesso.Scansiona(radice, registrato.Percorsi.ToArray(), ct);
            var restanti = scansione.DaAllineare
                .Where(f => f.Stato == StatoFileCloud.InAttesaCaricamento && Rilevante(radice, f, avvio: false) && SicuroDa(() => _accesso.FileEsiste(f.Percorso), true))
                .ToList();
            if (restanti.Count == 0)
            {
                SicuroDa(() => { _store.Cancella(radice); return true; }, false);
                DiagnosticTraceService.Registra("OneDrive.Pendenti", $"promemoria chiuso: i {registrato.NumeroFile} file registrati risultano allineati");
                return true;
            }
            if (restanti.Count < registrato.NumeroFile)
            {
                PersistiPendente(radice, restanti);
                return true;
            }
            return false;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticTraceService.Registra("OneDrive.Pendenti", $"riconciliazione non riuscita: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void PersistiPendente(string radice, IReadOnlyList<FileCloud> daCaricare)
    {
        if (daCaricare.Count == 0) return;
        var percorsi = daCaricare
            .Select(f => Path.GetRelativePath(radice, f.Percorso))
            .Take(_opzioni.MassimoPercorsiPersistiti)
            .ToList();
        SicuroDa(() =>
        {
            _store.Salva(radice, new OneDrivePendente { RegistratoIlUtc = _oraUtc(), NumeroFile = daCaricare.Count, Percorsi = percorsi });
            return true;
        }, false);
    }

    /// <summary>
    /// Filtra i file che non devono influenzare l'esito: gli allegati solo online sono voluti (Files On-Demand) e non si scaricano;
    /// file temporanei e di prova scrittura sono transitori e non vanno attesi. Alla chiusura interessa solo il caricamento.
    /// </summary>
    internal static bool Rilevante(string radice, FileCloud file, bool avvio)
    {
        var nome = Path.GetFileName(file.Percorso);
        if (nome.StartsWith("~$", StringComparison.Ordinal) || nome.StartsWith(".testloom-write-probe", StringComparison.OrdinalIgnoreCase) ||
            nome.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || EraTemporaneoDiScrittura(nome))
            return false;
        if (InHandshake(radice, file.Percorso)) return false; // riscritto di continuo; la consegna la prova l'handshake stesso
        if (file.Stato == StatoFileCloud.SoloOnline && InAllegati(radice, file.Percorso)) return false;
        return avvio || file.Stato == StatoFileCloud.InAttesaCaricamento;
    }

    /// <summary>
    /// File di CONTROLLO: quelli che devono essere idratati prima di dichiarare il workspace utilizzabile (decidono compatibilita',
    /// identita', transazioni, cataloghi e journal). Sono: i JSON nella radice (version-manifest, accesso-config, config, cataloghi
    /// come operatori.json), i file direttamente sotto _ditm (workspace-id), _ditm/master-v2 (manifest, ready, checkpoint, journal
    /// current e segmenti; esclusi i conflitti risolti) e _ditm/transactions (marker e ledger committed). Tutto il resto e' "bulk".
    /// </summary>
    internal static bool EDiControllo(string radice, string percorso)
    {
        string[] parti;
        try { parti = Path.GetRelativePath(radice, percorso).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception) { return false; }
        if (parti.Length == 1) return parti[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        if (!parti[0].Equals("_ditm", StringComparison.OrdinalIgnoreCase)) return false;
        if (parti.Length == 2) return true; // _ditm/<file>: identita' workspace e simili
        if (parti[1].Equals("transactions", StringComparison.OrdinalIgnoreCase)) return true;
        if (parti[1].Equals("master-v2", StringComparison.OrdinalIgnoreCase))
            return !parti[2].Equals("conflitti-risolti", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    // ------------------------------------------------------------------ idratazione bulk in background

    private readonly object _gateBulk = new();
    private CancellationTokenSource? _bulkCts;
    private Task _bulkTask = Task.CompletedTask;
    private string? _bulkRadice;
    private int _bulkTotale;
    private int _bulkRimanenti;

    /// <summary>File non di controllo ancora da idratare per <paramref name="radice"/> (0 = nessuna sincronizzazione in corso).</summary>
    public int BulkRimanenti(string? radice)
    {
        lock (_gateBulk)
            return radice != null && _bulkRadice != null && string.Equals(Path.GetFullPath(radice), _bulkRadice, StringComparison.OrdinalIgnoreCase)
                ? Math.Max(0, Volatile.Read(ref _bulkRimanenti)) : 0;
    }

    public int BulkTotale(string? radice) => BulkRimanenti(radice) > 0 ? Volatile.Read(ref _bulkTotale) : 0;

    /// <summary>Solo test: attende la fine dell'idratazione in background.</summary>
    internal Task AttendiBulk() { lock (_gateBulk) return _bulkTask; }

    public void AnnullaBulk()
    {
        lock (_gateBulk) { _bulkCts?.Cancel(); }
    }

    private void AvviaBulk(string radice, IReadOnlyList<FileCloud> file)
    {
        lock (_gateBulk)
        {
            _bulkCts?.Cancel();
            var cts = new CancellationTokenSource();
            _bulkCts = cts;
            _bulkRadice = Path.GetFullPath(radice);
            _bulkTotale = file.Count;
            Volatile.Write(ref _bulkRimanenti, file.Count);
            var copia = file.ToList();
            _bulkTask = Task.Run(() => BulkAsync(radice, copia, cts.Token), CancellationToken.None);
        }
    }

    private async Task BulkAsync(string radice, List<FileCloud> file, CancellationToken ct)
    {
        try
        {
            var totale = file.Count;
            var fatti = 0;
            var inizio = _oraUtc();
            var ultimoLog = 0;
            var daFare = file;
            for (var giro = 1; giro <= Math.Max(1, _opzioni.MassimoGiriBulk) && daFare.Count > 0; giro++)
            {
                var falliti = new System.Collections.Concurrent.ConcurrentBag<FileCloud>();
                await Parallel.ForEachAsync(daFare,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _opzioni.ParallelismoBulk), CancellationToken = ct },
                    (f, token) => new ValueTask(Task.Run(() =>
                    {
                        try
                        {
                            _accesso.Scarica(f.Percorso, token);
                            var n = Interlocked.Increment(ref fatti);
                            Volatile.Write(ref _bulkRimanenti, totale - n);
                            if (n - Volatile.Read(ref ultimoLog) >= 500 && Interlocked.Exchange(ref ultimoLog, n) != n)
                                DiagnosticTraceService.Registra("OneDrive.Avvio", $"idratazione background {n}/{totale}");
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            // Mai fatale: il file resta online e si scarica alla prima lettura.
                            falliti.Add(f);
                            DiagnosticTraceService.Registra("OneDrive.Scarica", $"bulk file={Path.GetFileName(f.Percorso)}; errore={ex.GetType().Name}: {ex.Message}");
                        }
                    }, CancellationToken.None))).ConfigureAwait(false);
                daFare = falliti.ToList();
                if (daFare.Count > 0 && giro < _opzioni.MassimoGiriBulk) await _attesa(_opzioni.PausaGiroBulk, ct).ConfigureAwait(false);
            }
            DiagnosticTraceService.Registra("OneDrive.Avvio",
                $"idratazione background terminata: {fatti}/{totale} in {(_oraUtc() - inizio).TotalSeconds:0.#}s; non scaricati={daFare.Count}");
        }
        catch (OperationCanceledException) { DiagnosticTraceService.Registra("OneDrive.Avvio", "idratazione background annullata"); }
        catch (Exception ex) { CrashLogService.Registra("OneDrive: idratazione background", ex); }
        finally { Volatile.Write(ref _bulkRimanenti, 0); }
    }

    /// <summary>Temporaneo di JsonIo.WriteBytesAtomic: "&lt;nome&gt;.tmp" + 8 cifre esadecimali.</summary>
    internal static bool EraTemporaneoDiScrittura(string nome)
    {
        var i = nome.LastIndexOf(".tmp", StringComparison.OrdinalIgnoreCase);
        if (i < 0 || nome.Length - (i + 4) != 8) return false;
        for (var k = i + 4; k < nome.Length; k++)
            if (!Uri.IsHexDigit(nome[k])) return false;
        return true;
    }

    private static string DettaglioPendente(string percorso)
    {
        try
        {
            var i = new FileInfo(percorso);
            return $" [attr=0x{(uint)i.Attributes:X}; scritto={i.LastWriteTimeUtc:yyyy-MM-dd HH:mm}Z]";
        }
        catch (Exception) { return ""; }
    }

    private static bool InHandshake(string radice, string percorso)
    {
        var parti = Path.GetRelativePath(radice, percorso).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parti.Length >= 3 && parti[0].Equals("_ditm", StringComparison.OrdinalIgnoreCase) &&
               parti[1].Equals("sync-handshake", StringComparison.OrdinalIgnoreCase);
    }

    private static bool InAllegati(string radice, string percorso)
    {
        var relativo = Path.GetRelativePath(radice, percorso);
        var primo = relativo.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return primo.Equals("allegati", StringComparison.OrdinalIgnoreCase);
    }

    private static T SicuroDa<T>(Func<T> f, T predefinito)
    {
        try { return f(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticTraceService.Registra("OneDrive.Accesso", $"{ex.GetType().Name}: {ex.Message}");
            return predefinito;
        }
    }
}
