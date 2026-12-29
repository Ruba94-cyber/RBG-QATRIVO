using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestLoom.App.Services;

namespace TestLoom.App.ViewModels;

/// <summary>
/// Vista amministrativa (solo Master) del recovery-bin condiviso. Non espone mai PayloadBase64: la UI lavora con
/// RecoveryId e metadati e, a richiesta, con il contenuto in forma leggibile (mai JSON), mentre DomainRecoveryService rilegge/verifica l'envelope dal disco al momento del
/// ripristino. Nessuna funzione di purge è intenzionalmente esposta.
/// </summary>
public partial class RecoveryBinViewModel : ViewModelBase, IDisposable
{
    private readonly AppState _state;
    private bool _disposed;

    /// <summary>Lettura del cestino: ogni <see cref="Aggiorna"/> avvia una nuova generazione. Una lettura superata da una
    /// generazione piu' recente (per esempio da un ripristino o una purga nel frattempo) non viene applicata.</summary>
    private int _generazioneLettura;
    private int _letturaScartate;
    private Task _lettura = Task.CompletedTask;

    /// <summary>Solo test: forza (true) o esclude (false) la lettura in background. Di default la lettura gira in background
    /// quando esiste un'applicazione Avalonia (UI reale), in linea altrimenti (test senza UI).</summary>
    internal bool? ForzaBackground;

    /// <summary>Solo test: eseguito dopo la lettura del cestino e prima della sua applicazione (puo' bloccare).</summary>
    internal Action? GateLetturaPerTest { get; set; }

    /// <summary>Solo test: letture superate da una generazione piu' recente, scartate senza essere applicate.</summary>
    internal int LettureScartate => Volatile.Read(ref _letturaScartate);

    /// <summary>Completamento dell'ultima lettura avviata (applicata o scartata).</summary>
    internal Task AttendiAggiornamentoAsync() => _lettura;

    private bool InBackground => ForzaBackground ?? Avalonia.Application.Current != null;

    /// <summary>Vero mentre l'ultima lettura non e' ancora stata applicata: la vista mostra un indicatore discreto.</summary>
    [ObservableProperty] private bool caricamentoInCorso;

    /// <summary>Elenco dei record del cestino (sola pagina di lettura, nessun gruppo parziale): aggiornato in blocco.</summary>
    public BulkObservableCollection<RecoveryBinEntryViewModel> Elementi { get; } = new();

    [ObservableProperty] private bool ripristinoInCorso;
    [ObservableProperty] private bool mostraGiaRipristinati = true;
    [ObservableProperty] private string? messaggio;
    [ObservableProperty] private string? messaggioErrore;

    public bool EMaster => _state.EMaster;
    public bool PuoScrivere => _state.PuoScrivere;
    public bool HaElementi => Elementi.Count > 0;
    /// <summary>Messaggio "nessun elemento" solo a lettura conclusa: durante la lettura in background l'elenco e' ancora vuoto.</summary>
    public bool MostraNessunElemento => !HaElementi && !CaricamentoInCorso;
    public bool HaMessaggio => !string.IsNullOrWhiteSpace(Messaggio);
    public bool HaMessaggioErrore => !string.IsNullOrWhiteSpace(MessaggioErrore);
    public int Totale => Elementi.Count;
    public int Disponibili => Elementi.Count(x => !x.Ripristinato);
    public int Ripristinati => Elementi.Count(x => x.Ripristinato);

