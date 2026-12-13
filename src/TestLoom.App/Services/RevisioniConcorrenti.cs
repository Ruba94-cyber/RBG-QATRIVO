using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Due REV nate in parallelo su due postazioni (identificate da data e operatore, stabili anche se rinumerate).</summary>
public sealed record CoppiaConcorrente(DateTime Data1, string Operatore1, DateTime Data2, string Operatore2, bool Risolta);

public enum TipoRigaUnione { SoloPrecedente, SoloCorrente, Uguale, Automatica, DaScegliere }

public enum SceltaOperazione { Precedente, Corrente, Entrambe }

/// <summary>Un'operazione dell'unione: il tentativo nella REV precedente concorrente e/o nell'ultima REV.</summary>
public sealed record RigaUnione(Guid Chiave, Condizione? Precedente, Condizione? Corrente, TipoRigaUnione Tipo,
    SceltaOperazione Predefinita, bool PuoTenereEntrambe);

/// <summary>Piano di unione di una coppia: REV concorrente rimasta indietro + ultima REV del Test.</summary>
public sealed record PianoUnioneRevisioni(CoppiaConcorrente Coppia, Esecuzione Precedente, Esecuzione Corrente, IReadOnlyList<RigaUnione> Righe);

/// <summary>Il Test e' in modifica da un altro utente (lock di modifica).</summary>
public sealed class TestInModificaException(string testId, string operatore)
    : InvalidOperationException($"Il test {testId} e' in modifica da {operatore}.")
{
    public string TestId { get; } = testId;
    public string Operatore { get; } = operatore;
}

/// <summary>
/// Revisioni concorrenti: quando due PC aggiungono ciascuno una REV allo stesso Test, l'unione dei conflitti le tiene entrambe
/// in ordine di data (<see cref="TestRevisionMerge"/>), ma report/export leggono solo l'ultima e le operazioni eseguite nella
/// precedente spariscono. Il caso viene annotato DENTRO il Test (campo tecnico preservato anche dai client precedenti tramite
/// TestCase.ExtensionData), quindi persiste ai riavvii ed e' visibile da ogni PC. L'avviso resta finche' l'unione non e' stata
/// applicata o l'ultima REV non contiene comunque tutto. L'unione aggiunge SEMPRE una nuova REV: lo storico non cambia.
/// </summary>
public static class RevisioniConcorrenti
{
    public const string StampKey = "_ditmRevisioniConcorrenti";
    private const string CampoChangelog = "unione revisioni concorrenti";

    // ---------------------------------------------------------------- marcatore

    public static IReadOnlyList<CoppiaConcorrente> Leggi(TestCase test) =>
        test.ExtensionData != null && test.ExtensionData.TryGetValue(StampKey, out var raw) && raw.ValueKind == JsonValueKind.Array
            ? raw.Deserialize<List<CoppiaConcorrente>>(JsonIo.Options) ?? new()
            : Array.Empty<CoppiaConcorrente>();

    public static void Scrivi(TestCase test, IEnumerable<CoppiaConcorrente> coppie)
    {
        var unite = Unisci(coppie);
        if (unite.Count == 0) { test.ExtensionData?.Remove(StampKey); return; }
        test.ExtensionData ??= new Dictionary<string, JsonElement>();
        test.ExtensionData[StampKey] = JsonSerializer.SerializeToElement(unite, JsonIo.Options);
    }

    /// <summary>Unione deterministica: una voce per coppia, "risolta" prevale sempre (un'altra copia non puo' riaprirla).</summary>
    private static List<CoppiaConcorrente> Unisci(IEnumerable<CoppiaConcorrente> coppie) => coppie
        .GroupBy(c => (c.Data1, c.Operatore1, c.Data2, c.Operatore2))
        .Select(g => g.First() with { Risolta = g.Any(c => c.Risolta) })
        .OrderBy(c => c.Data2).ThenBy(c => c.Data1).ToList();

