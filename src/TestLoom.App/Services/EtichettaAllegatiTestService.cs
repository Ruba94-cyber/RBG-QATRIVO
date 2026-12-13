using System.Text;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Etichetta leggibile della cartella allegati di un Test (feedback 2026-11-30, sezione C). Le cartelle restano
/// allegati/test/&lt;UID&gt; (nessuna migrazione): dentro ognuna viene scritto un file
/// <c>TEST &lt;ID&gt; - &lt;titolo&gt;.txt</c> che permette di riconoscere il Test da Esplora risorse/SharePoint.
///
/// Regole di sicurezza (file condivisi, più PC):
/// - l'etichetta NON è un allegato e non è autorevole: non entra mai in <see cref="TestCase.Allegati"/>;
/// - viene scritta solo se la cartella allegati del Test esiste già: mai cartelle vuote create come effetto collaterale;
/// - un file viene considerato etichetta solo se il nome rispetta <c>TEST *.txt</c>, è piccolo e il contenuto inizia
///   con l'intestazione TestLoom e riporta lo stesso UID della cartella. Un allegato utente chiamato "TEST ..." non viene
///   quindi mai sovrascritto né cancellato;
/// - scrittura atomica (<see cref="JsonIo.WriteBytesAtomic"/>) e riscrittura solo quando cambiano i dati descrittivi,
///   per non generare traffico OneDrive a ogni salvataggio;
/// - ogni errore viene solo registrato: l'etichetta non blocca mai il salvataggio del Test né l'aggiunta di un allegato.
/// </summary>
public static class EtichettaAllegatiTestService
{
    public const string Intestazione = "RBG - QATRIVO - Etichetta cartella allegati Test";
    private const string PrefissoNome = "TEST ";
    private const string Estensione = ".txt";
    private const string PatternNome = "TEST *.txt";
    private const string RigaAggiornato = "Aggiornato il: ";
    private const int LunghezzaMassimaNome = 120;
    /// <summary>Oltre questa dimensione un file non può essere un'etichetta: non lo leggiamo neppure (evita di
    /// idratare un allegato utente "solo online" di OneDrive solo per riconoscerlo).</summary>
    private const long DimensioneMassimaEtichetta = 16 * 1024;

    /// <summary>Nome del file etichetta; null se il Test non ha ancora un ID.</summary>
    public static string? NomeEtichetta(TestCase tc)
    {
        if (string.IsNullOrWhiteSpace(tc.Id)) return null;
        var titolo = SingolaRiga(tc.DescrizioneBreve);
        var baseNome = string.IsNullOrEmpty(titolo) ? $"{PrefissoNome}{tc.Id.Trim()}" : $"{PrefissoNome}{tc.Id.Trim()} - {titolo}";
        var pulito = DataPaths.NomeFileSanificato(baseNome, LunghezzaMassimaNome);
        // La sanificazione non tocca il prefisso (solo lettere e spazio), ma un ID composto solo da caratteri non
        // validi produrrebbe comunque un nome riconoscibile dal pattern.
        if (!pulito.StartsWith(PrefissoNome, StringComparison.Ordinal)) pulito = PrefissoNome + pulito;
        return pulito + Estensione;
    }

    /// <summary>Contenuto dell'etichetta. La riga "Aggiornato il" è l'unica che cambia senza modifiche descrittive.</summary>
    public static string Contenuto(TestCase tc, DateTime aggiornatoIl)
    {
        var sb = new StringBuilder();
        sb.Append(CorpoDescrittivo(tc));
        sb.Append(RigaAggiornato).Append(aggiornatoIl.ToString("yyyy-MM-dd HH:mm")).Append("\r\n");
        return sb.ToString();
    }