    public string Titolo => T("Cestino di recupero", "Recovery bin", "Corbeille de récupération");
    public string Sottotitolo => T(
        "Qui restano le copie di Test, non conformità e Change Request eliminati e delle versioni scartate nei conflitti. «Ripristina» rimette al suo posto un record eliminato e non sovrascrive mai un record esistente. Per una versione scartata usa «Vedi contenuto» e riscrivi a mano ciò che ti serve.",
        "Copies of deleted Tests, non-conformities and Change Requests, and of versions discarded in conflicts, stay here. \"Restore\" puts a deleted record back in place and never overwrites an existing record. For a discarded version use \"View content\" and retype what you need.",
        "Ici restent les copies des Tests, non-conformités et Change Requests supprimés et des versions écartées dans les conflits. « Restaurer » remet en place un enregistrement supprimé et n'écrase jamais un enregistrement existant. Pour une version écartée, utilisez « Voir le contenu » et ressaisissez ce qui est utile.");
    public string NotaRetention => T(
        "Le copie non vengono mai eliminate automaticamente e sono incluse anche nei backup di TestLoom. Usa \"Elimina definitivamente\" su una riga per togliere per sempre quella copia — non è reversibile.",
        "Copies are never deleted automatically and are also included in TestLoom backups. Use \"Delete permanently\" on a row to remove that one copy for good — it cannot be undone.",
        "Les copies de récupération ne sont jamais purgées automatiquement et sont aussi incluses dans les sauvegardes de TestLoom. Utilisez « Supprimer définitivement » sur une ligne pour supprimer cette seule copie : l'action est irréversible.");
    public string AggiornaTesto => T("Aggiorna", "Refresh", "Actualiser");
    public string MostraRipristinatiTesto => T("Mostra anche gli elementi già ripristinati", "Show already restored entries", "Afficher aussi les éléments déjà restaurés");
    public string NessunElementoTesto => T("Il cestino di recupero è vuoto.", "The recovery bin is empty.", "La corbeille de récupération est vide.");
    public string SoloMasterTesto => T("Questa sezione è disponibile solo agli utenti Master.", "This section is available to Master users only.", "Cette section est réservée aux utilisateurs Master.");
    public string SolaLetturaTesto => T(
        "La cartella dati è in sola lettura: puoi guardare le copie ma non ripristinarle.",
        "The data folder is read-only: you can view the copies but not restore them.",
        "Le dossier de données est en lecture seule : vous pouvez consulter les copies mais pas les restaurer.");
    public string RiepilogoTesto => T(
        $"{Disponibili} disponibili · {Ripristinati} già ripristinati",
        $"{Disponibili} available · {Ripristinati} already restored",
        $"{Disponibili} disponibles · {Ripristinati} déjà restaurés");

    private static string T(string it, string en, string fr) => LocalizationService.Instance.Scegli(it, en, fr);

    public RecoveryBinViewModel(AppState state) : this(state, forzaBackground: null)
    {
    }

    /// <summary>Costruttore con l'opzione per i test: <paramref name="forzaBackground"/> forza o esclude la lettura in background
    /// gia' alla costruzione (come in UI reale, dove il costruttore torna subito e l'elenco arriva dopo).</summary>
    internal RecoveryBinViewModel(AppState state, bool? forzaBackground)
    {
        _state = state;
        ForzaBackground = forzaBackground;
        LocalizationService.Instance.PropertyChanged += OnLocalizationChanged;
        Aggiorna();
    }

    partial void OnCaricamentoInCorsoChanged(bool value) => OnPropertyChanged(nameof(MostraNessunElemento));
    partial void OnMessaggioChanged(string? value) => OnPropertyChanged(nameof(HaMessaggio));
    partial void OnMessaggioErroreChanged(string? value) => OnPropertyChanged(nameof(HaMessaggioErrore));

    partial void OnMostraGiaRipristinatiChanged(bool value) => Aggiorna();

    partial void OnRipristinoInCorsoChanged(bool value)
    {
        OnPropertyChanged(nameof(PuoScrivere));
        foreach (var row in Elementi) row.NotificaPuoRipristinare(_state.PuoScrivere && !value);
    }

