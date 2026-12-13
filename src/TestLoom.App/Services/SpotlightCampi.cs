namespace TestLoom.App.Services;

/// <summary>Evidenziazione (Spotlight) di un campo dell'editor Test segnalato dalla validazione ("campo-" + chiave
/// CampiSistema). Spotlight.TargetId è statico: senza un rilascio esplicito l'evidenziazione sopravviveva al test e
/// ricompariva sul campo omonimo di ogni editor aperto dopo (bug utente 2026-11-27: componente sempre gialla sui test
/// successivi a un salvataggio fallito). Tocca solo i target "campo-", mai quelli del tour guidato.</summary>
public static class SpotlightCampi
{
    public const string Prefisso = "campo-";

    public static void Evidenzia(string chiave) => Spotlight.TargetId = Prefisso + chiave;

    /// <summary>Chiave CampiSistema attualmente evidenziata, null se nessun campo dell'editor lo è.</summary>
    public static string? ChiaveEvidenziata =>
        Spotlight.TargetId is { } id && id.StartsWith(Prefisso, StringComparison.Ordinal) ? id[Prefisso.Length..] : null;

    /// <summary>Spegne l'evidenziazione di un campo (apertura/creazione di un altro test, editor chiuso).</summary>
    public static void Rilascia()
    {
        if (ChiaveEvidenziata != null) Spotlight.TargetId = null;
    }

    /// <summary>Spegne l'evidenziazione quando il campo evidenziato risulta ora compilato.</summary>
    public static void RilasciaSeCompilato(Func<string, bool> compilato)
    {
        if (ChiaveEvidenziata is { } chiave && compilato(chiave)) Spotlight.TargetId = null;
    }
}