    private static string CorpoDescrittivo(TestCase tc)
    {
        var sb = new StringBuilder();
        sb.Append(Intestazione).Append("\r\n");
        sb.Append("File generato automaticamente da TestLoom per riconoscere questa cartella: non è un allegato.").Append("\r\n");
        sb.Append("ID: ").Append(SingolaRiga(tc.Id)).Append("\r\n");
        sb.Append("UID: ").Append(tc.Uid.ToString("N")).Append("\r\n");
        sb.Append("Componente: ").Append(SingolaRiga(string.Join(", ", tc.Componente.AsEnumerable()))).Append("\r\n");
        sb.Append("Veicoli: ").Append(SingolaRiga(string.Join(", ", tc.VeicoliEffettivi))).Append("\r\n");
        sb.Append("Titolo: ").Append(SingolaRiga(tc.DescrizioneBreve)).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Crea/aggiorna l'etichetta se la cartella allegati del Test esiste e rimuove le etichette precedenti dello stesso
    /// UID (cambio ID/titolo). Non lancia mai eccezioni.
    /// </summary>
    public static void AggiornaSilenzioso(DataPaths paths, TestCase tc)
    {
        try { Aggiorna(paths, tc, DateTime.Now); }
        catch (Exception ex) { CrashLogService.Registra($"Etichetta cartella allegati Test {tc.Id}", ex); }
    }

    /// <summary>Esito interno, esposto per i test: true se il file etichetta è stato scritto.</summary>
    internal static bool Aggiorna(DataPaths paths, TestCase tc, DateTime adesso)
    {
        var nome = NomeEtichetta(tc);
        if (nome == null) return false;
        var dir = paths.AllegatiDir(tc);
        if (!Directory.Exists(dir)) return false;

        var target = Path.Combine(dir, nome);
        var scritto = false;
        var corpoAtteso = CorpoDescrittivo(tc);

        if (File.Exists(target))
        {
            var esistente = LeggiEtichetta(target, tc.Uid);
            if (esistente == null)
            {
                // Un allegato utente ha esattamente lo stesso nome: non va mai toccato.
                DiagnosticTraceService.Registra("Allegati.Etichetta", $"{tc.Uid:N} nome occupato da un file non TestLoom");
            }
            else if (!SenzaRigaAggiornato(esistente).Equals(corpoAtteso, StringComparison.Ordinal))
            {
                JsonIo.WriteBytesAtomic(target, Codifica(Contenuto(tc, adesso)), overwrite: true);
                scritto = true;
            }
        }
        else
        {
            JsonIo.WriteBytesAtomic(target, Codifica(Contenuto(tc, adesso)), overwrite: false);
            scritto = true;
        }

        // Solo dopo la nuova etichetta: la cartella non resta mai senza nome leggibile per un errore intermedio.
        foreach (var vecchia in EtichetteDi(dir, tc.Uid))
        {
            if (Path.GetFileName(vecchia).Equals(nome, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(vecchia); }
            catch (Exception ex) { CrashLogService.Registra($"Rimozione vecchia etichetta allegati {Path.GetFileName(vecchia)}", ex); }
        }
        return scritto;
    }

    /// <summary>Vero se il file è un'etichetta TestLoom della cartella dell'UID indicato (nome + contenuto verificati).</summary>
    public static bool EEtichettaDi(string percorso, Guid uid) => LeggiEtichetta(percorso, uid) != null;

    /// <summary>Etichette TestLoom presenti nella cartella per l'UID indicato (mai altri file).</summary>
    public static IReadOnlyList<string> EtichetteDi(string dir, Guid uid)
    {
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        return Directory.EnumerateFiles(dir, PatternNome, SearchOption.TopDirectoryOnly)
            .Where(f => EEtichettaDi(f, uid))
            .ToList();
    }

    /// <summary>UID ricavato dal nome della cartella bucket (allegati/test/&lt;UID N&gt;), null se non è un bucket UID.</summary>
    public static Guid? UidDaCartella(string dir)
    {
        var nome = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return Guid.TryParseExact(nome, "N", out var uid) ? uid : null;
    }

    /// <summary>
    /// Usato dalla pulizia di una bozza scartata: se nella cartella restano SOLO etichette TestLoom dello stesso UID, le
    /// rimuove così la cartella può tornare vuota ed essere eliminata. Qualunque altro file blocca la rimozione.
    /// </summary>
    public static void RimuoviSeUnicoContenuto(string dir)
    {
        try
        {
            if (UidDaCartella(dir) is not { } uid || !Directory.Exists(dir)) return;
            var voci = Directory.EnumerateFileSystemEntries(dir).ToList();
            if (voci.Count == 0) return;
            if (voci.Any(v => Directory.Exists(v) || !EEtichettaDi(v, uid))) return;
            foreach (var v in voci) File.Delete(v);
        }
        catch (Exception ex) { CrashLogService.Registra("Rimozione etichetta allegati da cartella vuota", ex); }
    }

    private static string? LeggiEtichetta(string percorso, Guid uid)
    {
        try
        {
            var nome = Path.GetFileName(percorso);
            if (!nome.StartsWith(PrefissoNome, StringComparison.Ordinal) ||
                !nome.EndsWith(Estensione, StringComparison.OrdinalIgnoreCase)) return null;
            var info = new FileInfo(percorso);
            if (!info.Exists || info.Length > DimensioneMassimaEtichetta) return null;
            var testo = Encoding.UTF8.GetString(JsonIo.ReadAllBytesShared(percorso)).TrimStart('﻿');
            var righe = testo.Replace("\r\n", "\n").Split('\n');
            if (righe.Length == 0 || !righe[0].Equals(Intestazione, StringComparison.Ordinal)) return null;
            return righe.Contains("UID: " + uid.ToString("N"), StringComparer.OrdinalIgnoreCase) ? testo : null;
        }
        catch { return null; }
    }

    private static string SenzaRigaAggiornato(string testo)
    {
        var sb = new StringBuilder();
        foreach (var riga in testo.Replace("\r\n", "\n").Split('\n'))
        {
            if (riga.Length == 0 || riga.StartsWith(RigaAggiornato, StringComparison.Ordinal)) continue;
            sb.Append(riga).Append("\r\n");
        }
        return sb.ToString();
    }

    private static byte[] Codifica(string testo) => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetPreamble()
        .Concat(Encoding.UTF8.GetBytes(testo)).ToArray();

    private static string SingolaRiga(string? valore) =>
        string.IsNullOrWhiteSpace(valore) ? "" : string.Join(' ', valore.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