    /// <summary>Rilegge il cestino. In UI reale la lettura (file e verifica dei payload) gira fuori dal thread UI; l'elenco viene
    /// poi sostituito in blocco. Una nuova chiamata supera le letture in corso: un risultato superato non viene applicato, cosi'
    /// un ripristino o una purga durante la lettura non fa riapparire un record gia' ripristinato, ne' fa perdere gli altri.</summary>
    [RelayCommand]
    private void Aggiorna()
    {
        if (_disposed) return;
        var generazione = Interlocked.Increment(ref _generazioneLettura);
        var paths = _state.CartellaValida && _state.EMaster ? _state.Paths : null;
        var mostraRipristinati = MostraGiaRipristinati;
        if (!InBackground)
        {
            ApplicaElementi(LeggiRecord(paths, mostraRipristinati));
            CaricamentoInCorso = false;
            return;
        }

        CaricamentoInCorso = true;
        _lettura = Task.Run(async () =>
        {
            IReadOnlyList<DomainRecoveryRecord>? records = null;
            Exception? errore = null;
            try { records = LeggiRecord(paths, mostraRipristinati); }
            catch (Exception ex) { errore = ex; }
            GateLetturaPerTest?.Invoke();
            await SuThreadUi(() =>
            {
                if (_disposed || generazione != Volatile.Read(ref _generazioneLettura))
                {
                    Interlocked.Increment(ref _letturaScartate);
                    return;
                }
                if (errore != null)
                {
                    CrashLogService.Registra("Recovery-bin: lettura", errore);
                    MessaggioErrore = T($"Elenco del cestino di recupero non caricato: {errore.Message}", $"Recovery list not loaded: {errore.Message}", $"Liste de récupération non chargée : {errore.Message}");
                }
                else ApplicaElementi(records!);
                CaricamentoInCorso = false;
            });
        });
    }

    /// <summary>Record da mostrare, senza oggetti UI: rilettura del cestino, filtro dei ripristinati, ordine per data di archiviazione.</summary>
    private static IReadOnlyList<DomainRecoveryRecord> LeggiRecord(DataPaths? paths, bool mostraRipristinati)
    {
        IReadOnlyList<DomainRecoveryRecord> records = paths == null ? Array.Empty<DomainRecoveryRecord>() : DomainRecoveryService.GetAll(paths);
        if (!mostraRipristinati) records = records.Where(x => !x.RestoredUtc.HasValue).ToList();
        return records.OrderByDescending(x => x.ArchivedUtc).ToList();
    }

    /// <summary>Sostituisce l'elenco in un'unica notifica (righe nuove con i permessi del momento).</summary>
    private void ApplicaElementi(IReadOnlyList<DomainRecoveryRecord> records)
    {
        Elementi.ReplaceWith(records.Select(record => new RecoveryBinEntryViewModel(record, _state.PuoScrivere && !RipristinoInCorso)));
        NotificaRiepilogo();
    }

    private static Task SuThreadUi(Action azione)
    {
        if (Avalonia.Application.Current == null) { azione(); return Task.CompletedTask; }
        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(azione).GetTask();
    }

    [RelayCommand]
    private Task Ripristina(RecoveryBinEntryViewModel? row) =>
        ComandoAsincrono.EseguiAsync(() => RipristinaCoreAsync(row), "Ripristino dal cestino", m => MessaggioErrore = m);