    /// <summary>Chiamata dal motore di confronto dei conflitti, prima di sostituire le liste REV con quella unita: annota nelle
    /// due versioni le coppie gia' note e, se ENTRAMBE le copie hanno REV proprie, le loro ultime come nuova coppia.</summary>
    internal static void Annota(JsonObject mia, JsonObject altra, TestRevisionMergePlan? piano)
    {
        var coppie = Da(mia).Concat(Da(altra)).ToList();
        if (piano is { Unibile: true })
        {
            var mie = piano.Revisioni.LastOrDefault(r => r.NumeroCopiaMia.HasValue && !r.NumeroAltraCopia.HasValue);
            var altre = piano.Revisioni.LastOrDefault(r => !r.NumeroCopiaMia.HasValue && r.NumeroAltraCopia.HasValue);
            if (mie != null && altre != null)
            {
                var (prima, dopo) = mie.NumeroNuovo < altre.NumeroNuovo ? (mie, altre) : (altre, mie);
                coppie.Add(new CoppiaConcorrente(prima.Data, prima.Operatore, dopo.Data, dopo.Operatore, false));
            }
        }
        if (coppie.Count == 0) return;
        var json = JsonSerializer.SerializeToNode(Unisci(coppie), JsonIo.Options)!;
        mia[StampKey] = json.DeepClone();
        altra[StampKey] = json.DeepClone();

        static IEnumerable<CoppiaConcorrente> Da(JsonObject o) =>
            o[StampKey] is JsonArray a ? a.Deserialize<List<CoppiaConcorrente>>(JsonIo.Options) ?? new() : Enumerable.Empty<CoppiaConcorrente>();
    }

    // ---------------------------------------------------------------- salvataggio su versione superata e fork

