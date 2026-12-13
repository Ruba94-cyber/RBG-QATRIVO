using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Ultimo profilo operatore validato da una lettura CERTIFICATA del catalogo, persistito LOCALE (sotto la cartella locale del
/// workspace in %LOCALAPPDATA%\TestLoom\workspaces\&lt;chiave&gt;) per tenere viva la sessione quando il catalogo non e' leggibile
/// (OneDrive in ritardo, Phase D non pronta). Contiene solo nome, uid, ruolo e sigillo del ruolo (<see cref="RuoloSigilloService"/>):
/// NESSUN PIN ne' hash del PIN, quindi non abilita nuovi login. Il file e' protetto da un MAC che copre tutti i campi (incluse
/// data di validazione e workspace) e viene scartato se manomesso, scaduto (TTL), di un altro workspace o con sigillo ruolo
/// non valido. Non eleva mai i privilegi: il ruolo usato e' il piu' restrittivo fra quello in cache e quello ricostruito dal sigillo.
/// </summary>
public static class OperatorProfileCacheService
{
    /// <summary>Durata massima del profilo in cache per i ruoli non elevati.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromDays(14);
    /// <summary>Durata massima per i ruoli elevati (Master): piu' breve, perche' un Master offline puo' fare di piu'.</summary>
    public static readonly TimeSpan TtlMaster = TimeSpan.FromDays(3);

    public static TimeSpan TtlPer(RuoloOperatore ruolo) => ruolo == RuoloOperatore.Master ? TtlMaster : Ttl;

    private const int SchemaVersion = 2;          // 2 = MAC con chiave locale protetta da DPAPI
    private const int SchemaLegacy = 1;           // 1 = MAC con chiave incorporata nel sorgente (migrato in modo trasparente)
    private const string FileName = "operator-session-cache.json";
    private const string KeyFileName = "operator-session-cache.key";

    // Chiave del vecchio schema 1: incorporata nel sorgente, NON un segreto. Serve solo a riconoscere (una volta) le cache esistenti
    // per migrarle; dopo la creazione della chiave locale non e' piu' accettata.
    private static readonly byte[] ChiaveMacLegacy = Convert.FromHexString("c4a91e7d03b58f26a1d7e94c5b30f8826e1d9a47b3c50e8f72a6d1b94c0e3f58");

    private sealed class Payload
    {
        [JsonPropertyName("SchemaVersion")] public int SchemaVersion { get; set; }
        [JsonPropertyName("WorkspaceKey")] public string WorkspaceKey { get; set; } = "";
        [JsonPropertyName("Nome")] public string Nome { get; set; } = "";
        [JsonPropertyName("Uid")] public Guid Uid { get; set; }
        [JsonPropertyName("Ruolo")] public RuoloOperatore Ruolo { get; set; }
        [JsonPropertyName("RuoloEffettivo")] public RuoloOperatore RuoloEffettivo { get; set; }
        [JsonPropertyName("SigilloRuolo")] public string? SigilloRuolo { get; set; }
        [JsonPropertyName("ValidatoUtc")] public DateTime ValidatoUtc { get; set; }
        [JsonPropertyName("Mac")] public string Mac { get; set; } = "";
    }

    public static string PercorsoCache(string root) =>
        Path.Combine(WorkspaceLocalPaths.GetWorkspaceDirectory(root), FileName);

    /// <summary>File con la chiave MAC locale (32 byte casuali protetti con DPAPI, CurrentUser): illeggibile da altri utenti/PC.</summary>
    internal static string PercorsoChiave(string root) =>
        Path.Combine(WorkspaceLocalPaths.GetWorkspaceDirectory(root), KeyFileName);

    /// <summary>Registra il profilo appena validato (lettura certificata o login riuscito). Non lancia mai.</summary>
    public static void Salva(string root, Operatore operatore, DateTime? adessoUtc = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(root) || operatore.Disattivo) return;
            if (!MasterEntityIdentityService.TryGet(operatore, out var uid) || uid == Guid.Empty) return;
            var payload = new Payload
            {
                SchemaVersion = SchemaVersion,
                WorkspaceKey = WorkspaceLocalPaths.ComputeWorkspaceKey(root),
                Nome = operatore.Nome,
                Uid = uid,
                Ruolo = operatore.Ruolo,
                RuoloEffettivo = operatore.RuoloEffettivo,
                SigilloRuolo = operatore.SigilloRuolo,
                ValidatoUtc = adessoUtc ?? DateTime.UtcNow
            };
            var chiave = LocalKeyStore.GetOrCreate(PercorsoChiave(root));
            try { payload.Mac = CalcolaMac(payload, chiave); }
            finally { CryptographicOperations.ZeroMemory(chiave); }
            var path = PercorsoCache(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            JsonIo.WriteAtomic(path, payload);
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("OperatorProfileCache.Salva", ex);
        }
    }

    /// <summary>Esito di un tentativo di caricamento della cache: distingue la scadenza (serve un accesso ONLINE per rinnovarla)
    /// dagli altri scarti (assente, manomessa, altro workspace...).</summary>
    public enum EsitoCache { Valida, Assente, Scaduta, NonValida }

    /// <summary>Profilo in cache per <paramref name="nome"/> se integro, non scaduto e dello stesso workspace; altrimenti null.</summary>
    public static Operatore? Carica(string root, string nome, DateTime? adessoUtc = null) =>
        Carica(root, nome, out _, adessoUtc);

    /// <summary>Come <see cref="Carica(string,string,DateTime?)"/> ma riporta anche il motivo del rifiuto. La cache scaduta viene SEMPRE
    /// cancellata (sicurezza invariata, anche offline): il chiamante usa <see cref="EsitoCache.Scaduta"/> per dire all'utente che
    /// serve un accesso online alla cartella condivisa.</summary>
    public static Operatore? Carica(string root, string nome, out EsitoCache esito, DateTime? adessoUtc = null)
    {
        esito = EsitoCache.NonValida;
        try
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(nome)) return null;
            var path = PercorsoCache(root);
            if (!File.Exists(path)) { esito = EsitoCache.Assente; return null; }
            var payload = JsonSerializer.Deserialize<Payload>(File.ReadAllBytes(path), JsonIo.Options);
            if (payload == null || string.IsNullOrEmpty(payload.Mac)) return null;
            var migra = false;
            if (payload.SchemaVersion == SchemaVersion)
            {
                var chiave = LocalKeyStore.TryRead(PercorsoChiave(root));
                if (chiave == null) { Scarta(path, "chiave locale assente o non decifrabile (altro utente/PC)"); return null; }
                try
                {
                    if (!MacValido(payload, chiave)) { Scarta(path, "MAC non valido (cache manomessa)"); return null; }
                }
                finally { CryptographicOperations.ZeroMemory(chiave); }
            }
            else if (payload.SchemaVersion == SchemaLegacy)
            {
                // Migrazione sicura: una cache schema 1 e' accettata (MAC con la chiave storica del sorgente) se NON esiste ancora la
                // chiave locale, oppure se la chiave locale esiste ma la cache e' PRECEDENTE alla sua creazione (stesso file scritto dalla
                // vecchia versione: una cache forgiata dopo la creazione della chiave avrebbe data successiva). Altrimenti scartata.
                if (File.Exists(PercorsoChiave(root)) && !CacheLegacyPrecedenteAllaChiave(path, PercorsoChiave(root), payload))
                { Scarta(path, "cache dello schema precedente posteriore alla chiave locale (non genuina)"); return null; }
                if (!MacValido(payload, ChiaveMacLegacy)) { Scarta(path, "MAC non valido (cache manomessa)"); return null; }
                migra = true;
            }
            else return null;
            if (payload.WorkspaceKey != WorkspaceLocalPaths.ComputeWorkspaceKey(root)) return null;
            if (!string.Equals(payload.Nome, nome, StringComparison.Ordinal)) return null;
            var adesso = adessoUtc ?? DateTime.UtcNow;
            var ruoloPiuAlto = RuoloPiuPrivilegiato(payload.Ruolo, payload.RuoloEffettivo);
            if (payload.ValidatoUtc > adesso.AddMinutes(5) || adesso - payload.ValidatoUtc > TtlPer(ruoloPiuAlto))
            {
                Scarta(path, "TTL scaduto (serve un accesso online alla cartella condivisa per rinnovare la sessione)");
                esito = payload.ValidatoUtc > adesso.AddMinutes(5) ? EsitoCache.NonValida : EsitoCache.Scaduta;
                return null;
            }

            var operatore = new Operatore { Nome = payload.Nome, Ruolo = payload.Ruolo, SigilloRuolo = payload.SigilloRuolo };
            operatore.ExtensionData = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                [MasterEntityIdentityService.ExtensionKey] = JsonSerializer.SerializeToElement(payload.Uid.ToString("N"))
            };
            // Mai piu' privilegi di quanto il sigillo consenta, ne' di quanto fosse validato in cache.
            var effettivo = PiuRestrittivo(payload.RuoloEffettivo, operatore.RuoloEffettivo);
            if (effettivo != operatore.RuoloEffettivo)
            {
                if (effettivo == RuoloOperatore.Viewer && payload.RuoloEffettivo == RuoloOperatore.Viewer) operatore.SigilloRuolo = null;
                else { operatore.Ruolo = effettivo; RuoloSigilloService.Sigilla(operatore); }
            }
            if (operatore.RuoloEffettivo != effettivo) return null;
            if (migra) RiscriviMigrata(root, payload);
            esito = EsitoCache.Valida;
            return operatore;
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("OperatorProfileCache.Carica", ex);
            return null;
        }
    }

    private static bool CacheLegacyPrecedenteAllaChiave(string cachePath, string keyPath, Payload payload)
    {
        try
        {
            var creazioneChiave = File.GetCreationTimeUtc(keyPath);
            var tolleranza = TimeSpan.FromSeconds(2);
            return File.GetLastWriteTimeUtc(cachePath) <= creazioneChiave + tolleranza &&
                   payload.ValidatoUtc <= creazioneChiave + tolleranza;
        }
        catch (Exception) { return false; }
    }

    private static void RiscriviMigrata(string root, Payload payload)
    {
        try
        {
            payload.SchemaVersion = SchemaVersion;
            var chiave = LocalKeyStore.GetOrCreate(PercorsoChiave(root));
            try { payload.Mac = CalcolaMac(payload, chiave); }
            finally { CryptographicOperations.ZeroMemory(chiave); }
            JsonIo.WriteAtomic(PercorsoCache(root), payload);
            DiagnosticTraceService.Registra("Operatore.SessioneDaCache", "Cache profilo migrata alla chiave locale protetta (DPAPI).");
        }
        catch (Exception ex) { CrashLogService.Registra("OperatorProfileCache.Migrazione", ex); }
    }

    /// <summary>Elimina la cache (logout, operatore rimosso o disattivato da una lettura certificata).</summary>
    public static void Invalida(string root)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            var path = PercorsoCache(root);
            if (File.Exists(path)) File.Delete(path);
            // La chiave resta: serve solo a firmare cache future; una cache nuova la riusa.
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("OperatorProfileCache.Invalida", ex);
        }
    }

    // Mappa ESPLICITA dei privilegi (non dipende dall'ordine numerico dell'enum): piu' alto = piu' privilegi.
    private static int Privilegio(RuoloOperatore r) => r switch
    {
        RuoloOperatore.Master => 2,
        RuoloOperatore.Standard => 1,
        _ => 0
    };

    private static RuoloOperatore PiuRestrittivo(RuoloOperatore a, RuoloOperatore b) => Privilegio(a) <= Privilegio(b) ? a : b;

    private static RuoloOperatore RuoloPiuPrivilegiato(RuoloOperatore a, RuoloOperatore b) => Privilegio(a) >= Privilegio(b) ? a : b;

    private static void Scarta(string path, string motivo)
    {
        DiagnosticTraceService.Registra("Operatore.SessioneDaCache", "Cache profilo scartata: " + motivo);
        try { File.Delete(path); } catch { /* best effort */ }
    }

    private static string CalcolaMac(Payload p, byte[] chiave)
    {
        var testo = string.Join("|", "OperatorProfileCache", p.SchemaVersion, p.WorkspaceKey, p.Nome, p.Uid.ToString("N"),
            (int)p.Ruolo, (int)p.RuoloEffettivo, p.SigilloRuolo ?? "", p.ValidatoUtc.ToUniversalTime().Ticks);
        using var hmac = new HMACSHA256(chiave);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(testo)));
    }

    private static bool MacValido(Payload p, byte[] chiave)
    {
        var atteso = Encoding.UTF8.GetBytes(CalcolaMac(p, chiave));
        var letto = Encoding.UTF8.GetBytes(p.Mac);
        return atteso.Length == letto.Length && CryptographicOperations.FixedTimeEquals(atteso, letto);
    }

    /// <summary>Chiave MAC locale: 32 byte casuali, persistiti protetti con DPAPI (CurrentUser) su Windows. Su altri sistemi (solo
    /// sviluppo/test) il file contiene la chiave in chiaro con un marcatore diverso: nessuna garanzia di riservatezza.</summary>
    internal static class LocalKeyStore
    {
        private const byte Dpapi = 1, Plain = 0;

        private enum EsitoLettura { Ok, Assente, Illeggibile, ErroreTransitorio }

        /// <summary>Solo test: sostituisce la decifratura DPAPI per simulare errori (criptografici o transitori) senza toccare il sistema.</summary>
        internal static Func<byte[], byte[]>? DecifraPerTest { get; set; }

        public static byte[] GetOrCreate(string path)
        {
            var esito = Leggi(path, out var esistente);
            if (esito == EsitoLettura.Ok) return esistente!;
            // Errore transitorio (file bloccato, I/O): NON si distrugge una chiave forse valida; il chiamante riprovera' al prossimo salvataggio.
            if (esito == EsitoLettura.ErroreTransitorio) throw new IOException("Chiave locale temporaneamente non leggibile.");

            var chiave = RandomNumberGenerator.GetBytes(32);
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var blob = OperatingSystem.IsWindows() ? Prepend(Dpapi, Protect(chiave)) : Prepend(Plain, chiave);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmp, blob);
            CryptographicOperations.ZeroMemory(blob);
            if (esito == EsitoLettura.Illeggibile)
            {
                // File esistente ma non decifrabile (profilo/utente cambiato, file troncato): le cache firmate con quella chiave non sono piu'
                // verificabili. Sostituzione UNA volta, con rivalutazione subito prima (un altro processo potrebbe averla gia' rigenerata).
                try
                {
                    if (Leggi(path, out var rigenerata) == EsitoLettura.Ok) { try { File.Delete(tmp); } catch { } CryptographicOperations.ZeroMemory(chiave); return rigenerata!; }
                    File.Move(tmp, path, overwrite: true);
                    var cache = Path.Combine(dir, FileName);
                    try { if (File.Exists(cache)) File.Delete(cache); } catch { /* best effort: comunque non verificabile */ }
                    DiagnosticTraceService.Registra("Operatore.SessioneDaCache",
                        "Chiave locale della cache profilo non decifrabile: sostituita; le cache precedenti sono invalidate.");
                    return chiave;
                }
                catch (IOException) { try { File.Delete(tmp); } catch { } return Rileggi(path); }
            }
            try { File.Move(tmp, path, overwrite: false); }
            catch (IOException) { try { File.Delete(tmp); } catch { } return Rileggi(path); }
            return chiave;
        }

        private static byte[] Rileggi(string path)
        {
            Leggi(path, out var k);
            return k ?? throw new IOException("Chiave locale non leggibile.");
        }

        /// <summary>La chiave se il file esiste ed e' decifrabile da questo utente su questo PC, altrimenti null (mai un'eccezione).</summary>
        public static byte[]? TryRead(string path)
        {
            Leggi(path, out var chiave);
            return chiave;
        }

        private static EsitoLettura Leggi(string path, out byte[]? chiave)
        {
            chiave = null;
            byte[]? blob = null;
            try
            {
                if (!File.Exists(path)) return EsitoLettura.Assente;
                blob = File.ReadAllBytes(path);
            }
            catch (Exception) { return EsitoLettura.ErroreTransitorio; }
            try
            {
                if (blob.Length < 2) return EsitoLettura.Illeggibile;
                var dati = blob[1..];
                try
                {
                    chiave = blob[0] switch
                    {
                        Dpapi when OperatingSystem.IsWindows() => (DecifraPerTest ?? Unprotect)(dati),
                        Plain when !OperatingSystem.IsWindows() => (byte[])dati.Clone(),
                        _ => null
                    };
                }
                finally { CryptographicOperations.ZeroMemory(dati); }
                return chiave == null ? EsitoLettura.Illeggibile : EsitoLettura.Ok;
            }
            // Fix D5: SOLO una CryptographicException (DPAPI che rifiuta il blob: profilo/utente cambiato, dati danneggiati) dimostra che la chiave
            // non e' piu' decifrabile. Qualunque altra eccezione (memoria, interruzione, errore di piattaforma) e' transitoria: classificarla come
            // illeggibile faceva sostituire la chiave e cancellare la cache firmata, perdendo l'accesso offline per un guasto passeggero.
            catch (CryptographicException) { return EsitoLettura.Illeggibile; }
            catch (Exception) { return EsitoLettura.ErroreTransitorio; }
            finally { if (!OperatingSystem.IsWindows() || blob.Length < 2 || blob[0] != Dpapi) CryptographicOperations.ZeroMemory(blob); }
        }

        private static byte[] Prepend(byte marcatore, byte[] dati) => new[] { marcatore }.Concat(dati).ToArray();

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob { public int cbData; public IntPtr pbData; }

        private const int CryptProtectUiForbidden = 0x1;

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob dataIn, string? descrizione, IntPtr entropia, IntPtr riservato,
            IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr descrizione, IntPtr entropia, IntPtr riservato,
            IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        /// <summary>Azzera un buffer nativo che puo' contenere la chiave in chiaro PRIMA di rilasciarlo.</summary>
        private static void ZeroNativo(IntPtr ptr, int lunghezza)
        {
            if (ptr == IntPtr.Zero || lunghezza <= 0) return;
            var zeri = new byte[lunghezza];
            Marshal.Copy(zeri, 0, ptr, lunghezza);
        }

        private static byte[] Protect(byte[] dati) => Trasforma(dati, protect: true);
        private static byte[] Unprotect(byte[] dati) => Trasforma(dati, protect: false);

        private static byte[] Trasforma(byte[] dati, bool protect)
        {
            var ingresso = new DataBlob { cbData = dati.Length, pbData = Marshal.AllocHGlobal(dati.Length) };
            try
            {
                Marshal.Copy(dati, 0, ingresso.pbData, dati.Length);
                var ok = protect
                    ? CryptProtectData(ref ingresso, "TestLoom operator cache", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var uscita)
                    : CryptUnprotectData(ref ingresso, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out uscita);
                if (!ok) throw new CryptographicException(Marshal.GetLastWin32Error());
                try
                {
                    var risultato = new byte[uscita.cbData];
                    Marshal.Copy(uscita.pbData, risultato, 0, uscita.cbData);
                    return risultato;
                }
                finally { ZeroNativo(uscita.pbData, uscita.cbData); LocalFree(uscita.pbData); }
            }
            finally { ZeroNativo(ingresso.pbData, ingresso.cbData); Marshal.FreeHGlobal(ingresso.pbData); }
        }
    }
}
