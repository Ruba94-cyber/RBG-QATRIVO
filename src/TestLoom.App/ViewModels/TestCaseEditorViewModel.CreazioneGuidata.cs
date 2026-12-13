using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.ViewModels;

/// <summary>
/// Creazione guidata di una voce di catalogo dall'editor test, con suggerimento duplicati (feedback 2026-11-27 §4).
/// Agganciata con una riga ai comandi di aggiunta rapida (Veicolo, componente, Funzionalità, Strumento) PRIMA di ogni
/// scrittura: se il nome non esiste già a catalogo (confronto storico OrdinalIgnoreCase, che resta il percorso di riuso),
/// mostra le voci simili ("Usa questa" = sola selezione, nessuna scrittura) e le associazioni precompilate dal test.
///
/// Associazioni obbligatorie (le sole minime già implicate da catalogo/report):
/// - Funzionalità: almeno un componente o "Tutti i componenti" (invariante TutteLeEcu/EcuAssociate del catalogo e della copertura);
/// - Veicolo: esattamente una Gamma, se a catalogo esiste almeno una Gamma (Report/Home filtrano e raggruppano per Gamma:
///   un veicolo senza gamma sparisce dalla copertura per gamma);
/// - componente: veicoli associati facoltativi (Componente.VeicoliAssociati vuoto = "non ancora categorizzata", non blocca);
/// - Strumento: nessuna associazione.
///
/// Atomicità: tutte le associazioni scelte vivono sulla voce nuova stessa (Veicolo.GammaNome, Componente.VeicoliAssociati,
/// Funzionalita.EcuAssociate/TutteLeEcu), quindi creazione + associazioni sono UNA sola scrittura su UN solo repository,
/// con il Save a fotografia attesa già usato dall'aggiunta rapida di Funzionalità (Phase D: SavePatch, un solo batch nel
/// journal con la sola riga nuova, mai cancellazioni dedotte; merge con modifiche remote disgiunte). Nessuna seconda scrittura da compensare:
/// se il Save fallisce il catalogo resta quello di prima e l'editor non seleziona nulla. La gamma/componente/veicoli scelti
/// sono voci già esistenti, non create qui. Annulla (o chiusura del dialog) non scrive nulla.
///
/// Audit: CreatoDa/ModificatoDa = operatore attivo, più una voce di Changelog "Creazione" con "creata da test &lt;Id&gt;"
/// e le associazioni scelte.
/// </summary>
public partial class TestCaseEditorViewModel
{
    internal const string GruppoGamma = "Gamma";
    internal const string GruppoVeicoli = "Veicoli";
    internal const string GruppoEcu = "Componente";
    internal const string GruppoCategorie = "Categorie";
    internal const string GruppoVeicoliFunz = "VeicoliFunz";

    /// <summary>Dialog iniettabile per istanza (test); null = quello registrato dalla MainWindow; entrambi null = flusso
    /// storico senza dialog.</summary>
    internal Func<RichiestaCreazioneGuidata, Task<EsitoCreazioneGuidata?>>? CreazioneGuidataHandler { get; set; }