    /// <summary>Se ENTRAMBE le versioni hanno aggiunto REV, restituisce le REV unite e la coppia da annotare, altrimenti null
    /// (resta la scelta di prima). Le REV di <paramref name="fissa"/> (quella su disco) non cambiano posizione ne' contenuto:
    /// quelle di <paramref name="altra"/> si aggiungono in coda, cosi' il salvataggio rispetta l'immutabilita' dello storico.
    /// Con <paramref name="comune"/> (versione di partenza) anche una REV corrente modificata sul posto vale come aggiunta,
    /// come farebbe un salvataggio normale (<see cref="TestRevisionSafety"/>).</summary>
    internal static (List<Esecuzione> Unite, CoppiaConcorrente Coppia)? UnisciAggiunte(TestCase? comune, TestCase fissa, TestCase altra)
    {
        var candidata = Clona(altra);
        if (comune != null)
        {
            var n = comune.Esecuzioni.Count;
            if (n == 0 && (fissa.Esecuzioni.Count == 0 || candidata.Esecuzioni.Count == 0)) return null;
            if (candidata.Esecuzioni.Count < n || Json(fissa.Esecuzioni) == Json(comune.Esecuzioni) ||
                Json(candidata.Esecuzioni) == Json(comune.Esecuzioni)) return null;
            var immutate = candidata.Esecuzioni.Count > n ? n : n - 1;
            for (var i = 0; i < immutate; i++)
                if (Json(candidata.Esecuzioni[i]) != Json(comune.Esecuzioni[i])) return null;
            // Sul posto conta solo se ha toccato le operazioni (sono quelle che si perderebbero): una modifica di soli campi
            // di testata della REV (matricola, baseline...) resta una scelta fra le due versioni.
            if (candidata.Esecuzioni.Count == n &&
                (Operazioni(candidata.Esecuzioni[n - 1]) == Operazioni(comune.Esecuzioni[n - 1]) ||
                 !TestRevisionSafety.PreserveImmutableHistory(comune, candidata, DateTime.Now, altra.ModificatoDa))) return null;
        }

        static bool Presente(Esecuzione e, IEnumerable<Esecuzione> in_) =>
            in_.Any(x => x.Data == e.Data && string.Equals(x.Operatore, e.Operatore, StringComparison.Ordinal));
        var partenza = comune?.Esecuzioni;
        var dellaFissa = fissa.Esecuzioni.Where(e => !Presente(e, partenza ?? candidata.Esecuzioni)).ToList();
        var dellAltra = candidata.Esecuzioni.Where(e => !Presente(e, fissa.Esecuzioni) && (partenza == null || !Presente(e, partenza))).ToList();
        if (dellaFissa.Count == 0 || dellAltra.Count == 0) return null;

        // Un'operazione ereditata dalla partenza resta la stessa esecuzione: non va ricontata all'operatore.
        if (comune is { Esecuzioni.Count: > 0 })
        {
            var ultima = comune.Esecuzioni.Count - 1;
            var riconoscimenti = OperationalSemantics.Riconoscimenti(comune);
            foreach (var c in dellAltra.SelectMany(e => e.Condizioni).Where(c => c.EsecuzioneUid == null))
                if (comune.Esecuzioni[ultima].Condizioni.Any(x => x.Uid == c.Uid && x.Esito == c.Esito) &&
                    riconoscimenti.TryGetValue((ultima, c.Uid), out var r))
                {
                    c.EsecuzioneUid = r.Chiave;
                    c.OperatoreEsecuzione = string.IsNullOrWhiteSpace(r.Operatore) ? null : r.Operatore;
                    c.DataEsecuzione = r.Data;
                }
        }

        var unite = Clona(fissa).Esecuzioni;
        foreach (var e in dellAltra)
        {
            e.Iterazione = unite.Count + 1;
            unite.Add(e);
        }
        var (prima, dopo) = (dellaFissa[^1], dellAltra[^1]);
        return (unite, new CoppiaConcorrente(prima.Data, prima.Operatore, dopo.Data, dopo.Operatore, false));

        static TestCase Clona(TestCase t) => JsonSerializer.Deserialize<TestCase>(JsonSerializer.Serialize(t, JsonIo.Options), JsonIo.Options)!;
        static string Json(object o) => JsonSerializer.Serialize(o, JsonIo.CompactOptions);
        static string Operazioni(Esecuzione e) => Json(e.Condizioni.Select(c => new object?[]
        {
            c.Uid, c.Esito, c.Componente.ToArray(), c.Funzionalita, c.Nota, c.MotivazioneNonApplicabile, c.DescrizioneDeviazione,
            c.DescrizioneProblema, c.ValoriStrumenti.Where(v => !string.IsNullOrWhiteSpace(v.Value)).OrderBy(v => v.Key, StringComparer.Ordinal).ToArray()
        }).ToArray());
    }

    // ---------------------------------------------------------------- rilevamento

    /// <summary>Coppie che richiedono attenzione: l'ultima REV non contiene qualcosa fatto nella precedente concorrente, oppure
    /// (finche' l'ultima e' proprio l'altra della coppia) la stessa operazione ha risultati diversi da decidere.</summary>
    public static IReadOnlyList<PianoUnioneRevisioni> Aperte(TestCase test)
    {
        var piani = new List<PianoUnioneRevisioni>();
        if (test.Esecuzioni.Count < 2) return piani;
        foreach (var coppia in Leggi(test).Where(c => !c.Risolta))
        {
            var (prima, dopo) = Trova(test, coppia);
            var ultima = test.Esecuzioni[^1];
            if (prima == null || dopo == null || ReferenceEquals(prima, ultima)) continue;
            var righe = Abbina(prima, ultima);
            var daUnire = righe.Any(r => Perde(r) || (ReferenceEquals(dopo, ultima) && r.Tipo == TipoRigaUnione.DaScegliere));
            if (daUnire) piani.Add(new PianoUnioneRevisioni(coppia, prima, ultima, righe));
        }
        return piani;

        static bool Perde(RigaUnione r) => r.Precedente != null && !Intatta(r.Precedente) && (r.Corrente == null || Intatta(r.Corrente));
    }