    private async Task RipristinaCoreAsync(RecoveryBinEntryViewModel? row)
    {
        if (row == null || row.Ripristinato || !_state.EMaster || !_state.PuoScrivere || RipristinoInCorso) return;

        var confermato = await ConfirmService.Chiedi(
            T("Ripristina elemento cancellato", "Restore deleted item", "Restaurer l'élément supprimé"),
            GuidaDecisioni.Componi(
                string.Format(row.VersioneScartata
                    ? T("Questa versione di {0} torna in uso, ma solo se il record non esiste più: {1}", "This version of {0} is used again, but only if the record no longer exists: {1}", "Cette version de {0} est réutilisée, mais seulement si l'enregistrement n'existe plus : {1}")
                    : T("{0} torna al suo posto, com'era quando è stato eliminato: {1}", "{0} goes back in place, as it was when deleted: {1}", "{0} est remis en place, tel qu'au moment de la suppression : {1}"), row.Categoria, row.PercorsoOriginale),
                T("Nulla. Se al suo posto esiste già un record diverso, TestLoom si ferma e non cambia niente.", "Nothing. If a different record already exists in its place, TestLoom stops and changes nothing.", "Rien. Si un enregistrement différent existe déjà à sa place, TestLoom s'arrête et ne modifie rien."),
                T("Sì: il record ripristinato si può eliminare di nuovo.", "Yes: the restored record can be deleted again.", "Oui : l'enregistrement restauré peut être supprimé à nouveau."),
                row.VersioneScartata ? row.Spiegazione : null),
            T("Ripristina", "Restore", "Restaurer"),
            T("Annulla", "Cancel", "Annuler"));
        if (!confermato) return;

        RipristinoInCorso = true;
        Messaggio = null;
        MessaggioErrore = null;
        DomainRecoveryRestoreResult? restored = null;
        try
        {
            using (var tx = WorkflowTransactionService.Begin(_state.Paths, $"restore-domain-recovery:{row.RecoveryId:N}"))
            {
                restored = DomainRecoveryService.Restore(_state.Paths, row.RecoveryId, _state.Config.OperatoreAttivo);
                tx.Commit();
            }
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Ripristino recovery-bin", ex);
            MessaggioErrore = T($"Ripristino non eseguito: {ex.Message}", $"Restore not performed: {ex.Message}", $"Restauration non effectuée : {ex.Message}");
            Aggiorna();
            return;
        }
        finally
        {
            RipristinoInCorso = false;
        }

        try
        {
            // Journal per-device, best effort: stesso comportamento del ripristino dalle Impostazioni.
            DomainRecoveryService.TryRecordRestoreInJournal(_state.RecordJournal, restored!, _state.Config.OperatoreAttivo);
            _state.RicaricaTutto();
            _state.RegistraAudit(
                "RestoreDomainRecovery",
                restored.Record.OriginalFileName,
                $"recovery={restored.Record.RecoveryId:N}; category={restored.Record.Category}; path={restored.Record.OriginalRelativePath}; alreadyPresent={restored.AlreadyPresent}");
            _state.NotificaDatiRicaricati();
            Messaggio = restored.AlreadyPresent
                ? T("Lo stesso record era già presente: non serviva ripristinarlo.", "The exact same record was already present. There was no need to restore it.", "Le même enregistrement était déjà présent : il n'était pas nécessaire de le restaurer.")
                : T("Elemento ripristinato e verificato correttamente.", "Item restored and verified successfully.", "Élément restauré et vérifié avec succès.");
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Refresh dopo ripristino recovery-bin", ex);
            MessaggioErrore = T(
                $"L'elemento è stato ripristinato, ma la schermata non ha potuto riallinearsi: {ex.Message}",
                $"The item was restored, but the screen could not be refreshed: {ex.Message}",
                $"L'élément a été restauré, mais l'écran n'a pas pu être actualisé : {ex.Message}");
        }
        Aggiorna();
    }

    /// <summary>Rimuove per sempre la copia di recovery, senza toccare l'eventuale record già ripristinato al
    /// suo percorso originale (feedback utente 2026-09-18: "non capisco perché elimina definitivamente mi
    /// manda la roba in recovery... ho praticamente due archiviazioni e nulla si elimina mai definitivamente"
    /// — questa è l'azione Master esplicita e separata che la classe di servizio richiede per completare il
    /// ciclo, mai automatica di proposito). A differenza di Ripristina, non c'è nulla da verificare dopo: la
    /// copia semplicemente non esiste più.</summary>
    [RelayCommand]
    private Task Purga(RecoveryBinEntryViewModel? row) =>
        ComandoAsincrono.EseguiAsync(() => PurgaCoreAsync(row), "Eliminazione definitiva dal cestino", m => MessaggioErrore = m);

