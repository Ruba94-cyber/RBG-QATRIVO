using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using TestLoom.App.Services;

namespace TestLoom.App.Views;

/// <summary>
/// Viewer puramente diagnostico. Non modifica indici, attributi, journal,
/// backup o file operativi; la scansione metadata avviene fuori dal thread UI.
/// </summary>
public partial class WorkspaceDiagnosticsWindow : Window
{
    private readonly string _sharedRoot;
    private readonly string? _backupEsterno;
    private bool _busy;

    public WorkspaceDiagnosticsWindow() : this("", null) { }

    public WorkspaceDiagnosticsWindow(string sharedRoot, string? backupEsterno)
    {
        _sharedRoot = sharedRoot;
        _backupEsterno = backupEsterno;
        InitializeComponent();
        AdattamentoDialogo.Registra(this);
        Opened += OnOpened;
    }

    private static StorageHealthService? Salute => StorageHealthService.Current;

    private async void OnOpened(object? sender, EventArgs e)
    {
        MasterPanel.IsVisible = MasterExpander.IsVisible = StorageHealthService.DiagnosticState?.EMaster == true && Salute != null;
        MostraStatoStorage(Salute?.Latest ?? StorageHealthSnapshot.Unchecked);
        // La verifica gira in background: la finestra non si blocca e si aggiorna a fine controllo.
        var salute = Salute;
        if (salute != null)
        {
            try { MostraStatoStorage(await salute.RunAsync("apertura-diagnostica")); }
            catch (Exception ex) { CrashLogService.Registra("Stato storage (apertura finestra)", ex); }
        }
        await RefreshAsync();
    }

    private void MostraStatoStorage(StorageHealthSnapshot s)
    {
        StatoBadge.Background = Brush.Parse(StorageHealthText.ChipColorHex(s.State.State));
        StatoBadgeText.Text = StorageHealthText.StateLabel(s.State.State, s.CheckedUtc != default);
        var (titolo, azioni) = StorageHealthText.Sintesi(s);
        SintesiTitolo.Text = titolo;
        SintesiPassi.Text = string.Join(Environment.NewLine + Environment.NewLine, azioni.Select(a => "• " + a));
        OneDrivePanel.IsVisible = s.PendingUploadFiles.Count > 0;
        OneDriveFile.Text = string.Format(LocalizationService.Instance.Traduci("SaluteOneDriveFileFmt"), string.Join(", ", s.PendingUploadFiles));
        StatoRighe.Text = string.Join(Environment.NewLine, StorageHealthText.Rows(s).Select(r => $"{r.Label}: {r.Value}")) +
                          Environment.NewLine + string.Format(LocalizationService.Instance.Traduci("SaluteControllatoFmt"),
                              StorageHealthText.Time(s.CheckedUtc), (int)s.Duration.TotalMilliseconds, s.Trigger);
    }

    private async Task EseguiDiag(Func<Task<string>> azione)
    {
        SetDiagBusy(true);
        MasterEsito.Text = LocalizationService.Instance.Traduci("SaluteDiagInCorso");
        try { MasterEsito.Text = await azione(); }
        catch (Exception ex)
        {
            CrashLogService.Registra("Diagnostica e recovery", ex);
            MasterEsito.Text = ex.Message;
        }
        finally { SetDiagBusy(false); }
    }

    private void SetDiagBusy(bool busy)
    {
        foreach (var b in new[] { BtnVerifica, BtnRiconcilia, BtnBaseline, BtnBackup, BtnEsporta, BtnAnteprima, BtnRipristinaTx, BtnRegistro }) b.IsEnabled = !busy;
    }

    private static string T(string k) => LocalizationService.Instance.Traduci(k);