    private static (Esecuzione? Prima, Esecuzione? Dopo) Trova(TestCase test, CoppiaConcorrente c)
    {
        var indici = Enumerable.Range(0, test.Esecuzioni.Count);
        bool E(int i, DateTime data, string operatore) =>
            test.Esecuzioni[i].Data == data && string.Equals(test.Esecuzioni[i].Operatore, operatore, StringComparison.Ordinal);
        var primo = indici.Where(i => E(i, c.Data1, c.Operatore1)).Select(i => (int?)i).FirstOrDefault();
        var secondo = indici.Where(i => i != primo && E(i, c.Data2, c.Operatore2)).Select(i => (int?)i).FirstOrDefault();
        if (primo is not { } a || secondo is not { } b) return (null, null);
        return (test.Esecuzioni[Math.Min(a, b)], test.Esecuzioni[Math.Max(a, b)]);
    }

    /// <summary>Abbina le operazioni delle due REV: stesso Uid, poi stessa radice, poi stessa identita' funzionale (componente,
    /// funzionalita', guasto, strumento; a parita' prima valori e nota uguali). Una "nuova iterazione" rigenera gli Uid, quindi
    /// l'ultimo criterio e' necessario.</summary>
    private static IReadOnlyList<RigaUnione> Abbina(Esecuzione prima, Esecuzione ultima)
    {
        var abbinata = new Condizione?[prima.Condizioni.Count];
        var usate = new HashSet<Condizione>(ReferenceEqualityComparer.Instance);
        void Passo(Func<Condizione, Condizione, bool> criterio)
        {
            for (var i = 0; i < abbinata.Length; i++)
            {
                if (abbinata[i] != null) continue;
                var p = prima.Condizioni[i];
                var c = ultima.Condizioni.FirstOrDefault(x => !usate.Contains(x) && criterio(p, x));
                if (c == null) continue;
                abbinata[i] = c;
                usate.Add(c);
            }
        }
        Passo((p, c) => p.Uid == c.Uid);
        Passo((p, c) => OperationalRoot(p) == OperationalRoot(c));
        Passo((p, c) => Identita(p) == Identita(c) && ValoriCompresi(p, c) && ValoriCompresi(c, p) && p.Nota == c.Nota);
        Passo((p, c) => Identita(p) == Identita(c) && p.Nota == c.Nota);
        Passo((p, c) => Identita(p) == Identita(c));

        var righe = new List<RigaUnione>();
        for (var i = 0; i < abbinata.Length; i++)
        {
            var p = prima.Condizioni[i];
            var c = abbinata[i];
            if (c == null)
            {
                righe.Add(new RigaUnione(p.Uid, p, null, TipoRigaUnione.SoloPrecedente, SceltaOperazione.Precedente, false));
                continue;
            }
            var (tipo, scelta) = Confronta(p, c, prima, ultima);
            var entrambe = tipo == TipoRigaUnione.DaScegliere && OperationalRoot(p) != OperationalRoot(c);
            righe.Add(new RigaUnione(c.Uid, p, c, tipo, scelta, entrambe));
        }
        righe.AddRange(ultima.Condizioni.Where(c => !usate.Contains(c))
            .Select(c => new RigaUnione(c.Uid, null, c, TipoRigaUnione.SoloCorrente, SceltaOperazione.Corrente, false)));
        return righe;
    }

    private static (TipoRigaUnione, SceltaOperazione) Confronta(Condizione p, Condizione c, Esecuzione prima, Esecuzione ultima)
    {
        var uguale = p.Esito == c.Esito && p.Nota == c.Nota && p.MotivazioneNonApplicabile == c.MotivazioneNonApplicabile &&
                     p.DescrizioneDeviazione == c.DescrizioneDeviazione && p.DescrizioneProblema == c.DescrizioneProblema &&
                     ValoriCompresi(p, c) && ValoriCompresi(c, p);
        if (uguale) return (TipoRigaUnione.Uguale, SceltaOperazione.Corrente);
        // Un lato mai lavorato (Da eseguire, senza testi ne' valori propri): vale l'altro, senza chiedere.
        if (Intatta(p) && ValoriCompresi(p, c)) return (TipoRigaUnione.Automatica, SceltaOperazione.Corrente);
        if (Intatta(c) && ValoriCompresi(c, p)) return (TipoRigaUnione.Automatica, SceltaOperazione.Precedente);
        return (TipoRigaUnione.DaScegliere,
            (p.DataEsecuzione ?? prima.Data) > (c.DataEsecuzione ?? ultima.Data) ? SceltaOperazione.Precedente : SceltaOperazione.Corrente);
    }