    /// <summary>True se la creazione guidata ha gestito il comando (annullato, voce esistente scelta o voce creata): il
    /// chiamante non deve proseguire col flusso storico. False = nessun dialog disponibile o nome già a catalogo.
    /// Senza dialog completa in modo sincrono (nessun await raggiunto).</summary>
    private async Task<bool> CreazioneGuidataGestitaAsync(TipoVoceCatalogo tipo, string nomeDigitato)
    {
        var handler = CreazioneGuidataHandler ?? CreazioneGuidataDialogService.Handler;
        if (handler == null) return false;
        var nome = nomeDigitato.Trim();
        var catalogo = VociCatalogo(tipo);
        if (catalogo.Any(v => v.Nome.Equals(nome, StringComparison.OrdinalIgnoreCase))) return false;

        var richiesta = new RichiestaCreazioneGuidata
        {
            Tipo = tipo,
            NomeProposto = nome,
            IdTest = TestCase.Id ?? "",
            Simili = SomiglianzaVociCatalogoService.TrovaSimili(nome, catalogo.Where(v => !v.Archiviata).Select(v => v.Nome)),
            Gruppi = GruppiAssociazioni(tipo),
        };

        EsitoCreazioneGuidata? esito;
        try { esito = await handler(richiesta); }
        catch (Exception ex)
        {
            CrashLogService.Registra("Creazione guidata (dialog)", ex);
            AggiungiAvvisoErrore(string.Format(LocalizationService.Instance.Traduci("CreazioneGuidataErroreFmt"), ex.Message));
            return true;
        }

        switch (esito?.Azione)
        {
            case AzioneCreazioneGuidata.UsaEsistente:
                var scelta = catalogo.FirstOrDefault(v => !v.Archiviata && v.Nome.Equals(esito.NomeEsistente, StringComparison.OrdinalIgnoreCase));
                if (scelta.Nome != null) SelezionaVoceCatalogo(tipo, scelta.Nome, ricarica: false);
                return true;
            case AzioneCreazioneGuidata.CreaNuova when richiesta.Confermabile:
                CreaVoceGuidata(tipo, nome, richiesta);
                return true;
            default:
                return true; // Annulla / chiusura: nessuna scrittura, il testo digitato resta per correggerlo
        }
    }

    private List<(string Nome, bool Archiviata)> VociCatalogo(TipoVoceCatalogo tipo) => tipo switch
    {
        TipoVoceCatalogo.Veicolo => _state.Master.Veicoli.Load().Select(v => (v.Nome, v.Archiviata)).ToList(),
        TipoVoceCatalogo.Componente => _state.Master.Componente.Load().Select(e => (e.Nome, e.Archiviata)).ToList(),
        TipoVoceCatalogo.Funzionalita => _state.Master.Funzionalita.Load().Select(f => (f.Nome, f.Archiviata)).ToList(),
        TipoVoceCatalogo.Strumento => _state.Master.Strumenti.Load().Select(s => (s.Nome, s.Archiviata)).ToList(),
        _ => throw new ArgumentOutOfRangeException(nameof(tipo), tipo, "Tipo senza catalogo di voci con nome (vedi OpzioneUdt/Guasto piu' sotto)."),
    };

