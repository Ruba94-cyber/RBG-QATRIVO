namespace TestLoom.App.Services;

public enum EsitoMonitorOneDrive
{
    /// <summary>Client attivo e nessun caricamento fermo.</summary>
    Ok,
    /// <summary>Il client OneDrive non è in esecuzione da oltre la soglia.</summary>
    ClientNonAttivo,
    /// <summary>Il PC non ha Internet da oltre la soglia.</summary>
    Offline,
    /// <summary>Uno o più file sono "in attesa di caricamento" da oltre la soglia: il client non sta sincronizzando (pausa, errore, rete).</summary>
    CaricamentoFermo,
}

public sealed class OneDriveMonitorOptions
{
    /// <summary>Quanto deve restare assente il client prima di bloccare (evita falsi allarmi per un riavvio del client).</summary>
    public TimeSpan SogliaClientAssente { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Quanto può restare un file in attesa di caricamento prima di considerare la sincronizzazione ferma.</summary>
    public TimeSpan SogliaCaricamentoFermo { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Oltre questo tempo una coda di caricamento ferma genera un AVVISO (mai un blocco).</summary>
    public TimeSpan SogliaAvvisoCaricamento { get; init; } = TimeSpan.FromMinutes(30);
}

/// <param name="OfflineInformativo">Sonda Internet fallita da oltre la soglia ma client attivo e radice scrivibile: stato degradato solo informativo.</param>
/// <param name="FileInCoda">File in attesa di caricamento (qualunque eta'): "N modifiche in coda di caricamento", solo diagnostico.</param>
/// <param name="FileFermiOltreAvviso">File in coda da oltre <see cref="OneDriveMonitorOptions.SogliaAvvisoCaricamento"/>: solo avviso.</param>
public sealed record RisultatoMonitorOneDrive(EsitoMonitorOneDrive Esito, int FileFermi, bool OfflineInformativo = false,
    int FileInCoda = 0, int FileFermiOltreAvviso = 0)
{
    public bool Sicuro => Esito == EsitoMonitorOneDrive.Ok;
}

/// <summary>
/// Verifica CONTINUA (durante la sessione) che OneDrive sia presente e stia sincronizzando. Senza, i file scritti localmente non
/// raggiungono gli altri PC e si rischia di lavorare su dati non allineati: il chiamante porta il workspace in sola lettura.
/// Tiene in memoria da quando ciascun file è in attesa di caricamento: un file che resta in attesa oltre la soglia indica un
/// client in pausa, scollegato o in errore, cosa che il solo controllo "processo in esecuzione" non vede.
/// Gli allegati solo online e i file temporanei non contano (stesso filtro della verifica di avvio/chiusura).
/// </summary>
public sealed class OneDriveMonitorContinuo
{
    private readonly IOneDriveAccesso _accesso;
    private readonly OneDriveMonitorOptions _opzioni;
    private readonly Func<DateTime> _oraUtc;
    private readonly Dictionary<string, DateTime> _inAttesaDal = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? _clientAssenteDal;
    private DateTime? _offlineDal;

    public OneDriveMonitorContinuo(IOneDriveAccesso accesso, OneDriveMonitorOptions? opzioni = null, Func<DateTime>? oraUtc = null)
    {
        _accesso = accesso;
        _opzioni = opzioni ?? new OneDriveMonitorOptions();
        _oraUtc = oraUtc ?? (() => DateTime.UtcNow);
    }

    /// <summary>Un giro di controllo. Può toccare il disco: chiamare fuori dal thread UI. Non lancia: un errore di lettura non blocca.</summary>
    public RisultatoMonitorOneDrive Controlla(string radice, CancellationToken ct = default)
    {
        var ora = _oraUtc();
        try
        {
            if (!_accesso.ClientInEsecuzione())
            {
                _clientAssenteDal ??= ora;
                if (ora - _clientAssenteDal.Value >= _opzioni.SogliaClientAssente)
                    return new RisultatoMonitorOneDrive(EsitoMonitorOneDrive.ClientNonAttivo, 0);
                return new RisultatoMonitorOneDrive(EsitoMonitorOneDrive.Ok, 0);
            }
            _clientAssenteDal = null;

            // La sonda di rete (TCP/HTTP) da sola NON e' una prova di "offline": con proxy/VPN/firewall da' falsi negativi.
            // Blocca (Offline) solo se, oltre alla sonda, anche la radice non e' raggiungibile/scrivibile; con client attivo e
            // radice scrivibile resta uno stato degradato informativo e il controllo prosegue (coda di caricamento inclusa).
            var offlineInformativo = false;
            if (!_accesso.InternetOnline())
            {
                _offlineDal ??= ora;
                if (ora - _offlineDal.Value >= _opzioni.SogliaClientAssente)
                {
                    if (!_accesso.RadiceRaggiungibileScrivibile(radice))
                        return new RisultatoMonitorOneDrive(EsitoMonitorOneDrive.Offline, 0);
                    offlineInformativo = true;
                }
            }
            else _offlineDal = null;

            var scansione = _accesso.Scansiona(radice, Array.Empty<string>(), ct);
            var inAttesa = scansione.DaAllineare
                .Where(f => f.Stato == StatoFileCloud.InAttesaCaricamento && OneDriveSyncService.Rilevante(radice, f, avvio: false))
                .Select(f => f.Percorso)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var chiave in _inAttesaDal.Keys.Where(k => !inAttesa.Contains(k)).ToList()) _inAttesaDal.Remove(chiave);
            foreach (var percorso in inAttesa) _inAttesaDal.TryAdd(percorso, ora);

            var fermi = _inAttesaDal.Count(kv => ora - kv.Value >= _opzioni.SogliaCaricamentoFermo);
            var oltreAvviso = _inAttesaDal.Count(kv => ora - kv.Value >= _opzioni.SogliaAvvisoCaricamento);
            return fermi > 0
                ? new RisultatoMonitorOneDrive(EsitoMonitorOneDrive.CaricamentoFermo, fermi, offlineInformativo, _inAttesaDal.Count, oltreAvviso)
                : new RisultatoMonitorOneDrive(EsitoMonitorOneDrive.Ok, 0, offlineInformativo, _inAttesaDal.Count, 0);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // Un errore del controllo stesso (disco momentaneamente non leggibile) non e' una prova che OneDrive sia fermo:
            // non cambia lo stato e viene solo registrato.
            DiagnosticTraceService.Registra("OneDrive.MonitorContinuo", $"errore={ex.GetType().Name}: {ex.Message}");
            return new RisultatoMonitorOneDrive(EsitoMonitorOneDrive.Ok, 0);
        }
    }
}