    private static bool Intatta(Condizione c) => c.Esito == Esito.DaEseguire && string.IsNullOrWhiteSpace(c.Nota) &&
        string.IsNullOrWhiteSpace(c.MotivazioneNonApplicabile) && string.IsNullOrWhiteSpace(c.DescrizioneDeviazione) &&
        string.IsNullOrWhiteSpace(c.DescrizioneProblema);

    /// <summary>Ogni valore compilato di <paramref name="a"/> e' identico in <paramref name="b"/>.</summary>
    private static bool ValoriCompresi(Condizione a, Condizione b) => a.ValoriStrumenti.All(kv =>
        string.IsNullOrWhiteSpace(kv.Value) || (b.ValoriStrumenti.TryGetValue(kv.Key, out var v) && v == kv.Value));

    private static Guid OperationalRoot(Condizione c) => c.OperazioneOrigineUid ?? c.Uid;

    private static string Identita(Condizione c) => string.Join("\u001f",
        string.Join(",", c.Componente.Select(e => e.Trim()).OrderBy(e => e, StringComparer.OrdinalIgnoreCase)),
        c.Funzionalita, c.Guasto, c.DtcRequisitoId, c.DtcPasso?.ToString(CultureInfo.InvariantCulture), c.DtcVeicolo, c.Strumento).ToUpperInvariant();

    /// <summary>Propone all'utente l'unione della prima coppia aperta del Test e la salva. Null se non c'e' nulla da unire
    /// o l'utente annulla (nessuna scrittura). Senza interfaccia vale "annullato".</summary>
    /// <remarks>Il lock di modifica del Test e' tenuto per tutta la scelta; <paramref name="lockGiaPosseduto"/> per l'editor
    /// gia' in modifica, che lo possiede e lo conserva. Con un lock altrui solleva <see cref="TestInModificaException"/>.</remarks>
    public static async Task<TestCase?> ProponiAsync(TestCaseRepository repository, LockService locks, TestCase visto,
        string operatore, bool lockGiaPosseduto = false)
    {
        var piano = Aperte(visto).FirstOrDefault();
        if (piano == null || ConflictResolverUi.UnioneRevisioniHandler is not { } chiedi) return null;
        var percorso = repository.FilePathOf(visto);
        string? sessione = null;
        if (!lockGiaPosseduto)
        {
            var esito = locks.TryAcquireNuovaSessione(percorso, operatore);
            if (!esito.Acquisito) throw new TestInModificaException(visto.Id, esito.DetenutoDa?.Operatore ?? "?");
            sessione = esito.DetenutoDa?.SessionId;
        }
        try
        {
            var scelte = await chiedi(new UnioneRevisioniRequest(visto.Id, piano));
            return scelte == null ? null : Salva(repository, visto, piano, scelte, operatore);
        }
        finally
        {
            if (sessione != null) locks.ReleaseIfSession(percorso, sessione);
        }
    }

    /// <summary>Frase di avviso (IT/EN/FR) per un Test con unione in sospeso, o null.</summary>
    public static string? Avviso(TestCase test) => Aperte(test).FirstOrDefault() is not { } p ? null : string.Format(
        LocalizationService.Instance.Traduci("RevConcorrentiAvvisoFmt"), test.Id, p.Precedente.Iterazione, p.Precedente.Operatore,
        p.Corrente.Iterazione, p.Corrente.Operatore);

    // ---------------------------------------------------------------- unione

