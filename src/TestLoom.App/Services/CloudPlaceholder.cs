namespace TestLoom.App.Services;

/// <summary>
/// Riconosce i placeholder OneDrive Files On-Demand non idratati (attributi Offline / RECALL_ON_OPEN / RECALL_ON_DATA_ACCESS). Un file in
/// questo stato non e' "assente" ne' "illeggibile": il contenuto esiste nel cloud e va solo scaricato. Qualunque decisione distruttiva
/// (quarantena, cancellazione) basata sul suo stato propagherebbe la cancellazione al cloud: in quel caso si attende.
/// </summary>
internal static class CloudPlaceholder
{
    internal const FileAttributes Attributi =
        FileAttributes.Offline | (FileAttributes)0x00040000 /* RECALL_ON_OPEN */ | (FileAttributes)0x00400000 /* RECALL_ON_DATA_ACCESS */;

    /// <summary>Vero se il file esiste ed e' un placeholder non idratato. Mai un'eccezione (errore di attributi = non placeholder).</summary>
    internal static bool EPlaceholder(string path)
    {
        try { return File.Exists(path) && (File.GetAttributes(path) & Attributi) != 0; }
        catch (Exception) { return false; }
    }
}