    private async Task PurgaCoreAsync(RecoveryBinEntryViewModel? row)
    {
        if (row == null || !_state.EMaster || !_state.PuoScrivere || RipristinoInCorso) return;

        var confermato = await ConfirmService.Chiedi(
            T("Eliminare per sempre questa copia?", "Permanently delete this copy?", "Supprimer définitivement la copie de récupération"),
            T($"Eliminare per sempre la copia di {row.Categoria} ('{row.PercorsoOriginale}')?\n\nL'operazione NON è reversibile: se il record è stato eliminato, questa è la copia da cui si potrebbe ripristinarlo. Il record ancora in uso, se esiste, non viene toccato.\n\nNon serve fare spazio: se hai dubbi premi Annulla.",
              $"Permanently delete the recovery copy of {row.Categoria} ('{row.PercorsoOriginale}')?\n\nThis CANNOT be undone: if the record was deleted, this is the copy it could be restored from. The record still in use, if any, is not touched.\n\nThere is no need to free space: if in doubt press Cancel.",
              $"Supprimer définitivement la copie de récupération de {row.Categoria} ('{row.PercorsoOriginale}') ?\n\nCette opération est IRRÉVERSIBLE : si l'enregistrement a été supprimé, c'est la copie qui permettrait de le restaurer. L'enregistrement encore utilisé, s'il existe, n'est pas touché.\n\nInutile de libérer de l'espace : en cas de doute, cliquez sur Annuler."),
            T("Elimina definitivamente", "Delete permanently", "Supprimer définitivement"),
            T("Annulla", "Cancel", "Annuler"));
        if (!confermato) return;

        Messaggio = null;
        MessaggioErrore = null;
        try
        {
            DomainRecoveryService.Purge(_state.Paths, row.RecoveryId, _state.Config.OperatoreAttivo);
            _state.RegistraAudit(
                "PurgeDomainRecovery",
                row.PercorsoOriginale,
                $"recovery={row.RecoveryId:N}; category={row.Categoria}");
            Messaggio = T("Copia eliminata per sempre.", "Copy permanently deleted.", "Copie supprimée définitivement.");
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Eliminazione definitiva recovery-bin", ex);
            MessaggioErrore = T($"Eliminazione non eseguita: {ex.Message}", $"Deletion not performed: {ex.Message}", $"Suppression non effectuée : {ex.Message}");
        }
        Aggiorna();
    }

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(LocalizationService.Lingua) or nameof(LocalizationService.EInglese))) return;
        OnPropertyChanged(nameof(Titolo));
        OnPropertyChanged(nameof(Sottotitolo));
        OnPropertyChanged(nameof(NotaRetention));
        OnPropertyChanged(nameof(AggiornaTesto));
        OnPropertyChanged(nameof(MostraRipristinatiTesto));
        OnPropertyChanged(nameof(NessunElementoTesto));
        OnPropertyChanged(nameof(SoloMasterTesto));
        OnPropertyChanged(nameof(SolaLetturaTesto));
        Aggiorna();
    }

    private void NotificaRiepilogo()
    {
        OnPropertyChanged(nameof(HaElementi));
        OnPropertyChanged(nameof(MostraNessunElemento));
        OnPropertyChanged(nameof(Totale));
        OnPropertyChanged(nameof(Disponibili));
        OnPropertyChanged(nameof(Ripristinati));
        OnPropertyChanged(nameof(RiepilogoTesto));
        OnPropertyChanged(nameof(PuoScrivere));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
    }
}

public partial class RecoveryBinEntryViewModel : ViewModelBase
{
    public DomainRecoveryRecord Record { get; }
    private bool _workspaceWritable;