    /// <summary>Aggiunge a <paramref name="test"/> la REV unione e segna risolta la coppia. Le REV esistenti non vengono toccate;
    /// le operazioni copiate mantengono Uid e riconoscimento dell'esecuzione (nessun doppio conteggio per operatore).</summary>
    public static Esecuzione Applica(TestCase test, PianoUnioneRevisioni piano, IReadOnlyDictionary<Guid, SceltaOperazione> scelte,
        string operatore, DateTime adesso)
    {
        var riconoscimenti = OperationalSemantics.Riconoscimenti(test);
        var indicePrima = test.Esecuzioni.IndexOf(piano.Precedente);
        var indiceUltima = test.Esecuzioni.Count - 1;
        if (indicePrima < 0 || !ReferenceEquals(test.Esecuzioni[indiceUltima], piano.Corrente))
            throw new InvalidOperationException("Il Test e' cambiato: ricalcolare l'unione delle revisioni.");

        Condizione Copia(Condizione origine, int indice)
        {
            var copia = JsonSerializer.Deserialize<Condizione>(JsonSerializer.Serialize(origine, JsonIo.Options), JsonIo.Options)!;
            if (riconoscimenti.TryGetValue((indice, origine.Uid), out var r))
            {
                copia.EsecuzioneUid = r.Chiave;
                copia.OperatoreEsecuzione = string.IsNullOrWhiteSpace(r.Operatore) ? null : r.Operatore;
                copia.DataEsecuzione = r.Data;
            }
            return copia;
        }

        var prima = piano.Precedente;
        var ultima = piano.Corrente;
        var unite = new List<Condizione>();
        var daInserire = new List<Condizione>();
        // Posizione nella REV precedente di ogni operazione gia' nell'unione: serve a rispettare l'ordine dei tentativi.
        var daPrima = new Dictionary<Condizione, int>(ReferenceEqualityComparer.Instance);
        var collegamenti = new List<(Guid Da, Guid A)>();
        foreach (var riga in piano.Righe.OrderBy(r => r.Corrente == null ? int.MaxValue : ultima.Condizioni.IndexOf(r.Corrente)))
        {
            var scelta = scelte.TryGetValue(riga.Chiave, out var s) ? s : riga.Predefinita;
            if (riga.Corrente == null)
            {
                var solo = Copia(riga.Precedente!, indicePrima);
                daPrima[solo] = prima.Condizioni.IndexOf(riga.Precedente!);
                daInserire.Add(solo);
                continue;
            }
            if (riga.Precedente == null) { unite.Add(Copia(riga.Corrente, indiceUltima)); continue; }
            if (scelta == SceltaOperazione.Entrambe && !riga.PuoTenereEntrambe)
                throw new InvalidOperationException("Per questa operazione si puo' tenere un solo risultato.");

            var p = Copia(riga.Precedente, indicePrima);
            var c = Copia(riga.Corrente, indiceUltima);
            var posizionePrima = prima.Condizioni.IndexOf(riga.Precedente);
            daPrima[p] = daPrima[c] = posizionePrima;
            if (scelta == SceltaOperazione.Entrambe) { unite.Add(p); unite.Add(c); continue; }
            var (tenuta, altra) = scelta == SceltaOperazione.Precedente ? (p, c) : (c, p);
            if (tenuta.Esito == altra.Esito) tenuta.SegnalazioneUid ??= altra.SegnalazioneUid;
            collegamenti.Add((TicketOperazioni.Identita(altra), TicketOperazioni.Identita(tenuta)));
            unite.Add(tenuta);
        }
        // Un tentativo presente solo nella REV precedente va PRIMA di quelli della stessa operazione nell'ultima: fra piu'
        // tentativi vale l'ultimo della lista (Esecuzione.CondizioniEffettive).
        foreach (var op in daInserire.OrderBy(x => daPrima[x]))
        {
            bool StessaRadice(Condizione x) => OperationalRoot(x) == OperationalRoot(op);
            var dopo = unite.FindLastIndex(x => StessaRadice(x) && daPrima.TryGetValue(x, out var n) && n < daPrima[op]);
            var posizione = dopo >= 0 ? dopo + 1 : unite.FindIndex(StessaRadice);
            unite.Insert(posizione < 0 ? unite.Count : posizione, op);
        }

        var nuova = JsonSerializer.Deserialize<Esecuzione>(JsonSerializer.Serialize(ultima, JsonIo.Options), JsonIo.Options)!;
        nuova.Iterazione = test.Esecuzioni.Count + 1;
        nuova.Data = adesso;
        nuova.Operatore = operatore;
        nuova.Origine = OrigineRevisione.Operatore;
        nuova.Condizioni = unite;
        nuova.Matricola = Primo(ultima.Matricola, prima.Matricola);
        nuova.BaselineSw = Primo(ultima.BaselineSw, prima.BaselineSw);
        nuova.BaselineHw = Primo(ultima.BaselineHw, prima.BaselineHw);
        nuova.Note = Insieme(prima.Note, ultima.Note);
        nuova.Deviazioni = Insieme(prima.Deviazioni, ultima.Deviazioni);
        nuova.NonConformitaId = ultima.NonConformitaId ?? prima.NonConformitaId;
        foreach (var (chiave, valore) in prima.ValoriStrumenti)
            if (string.IsNullOrWhiteSpace(nuova.ValoriStrumenti.GetValueOrDefault(chiave))) nuova.ValoriStrumenti[chiave] = valore;
        PunteggioConformitaService.SincronizzaPunteggi(nuova, test.RequisitoId);
        nuova.SincronizzaEsito();

        foreach (var ticket in test.TicketCollegati)
            foreach (var (da, a) in collegamenti)
                if (ticket.OperazioniUid is { } uid && uid.Contains(da) && !uid.Contains(a)) uid.Add(a);

        test.Esecuzioni.Add(nuova);
        Scrivi(test, Leggi(test).Select(c => c == piano.Coppia ? c with { Risolta = true } : c));
        test.Changelog.Add(new ChangelogEntry
        {
            Data = adesso,
            Operatore = operatore,
            Campo = CampoChangelog,
            ValorePrecedente = $"REV {prima.Iterazione} ({prima.Operatore}) + REV {ultima.Iterazione} ({ultima.Operatore})",
            ValoreNuovo = $"REV {nuova.Iterazione}"
        });
        return nuova;

        static string Primo(string a, string b) => string.IsNullOrWhiteSpace(a) ? b : a;
        static string Insieme(string a, string b) =>
            string.IsNullOrWhiteSpace(a) || a == b ? b : string.IsNullOrWhiteSpace(b) ? a : a + Environment.NewLine + b;
    }

