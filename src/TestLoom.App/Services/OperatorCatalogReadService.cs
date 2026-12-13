using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Esito a tre stati della lettura del catalogo operatori. Un elenco vuoto NON significa "primo avvio":
/// solo <see cref="VuotoCertificato"/> consente il bootstrap del primo Master.</summary>
public enum StatoCatalogoOperatori
{
    /// <summary>Catalogo letto integralmente con almeno un operatore.</summary>
    Completo,
    /// <summary>Catalogo non (ancora) leggibile o non certificabile: errore I/O/parse, consegna parziale di OneDrive,
    /// Phase D avviata ma non pronta, placeholder cloud, elenco vuoto in una cartella con segni di installazione esistente.</summary>
    Incompleto,
    /// <summary>Workspace davvero nuovo: nessun operatore in nessuna sorgente e nessun segno di installazione esistente.</summary>
    VuotoCertificato
}

public sealed record LetturaCatalogoOperatori(StatoCatalogoOperatori Stato, IReadOnlyList<Operatore> Operatori, string? Motivo)
{
    public bool EIncompleto => Stato == StatoCatalogoOperatori.Incompleto;

    /// <summary>Vero quando lo stato <see cref="StatoCatalogoOperatori.VuotoCertificato"/> deriva da un operatori.json "[]" VALIDO e STABILE
    /// (non da un file assente): il primo Master e' consentito solo con conferma esplicita dell'utente e viene sempre registrato in audit.</summary>
    public bool DaFileVuotoStabile { get; init; }
}

/// <summary>Esito del riallineamento dell'operatore corrente (AppState.RiallineaOperatoreCorrente).</summary>
public enum EsitoRiallineamentoOperatore
{
    Trovato,
    /// <summary>Catalogo letto integralmente: nome assente o operatore disattivo.</summary>
    AssenteCertificato,
    /// <summary>Catalogo non letto: nessuna conclusione sull'operatore.</summary>
    NonVerificabile
}

/// <summary>Lettura del catalogo operatori con distinzione fra "vuoto certificato", "completo" e "incompleto" (P0 C2/C3).</summary>
public static class OperatorCatalogReadService
{
    private const FileAttributes AttributiPlaceholder = CloudPlaceholder.Attributi;

    public static LetturaCatalogoOperatori Leggi(string? root, Func<List<Operatore>>? loader = null)
    {
        var lettura = LeggiInterno(root, loader);
        if (!lettura.EIncompleto) Interlocked.Exchange(ref _ultimoMotivoLoggato, null);
        return lettura;
    }