    public Guid RecoveryId => Record.RecoveryId;
    public bool Ripristinato => Record.RestoredUtc.HasValue;
    public string PercorsoOriginale => Record.OriginalRelativePath;
    public string EliminatoIl => Record.ArchivedUtc == default ? "—" : Record.ArchivedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
    public string EliminatoDa => string.IsNullOrWhiteSpace(Record.ArchivedBy) ? "—" : Record.ArchivedBy;
    public string Dispositivo => string.IsNullOrWhiteSpace(Record.Device) ? "—" : Record.Device;
    public string Categoria => (Record.Category switch
    {
        DomainRecoveryCategory.TestCase => "Test",
        DomainRecoveryCategory.NonConformita => LocalizationService.Instance.Scegli("Non Conformità", "Non-conformity", "Non-conformité"),
        DomainRecoveryCategory.ChangeRequest => "Change Request",
        DomainRecoveryCategory.Segnalazione => LocalizationService.Instance.Scegli("Segnalazione", "Report to classify", "Signalement à classer"),
        DomainRecoveryCategory.CatalogoMaster => LocalizationService.Instance.Scegli("Catalogo master", "Master catalog", "Catalogue maître"),
        _ => Record.Category.ToString()
    }) + (Record.VersioneScartata
        ? LocalizationService.Instance.Scegli(" · versione scartata in un conflitto", " · version discarded in a conflict", " · version écartée dans un conflit")
        : "");
    public string Stato => Ripristinato
        ? LocalizationService.Instance.Scegli(
            $"Ripristinato {Record.RestoredUtc!.Value.ToLocalTime():dd/MM/yyyy HH:mm} da {(string.IsNullOrWhiteSpace(Record.RestoredBy) ? "—" : Record.RestoredBy)}",
            $"Restored {Record.RestoredUtc!.Value.ToLocalTime():dd/MM/yyyy HH:mm} by {(string.IsNullOrWhiteSpace(Record.RestoredBy) ? "—" : Record.RestoredBy)}",
            $"Restauré le {Record.RestoredUtc!.Value.ToLocalTime():dd/MM/yyyy HH:mm} par {(string.IsNullOrWhiteSpace(Record.RestoredBy) ? "—" : Record.RestoredBy)}")
        : LocalizationService.Instance.Scegli("Disponibile", "Available", "Disponible");
    public bool VersioneScartata => Record.VersioneScartata;
    /// <summary>Cosa si puo' fare con questa copia: una versione scartata non si rimette al suo posto finche' il record esiste.</summary>
    public string Spiegazione => Record.Category == DomainRecoveryCategory.CatalogoMaster
        ? LocalizationService.Instance.Scegli("Voce di catalogo: puoi rileggerla e correggere a mano il catalogo; non si ripristina da qui.",
            "Catalog entry: you can read it and correct the catalog by hand; it cannot be restored from here.",
            "Entrée de catalogue : vous pouvez la relire et corriger le catalogue à la main ; elle ne se restaure pas d'ici.")
        : VersioneScartata
            ? LocalizationService.Instance.Scegli("Versione scartata: serve per rileggere i dati. «Ripristina» funziona solo se il record non esiste più.",
                "Discarded version: use it to read the data. \"Restore\" works only if the record no longer exists.",
                "Version écartée : elle sert à relire les données. « Restaurer » ne fonctionne que si l'enregistrement n'existe plus.")
            : LocalizationService.Instance.Scegli("Record eliminato: «Ripristina» lo rimette al suo posto.",
                "Deleted record: \"Restore\" puts it back in place.",
                "Enregistrement supprimé : « Restaurer » le remet en place.");

    [ObservableProperty] private bool contenutoVisibile;
    partial void OnContenutoVisibileChanged(bool value)
    {
        OnPropertyChanged(nameof(Contenuto));
        OnPropertyChanged(nameof(ContenutoTesto));
    }
    public string ContenutoTesto => ContenutoVisibile
        ? LocalizationService.Instance.Scegli("Nascondi contenuto", "Hide content", "Masquer le contenu")
        : LocalizationService.Instance.Scegli("Vedi contenuto", "View content", "Voir le contenu");
    /// <summary>Contenuto in forma leggibile, composto solo quando viene richiesto.</summary>
    public string? Contenuto => ContenutoVisibile ? DomainRecoveryService.AnteprimaContenuto(Record) : null;
    [RelayCommand] private void MostraContenuto() => ContenutoVisibile = !ContenutoVisibile;

    public string RipristinaTesto => LocalizationService.Instance.Scegli("Ripristina", "Restore", "Restaurer");
    public bool PuoRipristinare => !Ripristinato && _workspaceWritable && Record.Category != DomainRecoveryCategory.CatalogoMaster;

    /// <summary>Consentita anche su una copia già ripristinata (a differenza di PuoRipristinare): a quel
    /// punto la copia di recovery è solo un backup ormai ridondante col record già tornato al suo posto, e
    /// deve poter comunque essere eliminata per sempre.</summary>
    public string PurgaTesto => LocalizationService.Instance.Scegli("Elimina definitivamente", "Delete permanently", "Supprimer définitivement");
    public bool PuoPurgare => _workspaceWritable;

    public RecoveryBinEntryViewModel(DomainRecoveryRecord record, bool workspaceWritable)
    {
        Record = record;
        _workspaceWritable = workspaceWritable;
    }

    public void NotificaPuoRipristinare(bool workspaceWritable)
    {
        _workspaceWritable = workspaceWritable;
        OnPropertyChanged(nameof(PuoRipristinare));
        OnPropertyChanged(nameof(PuoPurgare));
    }
}