    private IReadOnlyList<GruppoAssociazioni> GruppiAssociazioni(TipoVoceCatalogo tipo)
    {
        var loc = LocalizationService.Instance;
        var veicoliTest = VeicoliSelezionatiVisual.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        switch (tipo)
        {
            case TipoVoceCatalogo.Veicolo:
            {
                var gamme = _state.Master.Gamma.Load().Where(g => !g.Archiviata && !string.IsNullOrWhiteSpace(g.Nome))
                    .Select(g => g.Nome).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList();
                if (gamme.Count == 0) return Array.Empty<GruppoAssociazioni>();
                var setVeicoli = new HashSet<string>(veicoliTest, StringComparer.OrdinalIgnoreCase);
                var gammeTest = _state.Master.Veicoli.Load().Where(v => setVeicoli.Contains(v.Nome) && !string.IsNullOrWhiteSpace(v.GammaNome))
                    .Select(v => v.GammaNome).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                // Precompilata solo se il contesto è univoco: con veicoli di gamme diverse la scelta resta all'utente.
                var precompilata = gammeTest.Count == 1 ? gammeTest[0] : null;
                var opzioni = gamme.Select(g => new OpzioneAssociazione
                {
                    Valore = g, Etichetta = g, DaContesto = gammeTest.Contains(g, StringComparer.OrdinalIgnoreCase),
                    Selezionata = precompilata != null && g.Equals(precompilata, StringComparison.OrdinalIgnoreCase),
                }).ToList();
                return new[] { new GruppoAssociazioni(GruppoGamma, loc.Traduci("CreazioneGuidataGruppoGamma"), RegolaAssociazioni.EsattamenteUna, opzioni) };
            }
            case TipoVoceCatalogo.Componente:
                if (veicoliTest.Count == 0) return Array.Empty<GruppoAssociazioni>();
                return new[]
                {
                    new GruppoAssociazioni(GruppoVeicoli, loc.Traduci("CreazioneGuidataGruppoVeicoli"), RegolaAssociazioni.Facoltative,
                        veicoliTest.Select(v => new OpzioneAssociazione { Valore = v, Etichetta = v, DaContesto = true, Selezionata = true }).ToList()),
                };
            case TipoVoceCatalogo.Funzionalita:
            {
                var ecuTest = TestCase.Componente.Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                // Niente "Tutti i componenti" implicito: l'associazione e' sempre esplicita (con Seleziona/Deseleziona tutto nel dialog),
                // cosi' nessuno la assegna a tutti i componenti "a caso". I componenti del test sono precompilate.
                var ecuCatalogo = _state.Master.Componente.Load().Where(e => !e.Archiviata && !string.IsNullOrWhiteSpace(e.Nome))
                    .Select(e => e.Nome).Concat(ecuTest).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToList();
                var opzioni = ecuCatalogo.Select(e => new OpzioneAssociazione
                {
                    Valore = e, Etichetta = e,
                    DaContesto = ecuTest.Contains(e, StringComparer.OrdinalIgnoreCase),
                    Selezionata = ecuTest.Contains(e, StringComparer.OrdinalIgnoreCase),
                }).ToList();
                var gruppi = new List<GruppoAssociazioni>
                {
                    new(GruppoEcu, loc.Traduci("CreazioneGuidataGruppoEcu"), RegolaAssociazioni.AlmenoUna, opzioni),
                };
                // Categorie e veicoli: facoltativi, stessi campi che l'anagrafica Funzionalità offre (Categorie, ApplicabilePerVeicolo).
                var categorie = _state.Master.Categorie.Load().Where(c => !c.Archiviata && !string.IsNullOrWhiteSpace(c.Nome))
                    .Select(c => c.Nome).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
                if (categorie.Count > 0)
                    gruppi.Add(new GruppoAssociazioni(GruppoCategorie, loc.Traduci("CreazioneGuidataGruppoCategorie"), RegolaAssociazioni.Facoltative,
                        categorie.Select(c => new OpzioneAssociazione { Valore = c, Etichetta = c }).ToList()));
                var veicoliCatalogo = _state.Master.Veicoli.Load().Where(v => !v.Archiviata && !string.IsNullOrWhiteSpace(v.Nome))
                    .Select(v => v.Nome).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList();
                if (veicoliCatalogo.Count > 0)
                    gruppi.Add(new GruppoAssociazioni(GruppoVeicoliFunz, loc.Traduci("CreazioneGuidataGruppoVeicoli"), RegolaAssociazioni.Facoltative,
                        veicoliCatalogo.Select(v => new OpzioneAssociazione
                        {
                            Valore = v, Etichetta = v,
                            DaContesto = veicoliTest.Contains(v, StringComparer.OrdinalIgnoreCase),
                            Selezionata = veicoliTest.Contains(v, StringComparer.OrdinalIgnoreCase),
                        }).ToList()));
                return gruppi;
            }
            default:
                return Array.Empty<GruppoAssociazioni>();
        }
    }

    /// <summary>Testo di audit salvato nel Changelog della voce nuova (dato, non UI: non localizzato).</summary>
    internal static string TestoAuditCreazioneGuidata(RichiestaCreazioneGuidata richiesta)
    {
        var id = string.IsNullOrWhiteSpace(richiesta.IdTest) ? "(nuovo, non ancora salvato)" : richiesta.IdTest;
        var associazioni = richiesta.Gruppi
            .Select(g => $"{g.Chiave}: {(g.ValoriSelezionati.Count == 0 ? "-" : string.Join(", ", g.ValoriSelezionati))}")
            .ToList();
        return associazioni.Count == 0 ? $"creata da test {id}" : $"creata da test {id}; associazioni {string.Join("; ", associazioni)}";
    }