    private static LetturaCatalogoOperatori LeggiInterno(string? root, Func<List<Operatore>>? loader)
    {
        if (string.IsNullOrWhiteSpace(root))
            return Incompleto("Cartella condivisa non indicata.");
        try
        {
            var paths = new DataPaths(root);
            var motivoPlaceholder = TrovaPlaceholder(paths);
            if (motivoPlaceholder != null) return Incompleto(motivoPlaceholder);

            var faseDAvviata = FaseDAvviata(root);
            if (faseDAvviata && !PhaseDMasterBootstrapService.IsReady(root))
                return Incompleto("Catalogo Phase D avviato ma manifest.json/ready.json non ancora completi o non leggibili.");

            if (!faseDAvviata && !File.Exists(paths.OperatoriFile))
            {
                var segno = TrovaSegniInstallazione(paths, faseD: false);
                return segno != null
                    ? Incompleto($"operatori.json assente ma la cartella contiene segni di un'installazione esistente ({segno}).")
                    : new LetturaCatalogoOperatori(StatoCatalogoOperatori.VuotoCertificato, Array.Empty<Operatore>(), null);
            }

            List<Operatore> lista;
            try
            {
                lista = loader != null ? loader() : new MasterDataRepository<Operatore>(paths.OperatoriFile).Load();
            }
            catch (Exception ex)
            {
                return Incompleto($"Lettura del catalogo operatori non riuscita: {ex.GetType().Name}: {ex.Message}");
            }

            if (lista.Count > 0)
                return new LetturaCatalogoOperatori(StatoCatalogoOperatori.Completo, lista, null);

            // operatori.json ESISTE ma non contiene operatori (vuoto, "[]", svuotato da una consegna parziale o da un'antivirus): non e'
            // un workspace nuovo, e' un catalogo che non si puo' certificare. Solo l'ASSENZA del file (e di ogni altro segno di
            // installazione) certifica un workspace davvero nuovo: altrimenti un secondo PC creerebbe un secondo Master.
            if (!faseDAvviata && File.Exists(paths.OperatoriFile))
            {
                // "[]" VALIDO e STABILE (cartella demo/ripulita/vecchia) non deve bloccare per sempre il FirstRun; 0 byte, troncato o
                // corrotto restano Incompleto. Stabile = stesso contenuto/dimensione/mtime per almeno SogliaStabilita, nessun segno di
                // installazione e sincronizzazione ferma.
                var esitoVuoto = ValutaFileVuotoStabile(paths);
                return esitoVuoto.Stabile
                    ? new LetturaCatalogoOperatori(StatoCatalogoOperatori.VuotoCertificato, lista, null) { DaFileVuotoStabile = true }
                    : Incompleto("operatori.json presente ma senza operatori: " + esitoVuoto.Motivo);
            }

            var segnoVuoto = TrovaSegniInstallazione(paths, faseD: faseDAvviata);
            return segnoVuoto != null
                ? Incompleto($"Elenco operatori vuoto ma la cartella contiene segni di un'installazione esistente ({segnoVuoto}).")
                : new LetturaCatalogoOperatori(StatoCatalogoOperatori.VuotoCertificato, lista, null);
        }
        catch (Exception ex)
        {
            return Incompleto($"Verifica del catalogo operatori non riuscita: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Riverifica, subito prima di creare un Master, che il workspace sia ancora certificato vuoto. Rilegge sempre davvero dal
    /// disco: nessun loader in memoria (una lista gia' caricata non puo' provare che il file sia ancora vuoto).</summary>
    public static bool ECertificatoVuoto(string? root) => Leggi(root).Stato == StatoCatalogoOperatori.VuotoCertificato;

    /// <summary>Condizioni di sincronizzazione per creare il primo Master: OneDrive fermo (nessun upload pendente registrato o
    /// misurato, nessun blocco di sola lettura) e nessun'altra postazione attiva nello scambio di handshake (un altro PC che sta
    /// scrivendo sulla cartella potrebbe star gia' creando il Master).</summary>
    public static (bool Idle, string Motivo) SincronizzazioneIdlePerPrimoMaster(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return (false, "cartella non indicata");
        try
        {
            if (OneDriveSyncGate.Attivo(root)) return (false, OneDriveSyncGate.Motivo(root) ?? "OneDrive non allineato");
            if (OneDriveSync.Servizio.Applicabile(root))
            {
                var registrato = OneDriveSync.Servizio.PendenteRegistrato(root);
                if (registrato is { NumeroFile: > 0 }) return (false, $"{registrato.NumeroFile} file in attesa di caricamento");
                if (OneDriveSync.CodaMisurataPer(root) && OneDriveSync.ModificheInCoda > 0) return (false, $"{OneDriveSync.ModificheInCoda} modifiche in coda di caricamento");
            }
            var handshake = new SyncHandshakeService(root, DeviceIdentityService.GetOrCreate(), "").Valuta();
            if (handshake.Attive > 0) return (false, $"{handshake.Attive} altra/e postazione/i attiva/e su questa cartella");
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, "stato di sincronizzazione non verificabile: " + ex.Message);
        }
    }

    /// <summary>Tempo minimo di osservazione invariata di un operatori.json "[]" prima di considerarlo stabile.</summary>
    internal static TimeSpan SogliaStabilita { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Orologio sostituibile nei test.</summary>
    internal static Func<DateTime> AdessoUtc { get; set; } = () => DateTime.UtcNow;

    private sealed record Osservazione(long Lunghezza, DateTime UltimaModificaUtc, string Hash, DateTime PrimaVoltaUtc);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Osservazione> _osservazioniVuoto =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Solo test: dimentica le osservazioni di stabilita'.</summary>
    internal static void AzzeraOsservazioniVuoto() => _osservazioniVuoto.Clear();

    private static (bool Stabile, string Motivo) ValutaFileVuotoStabile(DataPaths paths)
    {
        var file = paths.OperatoriFile;
        byte[] contenuto;
        FileInfo info;
        try
        {
            info = new FileInfo(file);
            contenuto = File.ReadAllBytes(file);
        }
        catch (Exception ex) { return (false, "lettura non riuscita: " + ex.GetType().Name); }

        // 0 byte, troncato, corrotto, "null" o non-array: mai certificabile.
        if (contenuto.Length == 0) return (false, "file di 0 byte (vuoto o consegna parziale): non certificabile come workspace nuovo.");
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(contenuto, new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = false });
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array || doc.RootElement.GetArrayLength() != 0)
                return (false, "contenuto non e' un elenco vuoto valido: non certificabile come workspace nuovo.");
        }
        catch (System.Text.Json.JsonException) { return (false, "contenuto troncato o corrotto: non certificabile come workspace nuovo."); }

        var segno = TrovaSegniInstallazione(paths, faseD: false);
        if (segno != null) return (false, $"la cartella contiene segni di un'installazione esistente ({segno}).");

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contenuto));
        var adesso = AdessoUtc();
        var chiave = Path.GetFullPath(file);
        var osservazione = _osservazioniVuoto.AddOrUpdate(chiave,
            _ => new Osservazione(info.Length, info.LastWriteTimeUtc, hash, adesso),
            (_, prec) => prec.Lunghezza == info.Length && prec.UltimaModificaUtc == info.LastWriteTimeUtc && prec.Hash == hash
                ? prec
                : new Osservazione(info.Length, info.LastWriteTimeUtc, hash, adesso));
        var trascorso = adesso - osservazione.PrimaVoltaUtc;
        if (trascorso < SogliaStabilita)
            return (false, $"elenco vuoto '[]' osservato da {Math.Max(0, (int)trascorso.TotalSeconds)} s: attendo la stabilita' ({(int)SogliaStabilita.TotalSeconds} s) prima di certificarlo.");

        var sync = SincronizzazioneIdlePerPrimoMaster(paths.Root);
        if (!sync.Idle) return (false, "sincronizzazione non ferma: " + sync.Motivo);
        return (true, "");
    }

    private static string? _ultimoMotivoLoggato;

    private static LetturaCatalogoOperatori Incompleto(string motivo)
    {
        // Un solo log per motivo consecutivo: il refresh periodico non deve riempire la diagnostica.
        if (!string.Equals(Interlocked.Exchange(ref _ultimoMotivoLoggato, motivo), motivo, StringComparison.Ordinal))
            DiagnosticTraceService.Registra("Operatore.CatalogoIncompleto", motivo);
        return new LetturaCatalogoOperatori(StatoCatalogoOperatori.Incompleto, Array.Empty<Operatore>(), motivo);
    }

    private static string? TrovaPlaceholder(DataPaths paths)
    {
        foreach (var file in new[]
                 {
                     paths.OperatoriFile, paths.VersionManifestFile,
                     PhaseDMasterJournalService.ManifestPath(paths.Root), PhaseDMasterBootstrapService.ReadyPath(paths.Root)
                 })
        {
            if (!File.Exists(file)) continue;
            if ((File.GetAttributes(file) & AttributiPlaceholder) != 0)
                return $"'{Path.GetFileName(file)}' e' un segnaposto cloud non ancora scaricato.";
        }
        return null;
    }

    /// <summary>Phase D e' "avviata" se esiste una qualunque traccia in _ditm/master-v2 (manifest, ready, segmenti, bootstrap).</summary>
    private static bool FaseDAvviata(string root)
    {
        var faseD = PhaseDMasterJournalService.PhaseDRoot(root);
        if (!Directory.Exists(faseD)) return false;
        return Directory.EnumerateFiles(faseD, "*", SearchOption.AllDirectories).Any();
    }

    /// <summary>Primo segno di un'installazione preesistente, che l'inizializzazione di un workspace vuoto da sola non produce
    /// (l'init scrive version-manifest/workspace-id/ready/segmento del PROPRIO device: non contano come segno).</summary>
    private static string? TrovaSegniInstallazione(DataPaths paths, bool faseD)
    {
        if (!faseD)
        {
            if (File.Exists(paths.VersionManifestFile)) return "version-manifest.json";
            if (File.Exists(WorkspaceIdentityService.SharedIdFile(paths))) return "workspace-id.json";
        }
        else
        {
            var journal = PhaseDMasterJournalService.JournalRoot(paths.Root);
            if (Directory.Exists(journal))
            {
                var proprio = DeviceIdentityService.GetOrCreate();
                foreach (var dir in Directory.EnumerateDirectories(journal))
                    if (!string.Equals(Path.GetFileName(dir), proprio, StringComparison.OrdinalIgnoreCase))
                        return "journal di un altro device";
            }
        }

        foreach (var file in new[]
                 {
                     paths.RequisitiFile, paths.FunzionalitaFile, paths.EcuFile, paths.GammaFile, paths.CategorieFile,
                     paths.VeicoliFile, paths.StrumentiFile, paths.TestTemplateFile
                 })
            if (File.Exists(file)) return Path.GetFileName(file);

        foreach (var dir in new[] { paths.TestCasesDir, paths.NonConformitaDir, paths.ChangeRequestDir, paths.SegnalazioniDir })
            if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any())
                return Path.GetFileName(dir);
        return null;
    }
}
