using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Completezza it/en/fr delle chiavi dello stato operativo e dei messaggi specifici dei marker di transazione.</summary>
[Collection("Localization")]
public class StorageHealthLocalizzazioneTests
{
    private static IEnumerable<string> ChiaviSalute() =>
        LocalizationService.TraduzioniItalianoInglese.Keys.Where(k => k.StartsWith("Salute", StringComparison.Ordinal) || k.StartsWith("TxMarker", StringComparison.Ordinal) || k == "TxVerificaNonPossibileFmt");

    [Fact]
    public void ChiaviSalute_Presenti_InTutteELeTreLingue_NonVuote()
    {
        var chiavi = ChiaviSalute().ToList();
        Assert.True(chiavi.Count >= 60, "attese le chiavi dello stato operativo");
        foreach (var k in chiavi)
        {
            var (it, en) = LocalizationService.TraduzioniItalianoInglese[k];
            Assert.False(string.IsNullOrWhiteSpace(it), k + " it");
            Assert.False(string.IsNullOrWhiteSpace(en), k + " en");
            Assert.True(LocalizationService.TraduzioniFrancesi.TryGetValue(k, out var fr) && !string.IsNullOrWhiteSpace(fr), k + " fr");
        }
    }

    [Fact]
    public void OgniStatoEMotivo_HaUnTestoLocalizzato()
    {
        var loc = LocalizationService.Instance;
        var originale = loc.Lingua;
        try
        {
            foreach (var lingua in new[] { "it", "en", "fr" })
            {
                loc.Lingua = lingua;
                foreach (var stato in Enum.GetValues<OperationalState>())
                {
                    var l = StorageHealthText.StateLabel(stato);
                    Assert.False(string.IsNullOrWhiteSpace(l));
                    Assert.DoesNotContain("Salute", l);
                }
                foreach (var motivo in Enum.GetValues<OperationalReason>())
                {
                    var snap = StorageHealthSnapshot.Unchecked with
                    {
                        State = new OperationalStateResult(OperationalState.Online, motivo, ["TC-1"], SyncEvidence.NotVerified),
                        TransactionsInRecovery = 2, PendingUploads = 3, PendingLocalDrafts = 1
                    };
                    var testo = StorageHealthText.Reason(snap);
                    Assert.False(string.IsNullOrWhiteSpace(testo), $"{lingua}/{motivo}");
                    Assert.DoesNotContain("SaluteMotivo", testo);
                }
                Assert.Contains(lingua == "it" ? "non verificata" : lingua == "en" ? "not verified" : "non vérifiée",
                    StorageHealthText.Sync(SyncEvidence.NotVerified));
            }
        }
        finally { loc.Lingua = originale; }
    }

    [Fact]
    public void MessaggioMarkerAttivo_DiceChe_Chi_Da_Quando_CosaFaDitm_CosaPuoiFare()
    {
        var loc = LocalizationService.Instance;
        var originale = loc.Lingua;
        try
        {
            loc.Lingua = "it";
            var t = string.Format(loc.Traduci("TxMarkerAttivoFmt"), "FEDERICO", "salvataggio NC", "10:00", "10:05");
            Assert.Contains("FEDERICO", t);
            Assert.Contains("salvataggio NC", t);
            Assert.Contains("10:00", t);
            Assert.Contains("RBG - QATRIVO ricontrolla da solo", t);
            Assert.Contains("Puoi continuare a lavorare", t);
        }
        finally { loc.Lingua = originale; }
    }
}