    /// <summary>Un solo pulsante per tutti: ricontrolla; se chi preme e' Master, chiude anche i salvataggi interrotti per i quali ci sono prove (mai forzando).</summary>
    private void OnOneDriveMostra(object? sender, RoutedEventArgs e)
    {
        try
        {
            var rel = Salute?.Latest.PendingUploadFiles.FirstOrDefault();
            if (rel == null) return;
            var full = Path.GetFullPath(Path.Combine(_sharedRoot, rel));
            var arg = File.Exists(full) ? $"/select,\"{full}\"" : $"\"{Path.GetDirectoryName(full)}\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", arg) { UseShellExecute = false });
        }
        catch (Exception ex) { CrashLogService.Registra("Mostra file OneDrive in attesa", ex); }
    }

    private async void OnOneDriveRiprova(object? sender, RoutedEventArgs e) => await RiprovaOneDriveAsync();

    private async Task RiprovaOneDriveAsync()
    {
        var salute = Salute; if (salute == null) return;
        try
        {
            var od = await Task.Run(() => OneDriveSync.Servizio.ControllaESollecita(_sharedRoot));
            MostraStatoStorage(await salute.RunAsync("onedrive-riprova"));
            var extra = (od.ClienteAvviato ? T("SaluteOneDriveAvviato") + " " : "") +
                        (od.Scomparsi > 0 ? string.Format(T("SaluteOneDriveScompariFmt"), od.Scomparsi) + " " : "");
            SistemaTuttoEsito.Text = extra + (od.Chiuso ? T("SaluteSistemaTuttoOneDriveChiuso")
                : !od.ClientAttivo && !od.NessunPendente ? T("SaluteSistemaTuttoOneDriveSpento")
                : od.Restanti.Count > 0 ? string.Format(T("SaluteSistemaTuttoOneDriveRestaFmt"), string.Join(", ", od.Restanti.Take(5)))
                : T("SaluteSistemaTuttoOk"));
        }
        catch (Exception ex) { CrashLogService.Registra("Riprova OneDrive", ex); }
    }

    /// <summary>L'utente ha visto OneDrive "Aggiornato": chiude il promemoria locale. Non tocca nessun dato condiviso.</summary>
    private async void OnOneDriveChiudi(object? sender, RoutedEventArgs e)
    {
        var salute = Salute; if (salute == null) return;
        try
        {
            await Task.Run(() => OneDriveSync.Servizio.ChiudiPromemoriaSuConfermaUtente(_sharedRoot));
            MostraStatoStorage(await salute.RunAsync("onedrive-chiuso"));
            SistemaTuttoEsito.Text = T("SaluteOneDriveChiusoManuale");
        }
        catch (Exception ex) { CrashLogService.Registra("Chiudi promemoria OneDrive", ex); }
    }

    private async void OnSistemaTutto(object? sender, RoutedEventArgs e)
    {
        BtnSistemaTutto.IsEnabled = false;
        SistemaTuttoEsito.Text = T("SaluteDiagInCorso");
        try
        {
            var salute = Salute;
            if (salute == null) { SistemaTuttoEsito.Text = T("SaluteSistemaTuttoNonDisp"); return; }
            // 1) OneDrive: azione reale sui file annotati come da caricare (chiude il promemoria se allineati, altrimenti sollecita).
            var od = await Task.Run(() => OneDriveSync.Servizio.ControllaESollecita(_sharedRoot));
            var s = await salute.RunAsync("sistema-tutto");
            var master = StorageHealthService.DiagnosticState?.EMaster == true;
            if (master && s.State.State != OperationalState.Online) await salute.ReconcileAsync();
            s = salute.Latest;
            MostraStatoStorage(s);
            var righe = new List<string>();
            if (od.Chiuso) righe.Add(T("SaluteSistemaTuttoOneDriveChiuso"));
            else if (!od.ClientAttivo && !od.NessunPendente) righe.Add(T("SaluteSistemaTuttoOneDriveSpento"));
            if (od.ClienteAvviato) righe.Insert(0, T("SaluteOneDriveAvviato"));
            if (od.Scomparsi > 0) righe.Insert(0, string.Format(T("SaluteOneDriveScompariFmt"), od.Scomparsi));
            else if (od.Restanti.Count > 0) righe.Add(string.Format(T("SaluteSistemaTuttoOneDriveRestaFmt"), string.Join(", ", od.Restanti.Take(5))));
            if (s.State.State == OperationalState.Online) righe.Add(T("SaluteSistemaTuttoOk"));
            else if (righe.Count == 0) righe.Add(T("SaluteSistemaTuttoAncora"));
            SistemaTuttoEsito.Text = string.Join(" ", righe);
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Controlla e sistema ora", ex);
            SistemaTuttoEsito.Text = T("SaluteSistemaTuttoNonDisp");
        }
        finally { BtnSistemaTutto.IsEnabled = true; }
    }

    private async void OnDiagVerifica(object? sender, RoutedEventArgs e) => await EseguiDiag(async () =>
    {
        var s = await Salute!.RunAsync("diagnostica-manuale");
        MostraStatoStorage(s);
        return string.Format(T("SaluteDiagVerificaFattaFmt"), StorageHealthText.StateLabel(s.State.State));
    });

    private async void OnDiagRiconcilia(object? sender, RoutedEventArgs e) => await EseguiDiag(async () =>
    {
        var r = await Salute!.ReconcileAsync();
        MostraStatoStorage(Salute.Latest);
        return r.Summary;
    });

    private async void OnDiagBaseline(object? sender, RoutedEventArgs e) => await EseguiDiag(async () =>
    {
        var stato = StorageHealthService.DiagnosticState;
        if (stato == null || !stato.EMaster) return T("SaluteDiagSoloMaster");
        var r = await Salute!.AcceptNewBaselineAsync(stato.Config.OperatoreAttivo, () => stato.EMaster, stato.RegistraAudit);
        MostraStatoStorage(Salute.Latest);
        return string.Format(T(r.Accepted ? "SaluteDiagBaselineEsitoFmt" : "SaluteDiagBaselineRifiutataFmt"), r.Message);
    });

    private async void OnDiagBackup(object? sender, RoutedEventArgs e) => await EseguiDiag(async () =>
    {
        try
        {
            var path = await Task.Run(() => BackupService.CreaOra(new DataPaths(_sharedRoot), DateTime.Now));
            return string.Format(T("SaluteDiagBackupFattoFmt"), path);
        }
        catch (Exception ex) { return string.Format(T("SaluteDiagBackupErroreFmt"), ex.Message); }
    });

    private async void OnDiagEsporta(object? sender, RoutedEventArgs e) => await EseguiDiag(async () =>
    {
        var stato = StorageHealthService.DiagnosticState;
        if (stato == null) return T("SaluteDiagSoloMaster");
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("SaluteDiagSalvaTitolo"),
            SuggestedFileName = $"TestLoom_Diagnostica_{DateTime.Now:yyyyMMdd_HHmmss}",
            DefaultExtension = "zip",
            FileTypeChoices = new[] { new FilePickerFileType("ZIP") { Patterns = new[] { "*.zip" } } }
        });
        var percorso = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(percorso)) return "";
        var esito = await new EsportazioneInBackground().EseguiAsync(percorso,
            (temporaneo, ct) => File.WriteAllBytes(temporaneo, DiagnosticExportService.GeneraZip(stato, ct)));
        return esito.Stato == StatoEsportazione.Completata
            ? string.Format(T("SaluteDiagExportFattoFmt"), percorso)
            : string.Format(T("SaluteDiagExportErroreFmt"), esito.Errore?.Message);
    });

    private async void OnDiagAnteprima(object? sender, RoutedEventArgs e) => await EseguiDiag(async () =>
    {
        var items = await Salute!.PreviewRepairsAsync();
        return items.Count == 0
            ? T("SaluteDiagAnteprimaVuota")
            : string.Join(Environment.NewLine, items.Select(i => string.Format(T("SaluteDiagAnteprimaRigaFmt"), i.Device, i.Description, i.Explanation)));
    });

    // Azione guidata in due passi: il primo clic elenca le transazioni abbandonate, il secondo (esplicito) esegue il ripristino verificato per hash.
    private IReadOnlyList<AbandonedTransactionInfo>? _txDaRipristinare;
    private IReadOnlyList<AbandonedTransactionInfo>? _txDaConfermare;

    private async void OnDiagRipristinaTx(object? sender, RoutedEventArgs e) => await EseguiDiag(async () =>
    {
        var stato = StorageHealthService.DiagnosticState;
        if (stato == null || !stato.EMaster) return T("SaluteDiagSoloMaster");
        var salute = Salute!;
        if (_txDaRipristinare == null || _txDaRipristinare.Count == 0)
        {
            var elenco = await salute.ListAbandonedTransactionsAsync();
            if (elenco.Count == 0) return T("SaluteDiagRipristinaTxNessuna");
            _txDaRipristinare = elenco;
            var righe = string.Join(Environment.NewLine, elenco.Select(t => string.Format(T("SaluteDiagRipristinaTxRigaFmt"),
                t.Device, t.Operator, t.StartedUtc.ToLocalTime().ToString("g"), t.Stato)));
            return string.Format(T("SaluteDiagRipristinaTxConfermaFmt"), righe);
        }
        var daFare = _txDaRipristinare;
        _txDaRipristinare = null;
        // Terzo passo: le transazioni il cui marker e' fermo da meno di 10 minuti hanno richiesto una conferma ESPLICITA (eta', operatore, PC
        // mostrati); questo clic e' quella conferma.
        var confermate = _txDaConfermare;
        _txDaConfermare = null;
        var esiti = new List<string>();
        var daConfermare = new List<AbandonedTransactionInfo>();
        foreach (var t in daFare)
        {
            var conferma = confermate?.Any(c => c.Id == t.Id) == true;
            var r = await salute.RestoreAbandonedTransactionAsync(t.Id, stato.Config.OperatoreAttivo, () => stato.EMaster, stato.RegistraAudit,
                confermaMarkerRecente: conferma);
            if (r.NeedsConfirmation) daConfermare.Add(t);
            esiti.Add(string.Format(T("SaluteDiagRipristinaTxEsitoFmt"), t.Device, r.Message));
        }
        MostraStatoStorage(salute.Latest);
        if (daConfermare.Count > 0)
        {
            _txDaRipristinare = daConfermare;
            _txDaConfermare = daConfermare;
            esiti.Add(T("SaluteDiagRipristinaTxRiconfermaTesto"));
        }
        return string.Join(Environment.NewLine, esiti);
    });

    private async void OnDiagRegistro(object? sender, RoutedEventArgs e) => await EseguiDiag(() =>
    {
        var log = Salute!.Log;
        return Task.FromResult(string.Join(Environment.NewLine, log.TakeLast(50).Select(l => $"{l.Utc.ToLocalTime():HH:mm:ss} [{l.Kind}] {l.Message}")));
    });

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        RefreshButton.IsEnabled = false;
        StatusText.Text = LocalizationService.Instance.Traduci("WsDiagScansioneInCorsoTesto");
        string prefisso = "";
        try
        {
            // 6.7.1: cartella dati in uso e modalità condivisa, stesse fonti del file di esportazione. Fuori dal thread UI.
            var intestazione = await Task.Run(() => WorkspaceDiagnosticSnapshotService.IntestazioneCartella(_sharedRoot));
            prefisso = string.Join(Environment.NewLine, intestazione) + Environment.NewLine + Environment.NewLine;
            var snapshot = await Task.Run(() =>
                WorkspaceDiagnosticSnapshotService.Collect(_sharedRoot, _backupEsterno));
            DetailsText.Text = prefisso + snapshot.Format();
            StatusText.Text = snapshot.Available
                ? string.Format(LocalizationService.Instance.Traduci("WsDiagFotografiaCompletataFmt"), snapshot.Warnings.Count)
                : LocalizationService.Instance.Traduci("WsDiagCartellaNonDisponibileTesto");
        }
        catch (Exception ex)
        {
            DetailsText.Text = prefisso + LocalizationService.Instance.Traduci("WsDiagNonCompletataPrefisso") + ex.Message +
                Environment.NewLine + LocalizationService.Instance.Traduci("WsDiagNessunDatoModificatoTesto");
            StatusText.Text = LocalizationService.Instance.Traduci("WsDiagNonDisponibileTesto");
            CrashLogService.Registra("Centro integrità locale", ex);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _busy = false;
        }
    }

    private async void OnRefresh(object? sender, RoutedEventArgs e) => await RefreshAsync();
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