    /// <summary>Applica l'unione al Test su disco e salva con la revisione attesa: se nel frattempo e' cambiato (altra
    /// postazione) non scrive nulla e solleva <see cref="ConflittoRevisioneException"/>. Restituisce il Test salvato.</summary>
    public static TestCase Salva(TestCaseRepository repository, TestCase visto, PianoUnioneRevisioni piano,
        IReadOnlyDictionary<Guid, SceltaOperazione> scelte, string operatore)
    {
        var corrente = repository.LoadCurrent(visto);
        if (corrente == null || corrente.RevisioneDati != visto.RevisioneDati)
            throw new ConflittoRevisioneException(visto.Id, visto.RevisioneDati, corrente?.RevisioneDati ?? -1);
        var attuale = Aperte(corrente).FirstOrDefault(p => p.Coppia == piano.Coppia)
            ?? throw new ConflittoRevisioneException(visto.Id, visto.RevisioneDati, corrente.RevisioneDati);
        var adesso = DateTime.Now;
        Applica(corrente, attuale, scelte, operatore, adesso);
        corrente.ModificatoDa = operatore;
        corrente.UltimaModifica = adesso;
        repository.Save(corrente, isNew: false, revisioneAttesa: visto.RevisioneDati);
        return corrente;
    }
}