    /// <summary>Una sola scrittura sul solo repository del tipo (vedi summary della classe). Se nel frattempo un'altra
    /// postazione ha creato la stessa voce, non la duplica: la seleziona.</summary>
    private void CreaVoceGuidata(TipoVoceCatalogo tipo, string nome, RichiestaCreazioneGuidata richiesta)
    {
        var operatore = _state.Config.OperatoreAttivo;
        var adesso = DateTime.Now;
        ChangelogEntry Audit() => new()
        {
            Data = adesso, Operatore = operatore, Campo = "Creazione", ValoreNuovo = TestoAuditCreazioneGuidata(richiesta),
        };
        var nomeFinale = nome;
        try
        {
            switch (tipo)
            {
                case TipoVoceCatalogo.Veicolo:
                {
                    var repo = _state.Master.Veicoli;
                    var lista = repo.Load();
                    var atteso = EntityStateFingerprint.Clone(lista);
                    var esistente = lista.FirstOrDefault(v => v.Nome.Equals(nome, StringComparison.OrdinalIgnoreCase));
                    if (esistente != null) { nomeFinale = esistente.Nome; break; }
                    lista.Add(new Veicolo
                    {
                        Nome = nome, GammaNome = richiesta.Gruppo(GruppoGamma)?.ValoriSelezionati.FirstOrDefault() ?? "",
                        UltimaModifica = adesso, ModificatoDa = operatore, CreatoDa = operatore, Changelog = { Audit() },
                    });
                    repo.Save(lista, atteso);
                    break;
                }
                case TipoVoceCatalogo.Componente:
                {
                    var repo = _state.Master.Componente;
                    var lista = repo.Load();
                    var atteso = EntityStateFingerprint.Clone(lista);
                    var esistente = lista.FirstOrDefault(e => e.Nome.Equals(nome, StringComparison.OrdinalIgnoreCase));
                    if (esistente != null) { nomeFinale = esistente.Nome; break; }
                    lista.Add(new Componente
                    {
                        Nome = nome, VeicoliAssociati = richiesta.Gruppo(GruppoVeicoli)?.ValoriSelezionati.ToList() ?? new List<string>(),
                        UltimaModifica = adesso, ModificatoDa = operatore, CreatoDa = operatore, Changelog = { Audit() },
                    });
                    repo.Save(lista, atteso);
                    break;
                }
                case TipoVoceCatalogo.Funzionalita:
                {
                    var repo = _state.Master.Funzionalita;
                    var lista = repo.Load();
                    var atteso = EntityStateFingerprint.Clone(lista);
                    var esistente = lista.FirstOrDefault(f => f.Nome.Equals(nome, StringComparison.OrdinalIgnoreCase));
                    if (esistente != null) { nomeFinale = esistente.Nome; break; }
                    var componente = richiesta.Gruppo(GruppoEcu)?.ValoriSelezionati ?? Array.Empty<string>();
                    var tutte = componente.Contains(GruppoAssociazioni.ValoreTutteLeEcu);
                    lista.Add(new Funzionalita
                    {
                        Nome = nome, TutteLeEcu = tutte, EcuAssociate = tutte ? new List<string>() : componente.ToList(),
                        Categorie = richiesta.Gruppo(GruppoCategorie)?.ValoriSelezionati.ToList() ?? new List<string>(),
                        ApplicabilePerVeicolo = richiesta.Gruppo(GruppoVeicoliFunz)?.ValoriSelezionati.ToList() ?? new List<string>(),
                        UltimaModifica = adesso, ModificatoDa = operatore, CreatoDa = operatore, Changelog = { Audit() },
                    });
                    repo.Save(lista, atteso);
                    break;
                }
                default:
                {
                    var repo = _state.Master.Strumenti;
                    var lista = repo.Load();
                    var atteso = EntityStateFingerprint.Clone(lista);
                    var esistente = lista.FirstOrDefault(s => s.Nome.Equals(nome, StringComparison.OrdinalIgnoreCase));
                    if (esistente != null) { nomeFinale = esistente.Nome; break; }
                    lista.Add(new StrumentoDiagnostico
                    {
                        Nome = nome, UltimaModifica = adesso, ModificatoDa = operatore, CreatoDa = operatore, Changelog = { Audit() },
                    });
                    repo.Save(lista, atteso);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            // Scrittura non riuscita: il Save non ha pubblicato nulla, l'editor non seleziona una voce inesistente.
            CrashLogService.Registra("Creazione guidata voce di catalogo", ex);
            AggiungiAvvisoErrore(string.Format(LocalizationService.Instance.Traduci("CreazioneGuidataErroreFmt"), ex.Message));
            return;
        }
        SelezionaVoceCatalogo(tipo, nomeFinale, ricarica: true);
    }

    /// <summary>Stessa selezione dei comandi rapidi storici, senza scrittura sul catalogo.</summary>
    private void SelezionaVoceCatalogo(TipoVoceCatalogo tipo, string nome, bool ricarica)
    {
        switch (tipo)
        {
            case TipoVoceCatalogo.Veicolo:
                NuovoVeicoloNome = "";
                if (ricarica) OnDatiRicaricati();
                VeicoloSelezionato = nome;
                break;
            case TipoVoceCatalogo.Componente:
                NuovoEcuNome = "";
                if (ricarica) OnDatiRicaricati();
                AggiungiEcu(nome);
                break;
            case TipoVoceCatalogo.Funzionalita:
                NuovaFunzionalitaCatalogoNome = "";
                AvvisoFunzionalitaRapida = null;
                if (ricarica) OnDatiRicaricati();
                NuovaFunzionalita = nome;
                AggiungiFunzionalita();
                break;
            default:
                NuovoStrumentoNome = "";
                CaricaStrumenti();
                var opt = StrumentiOptions.FirstOrDefault(o => o.Valore.Equals(nome, StringComparison.OrdinalIgnoreCase));
                if (opt != null) opt.Selezionato = true;
                break;
        }
    }

    // ----- Feedback 2026-11-30 (B2): opzioni UnitLogger dall'import log e guasto manuali -----
    // Punti di creazione dell'editor oltre a Veicolo/componente/Funzionalita'/Strumento. Le Pacchetto (catalogo WU Status,
    // RevisioneUdt) non hanno un punto di creazione interattivo: entrano automaticamente al Salva
    // (RevisioneUdtService.Sincronizza); i template non si creano dall'editor (solo da Impostazioni -> Tipi di test).

    /// <summary>Chiede al dialog; un'eccezione del dialog vale come Annulla (avviso, nessuna scrittura).</summary>
    private async Task<EsitoCreazioneGuidata?> ChiediCreazioneGuidataAsync(
        Func<RichiestaCreazioneGuidata, Task<EsitoCreazioneGuidata?>> handler, RichiestaCreazioneGuidata richiesta)
    {
        try { return await handler(richiesta); }
        catch (Exception ex)
        {
            CrashLogService.Registra("Creazione guidata (dialog)", ex);
            AggiungiAvvisoErrore(string.Format(LocalizationService.Instance.Traduci("CreazioneGuidataErroreFmt"), ex.Message));
            return null;
        }
    }

    /// <summary>Import log UnitLogger: ogni opzione Menu/Submenu che il piano aggiungerebbe al catalogo UnitLogger condiviso passa dal
    /// dialog, con le opzioni simili gia' configurate. "Usa questa" = il campo riceve l'opzione esistente e il catalogo non
    /// si scrive; "Crea" = piano invariato (opzione aggiunta all'applicazione, una sola scrittura come prima); Annulla =
    /// null, l'intero import e' annullato e nulla cambia (catalogo ed editor). Associazioni: nessuna (un'opzione di lista
    /// non ha legami con altri cataloghi). Senza dialog o senza opzioni nuove il piano torna invariato.</summary>
    private async Task<PianoImportUdt?> PianoConOpzioniUdtGuidateAsync(PianoImportUdt piano)
    {
        var handler = CreazioneGuidataHandler ?? CreazioneGuidataDialogService.Handler;
        if (handler == null || piano.Scritture.All(s => s.OpzioneCatalogo == null)) return piano;
        var scritture = new List<ScritturaCampoUdt>(piano.Scritture.Count);
        foreach (var scrittura in piano.Scritture)
        {
            if (scrittura.OpzioneCatalogo is not { } opzione || scrittura.Destinazione is not { } destinazione
                || scrittura.ChiaveDestinazione is not { } chiave)
            {
                scritture.Add(scrittura);
                continue;
            }
            var esistenti = TrovaStrumento("UnitLogger")?.Campi.FirstOrDefault(c => c.Nome == opzione.NomeCampo)?.OpzioniLista.ToList() ?? new List<string>();
            var richiesta = new RichiestaCreazioneGuidata
            {
                Tipo = TipoVoceCatalogo.OpzioneUdt,
                NomeProposto = opzione.Opzione,
                IdTest = TestCase.Id ?? "",
                Simili = SomiglianzaVociCatalogoService.TrovaSimili(opzione.Opzione, esistenti),
            };
            var esito = await ChiediCreazioneGuidataAsync(handler, richiesta);
            switch (esito?.Azione)
            {
                case AzioneCreazioneGuidata.UsaEsistente
                    when esistenti.FirstOrDefault(o => o.Equals(esito.NomeEsistente, StringComparison.OrdinalIgnoreCase)) is { } scelta:
                    scritture.Add(scrittura with { Valore = scelta, Applica = () => destinazione[chiave] = scelta, OpzioneCatalogo = null });
                    break;
                case AzioneCreazioneGuidata.CreaNuova:
                    scritture.Add(scrittura);
                    break;
                default:
                    return null;
            }
        }
        return piano with { Scritture = scritture };
    }

    /// <summary>"Aggiungi guasto" con codice manuale (feedback 2026-11-30, B2): se il codice non e' nell'elenco dei guasti dei
    /// requisiti per il componente scelta ma ce ne sono di simili, li propone. "Usa questa" = seleziona il guasto dell'elenco (con il
    /// suo requisito) e l'aggiunta prosegue da elenco; "Crea" = aggiunta manuale storica; Annulla = nessuna operazione
    /// aggiunta. Nessuna scrittura di catalogo (il guasto manuale vive solo nelle operazioni del test) e nessuna associazione
    /// in piu': componente, veicolo e requisito sono gia' quelli del blocco, validati dall'aggiunta storica. True = annullato:
    /// il chiamante non prosegue.</summary>
    private async Task<bool> DtcManualeGuidatoAnnullatoAsync()
    {
        var handler = CreazioneGuidataHandler ?? CreazioneGuidataDialogService.Handler;
        var codice = (DtcInsCodiceManuale ?? "").Trim();
        var componente = (DtcInsEcu ?? "").Trim();
        if (handler == null || DtcInsScelto != null || componente.Length == 0 || VeicoloDtcMancante || !DtcOperazioneRegole.CodiceValido(codice)) return false;
        var elenco = CostruisciDtcInsDaSnapshot(SnapshotDtcIns()).Where(o => o.Componente.Equals(componente, StringComparison.OrdinalIgnoreCase)).ToList();
        var codici = elenco.Select(o => o.Codice).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (codici.Contains(codice, StringComparer.OrdinalIgnoreCase)) return false;
        var simili = SomiglianzaVociCatalogoService.TrovaSimili(codice, codici);
        if (simili.Count == 0) return false;

        var esito = await ChiediCreazioneGuidataAsync(handler, new RichiestaCreazioneGuidata
        {
            Tipo = TipoVoceCatalogo.Guasto, NomeProposto = codice, IdTest = TestCase.Id ?? "", Simili = simili,
        });
        switch (esito?.Azione)
        {
            case AzioneCreazioneGuidata.UsaEsistente:
                var requisito = RequisitoDaEtichetta(DtcInsRequisitoSel);
                var scelta = elenco.Where(o => o.Codice.Equals(esito.NomeEsistente, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(o => string.Equals(o.RequisitoId, requisito, StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
                if (scelta == null) return true;
                DtcInsScelto = scelta; // svuota il codice manuale: l'aggiunta prosegue dall'elenco
                return false;
            case AzioneCreazioneGuidata.CreaNuova:
                return false;
            default:
                return true;
        }
    }
}
