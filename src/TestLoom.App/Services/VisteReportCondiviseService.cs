namespace TestLoom.App.Services;

/// <summary>
/// Viste della Matrice Report condivise dal team (feedback utente 2026-11-27, punto 1): un solo file nella cartella dati,
/// <c>_ditm/ui/viste-report-condivise.json</c>, accanto al layout Home del team (<see cref="HomeTeamLayoutService"/>), con lo
/// stesso schema di protezione: lettura che non lancia mai, scrittura sotto <see cref="DomainRecordCommitLock"/> e
/// <see cref="JsonIo.WriteAtomic{T}"/>.
/// </summary>
/// <remarks>
/// Ogni operazione (pubblica, aggiorna, elimina) rilegge il file DENTRO il lock e applica solo la propria modifica alla
/// lista appena letta: due pubblicazioni concorrenti si sommano invece di sostituirsi (nessun "vince l'ultimo" sull'intera
/// lista). Se un altro PC/processo sostituisce il file fra la lettura e il rename finale, WriteAtomic lo rileva
/// (<see cref="DestinazioneModificataDuranteScritturaException"/>) e l'operazione si ripete sulla versione nuova.
/// Fra PC diversi su cartella sincronizzata il lock resta locale (vedi <see cref="TestCaseCommitLock"/>): due scritture
/// nella stessa finestra di sincronizzazione possono ancora produrre una copia di conflitto OneDrive.
///
/// Permessi: chiunque possa scrivere sulla cartella dati (non Viewer) pubblica; modifica ed eliminazione solo per l'autore o
/// un Master, verificate qui sulla versione letta sotto lock e non solo dai comandi della UI.
/// </remarks>
public static class VisteReportCondiviseService
{
    /// <summary>Versione dello schema del file. Una versione diversa viene ignorata, non interpretata.</summary>
    public const int SchemaCorrente = 1;

    /// <summary>Identificativo del file nei messaggi e nel lock di commit.</summary>
    public const string ElementoId = "viste-report-condivise";

    /// <summary>Tentativi massimi quando un altro PC sostituisce il file durante la scrittura.</summary>
    private const int TentativiMassimi = 3;

    /// <summary>Solo per i test: eseguito dentro il lock, dopo la rilettura e prima della scrittura.</summary>
    internal static Action<string>? DentroIlLockTestHook;

    public static string PercorsoFile(DataPaths paths) =>
        Path.Combine(paths.Root, "_ditm", "ui", "viste-report-condivise.json");

    /// <summary>Legge le viste del team senza lanciare: file assente = nessuna vista; corrotto, schema sconosciuto o cartella
    /// non raggiungibile = esito <see cref="StatoVisteTeam.NonLeggibile"/> con il motivo. Le viste personali non ne dipendono.</summary>
    public static LetturaVisteTeam Leggi(DataPaths? paths)
    {
        if (paths == null) return LetturaVisteTeam.Illeggibile("cartella dati non configurata");
        try
        {
            var percorso = PercorsoFile(paths);
            if (!File.Exists(percorso)) return LetturaVisteTeam.NessunFile;

            var documento = JsonIo.TryRead<VisteReportDocumento>(percorso, out var errore);
            if (documento == null) return LetturaVisteTeam.Illeggibile(errore ?? "file non leggibile");
            if (documento.Schema != SchemaCorrente)
                return LetturaVisteTeam.Illeggibile($"schema {documento.Schema} non supportato");
            // Documento GREZZO: le voci incomplete (modifica manuale, scrittura parziale) restano nel documento e Muta lo riscrive
            // com'e'; solo l'elenco per la visualizzazione (LetturaVisteTeam.Viste) le esclude. Le proprieta' sconosciute di una
            // versione successiva restano in ExtensionData.
            documento.Viste ??= new List<VistaReportCondivisa>();
            return new LetturaVisteTeam(StatoVisteTeam.Valido, documento, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LetturaVisteTeam.Illeggibile(ex.Message);
        }
    }

    /// <summary>Vero se l'operatore corrente puo' modificare o eliminare la vista: autore (confronto senza maiuscole) o Master.</summary>
    public static bool PuoModificare(AppState state, VistaReportCondivisa vista) =>
        state.OperatoreCorrente != null &&
        (state.EMaster || string.Equals(vista.Autore, state.OperatoreCorrente.Nome, StringComparison.OrdinalIgnoreCase));

    /// <summary>Pubblica una nuova vista del team (copia dei valori passati). Autore = operatore corrente.</summary>
    public static VistaReportCondivisa Pubblica(AppState state, string nome, IReadOnlyDictionary<string, string?> valori,
        TimeSpan? timeoutLock = null)
    {
        nome = NomeValido(nome);
        ArgumentNullException.ThrowIfNull(valori);
        var autore = VerificaPuoScrivere(state, "Pubblicazione vista Report del team");
        var adesso = DateTime.UtcNow;
        var nuova = new VistaReportCondivisa
        {
            Id = Guid.NewGuid(),
            Nome = nome,
            Autore = autore,
            CreataIl = adesso,
            ModificataIl = adesso,
            Valori = new Dictionary<string, string?>(valori),
        };
        Muta(state, timeoutLock, documento => documento.Viste.Add(Copia(nuova)));
        return nuova;
    }

    /// <summary>Sostituisce i valori (e, se indicato, il nome) di una vista del team. Solo autore o Master: la verifica avviene
    /// sulla vista letta sotto lock. Lancia <see cref="KeyNotFoundException"/> se nel frattempo e' stata eliminata.</summary>
    public static VistaReportCondivisa Aggiorna(AppState state, Guid id, IReadOnlyDictionary<string, string?> valori,
        string? nuovoNome = null, TimeSpan? timeoutLock = null)
    {
        ArgumentNullException.ThrowIfNull(valori);
        var nome = nuovoNome == null ? null : NomeValido(nuovoNome);
        VerificaPuoScrivere(state, "Modifica vista Report del team");
        VistaReportCondivisa? risultato = null;
        Muta(state, timeoutLock, documento =>
        {
            var vista = TrovaModificabile(state, documento, id);
            vista.Valori = new Dictionary<string, string?>(valori);
            if (nome != null) vista.Nome = nome;
            vista.ModificataIl = DateTime.UtcNow;
            risultato = Copia(vista);
        });
        return risultato!;
    }

    /// <summary>Elimina una vista del team. Solo autore o Master; una vista gia' eliminata da altri non e' un errore.</summary>
    public static void Elimina(AppState state, Guid id, TimeSpan? timeoutLock = null)
    {
        VerificaPuoScrivere(state, "Eliminazione vista Report del team");
        Muta(state, timeoutLock, documento =>
        {
            if (documento.Viste.All(v => v?.Id != id)) return;
            documento.Viste.Remove(TrovaModificabile(state, documento, id));
        });
    }

    private static VistaReportCondivisa TrovaModificabile(AppState state, VisteReportDocumento documento, Guid id)
    {
        var vista = documento.Viste.FirstOrDefault(v => v != null && v.Id == id)
            ?? throw new KeyNotFoundException("La vista del team non esiste più: è stata eliminata da un altro operatore.");
        if (!PuoModificare(state, vista))
            throw new UnauthorizedAccessException(
                $"Solo l'autore ({vista.Autore}) o un operatore Master può modificare o eliminare la vista del team \"{vista.Nome}\".");
        return vista;
    }

    /// <summary>Lettura + modifica + scrittura atomica sotto lock di commit, ripetuta se un altro PC sostituisce il file fra la
    /// lettura e il rename. Un file esistente ma illeggibile non viene mai sovrascritto.</summary>
    private static void Muta(AppState state, TimeSpan? timeoutLock, Action<VisteReportDocumento> modifica)
    {
        var paths = state.Paths;
        WorkspaceWritePolicy.EnsureCanWrite(paths, "Salvataggio viste Report del team");
        var percorso = PercorsoFile(paths);
        Directory.CreateDirectory(Path.GetDirectoryName(percorso)!);

        for (var tentativo = 1; ; tentativo++)
        {
            using var blocco = DomainRecordCommitLock.Acquire("Viste Report del team", ElementoId, percorso, timeoutLock);
            // Impronta presa PRIMA della lettura: se il file cambia (sync da un altro PC) fra lettura e scrittura, la modifica si
            // ripete sulla versione nuova invece di sovrascriverla. WriteAtomic copre poi la finestra fino al rename.
            var impronta = Impronta(percorso);
            var attuale = Leggi(paths);
            if (attuale.Stato == StatoVisteTeam.NonLeggibile)
                throw new InvalidDataException(
                    $"Il file delle viste del team non è leggibile ({attuale.Errore}). Nessuna modifica è stata scritta.");
            var documento = attuale.Documento ?? new VisteReportDocumento { Schema = SchemaCorrente };
            modifica(documento);
            DentroIlLockTestHook?.Invoke(percorso);
            if (!impronta.AsSpan().SequenceEqual(Impronta(percorso)))
            {
                if (tentativo < TentativiMassimi) continue;
                throw new DestinazioneModificataDuranteScritturaException(percorso);
            }
            documento.Schema = SchemaCorrente;
            documento.Revisione = Math.Max(0, documento.Revisione) + 1;
            documento.AggiornatoDa = state.OperatoreCorrente?.Nome ?? "";
            documento.AggiornatoUtc = DateTime.UtcNow;
            try
            {
                JsonIo.WriteAtomic(percorso, documento);
                return;
            }
            catch (DestinazioneModificataDuranteScritturaException) when (tentativo < TentativiMassimi)
            {
                // Un altro PC ha appena scritto: si rilegge e si riapplica la sola modifica di questa operazione.
            }
        }
    }

    /// <summary>SHA-256 del contenuto corrente (vuoto se il file non esiste).</summary>
    private static byte[] Impronta(string percorso)
    {
        try
        {
            using var flusso = new FileStream(percorso, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return System.Security.Cryptography.SHA256.HashData(flusso);
        }
        catch (FileNotFoundException) { return Array.Empty<byte>(); }
        catch (DirectoryNotFoundException) { return Array.Empty<byte>(); }
    }

    private static string VerificaPuoScrivere(AppState state, string operazione)
    {
        ArgumentNullException.ThrowIfNull(state);
        var operatore = state.OperatoreCorrente
            ?? throw new UnauthorizedAccessException($"{operazione}: nessun operatore attivo.");
        if (state.EViewer)
            throw new UnauthorizedAccessException($"{operazione}: un operatore Viewer non scrive nella cartella dati.");
        if (!state.CartellaValida)
            throw new IOException($"{operazione} non eseguita: cartella condivisa non disponibile.");
        return operatore.Nome;
    }

    private static string NomeValido(string nome)
    {
        if (string.IsNullOrWhiteSpace(nome)) throw new ArgumentException("Il nome della vista è obbligatorio.", nameof(nome));
        return nome.Trim();
    }

    private static VistaReportCondivisa Copia(VistaReportCondivisa v) => new()
    {
        Id = v.Id,
        Nome = v.Nome,
        Autore = v.Autore,
        CreataIl = v.CreataIl,
        ModificataIl = v.ModificataIl,
        Valori = new Dictionary<string, string?>(v.Valori ?? new Dictionary<string, string?>()),
    };
}

/// <summary>Stato del file delle viste del team al momento della lettura.</summary>
public enum StatoVisteTeam
{
    /// <summary>Nessun file: nessuna vista del team.</summary>
    Assente,

    /// <summary>File leggibile e di schema supportato.</summary>
    Valido,

    /// <summary>File presente ma non utilizzabile (corrotto, schema sconosciuto, cartella non raggiungibile): ignorato, mai sovrascritto.</summary>
    NonLeggibile,
}

/// <summary>Esito di <see cref="VisteReportCondiviseService.Leggi"/>: <see cref="Documento"/> e' valorizzato solo con stato Valido.</summary>
public sealed record LetturaVisteTeam(StatoVisteTeam Stato, VisteReportDocumento? Documento, string? Errore)
{
    public static readonly LetturaVisteTeam NessunFile = new(StatoVisteTeam.Assente, null, null);

    public static LetturaVisteTeam Illeggibile(string errore) => new(StatoVisteTeam.NonLeggibile, null, errore);

    /// <summary>Viste mostrabili: le voci incomplete del documento grezzo (null, Id vuoto, nome mancante) restano nel file ma non
    /// compaiono nell'elenco.</summary>
    public IReadOnlyList<VistaReportCondivisa> Viste =>
        Documento?.Viste?.Where(v => v != null && v.Id != Guid.Empty && !string.IsNullOrWhiteSpace(v.Nome)).ToList()
        ?? (IReadOnlyList<VistaReportCondivisa>)Array.Empty<VistaReportCondivisa>();
}

/// <summary>Contenuto di <c>viste-report-condivise.json</c>. Le proprieta' restano in PascalCase, come gli altri JSON condivisi.</summary>
public sealed class VisteReportDocumento
{
    public int Schema { get; set; }
    public long Revisione { get; set; }
    public string AggiornatoDa { get; set; } = "";
    public DateTime AggiornatoUtc { get; set; }
    public List<VistaReportCondivisa> Viste { get; set; } = new();

    /// <summary>Proprieta' sconosciute (versione successiva con lo stesso schema): rilette e riscritte invariate.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? AltreProprieta { get; set; }
}

/// <summary>Una vista del team: stessi valori di una vista personale (<see cref="Models.VistaSalvataFiltri.Valori"/>) piu'
/// identificativo stabile, autore e date (UTC).</summary>
public sealed class VistaReportCondivisa
{
    public Guid Id { get; set; }
    public string Nome { get; set; } = "";
    public string Autore { get; set; } = "";
    public DateTime CreataIl { get; set; }
    public DateTime ModificataIl { get; set; }
    public Dictionary<string, string?> Valori { get; set; } = new();

    /// <summary>Proprieta' sconosciute della voce (versione successiva): rilette e riscritte invariate.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? AltreProprieta { get; set; }
}
