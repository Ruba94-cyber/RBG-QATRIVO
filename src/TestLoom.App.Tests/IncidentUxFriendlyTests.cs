using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Messaggi chiari per chi lavora (foto dal PC reale del 12/12): una frase per PC, data esplicita, nessun falso "salvataggio di questo PC".</summary>
[Collection("Localization")]
public class IncidentUxFriendlyTests
{
    private static T ConLingua<T>(string lingua, Func<T> f)
    {
        var loc = LocalizationService.Instance; var prima = loc.Lingua;
        try { loc.Lingua = lingua; return f(); } finally { loc.Lingua = prima; }
    }

    [Fact]
    public void BozzeVecchie_NonSonoUnIncidenteNeCambianoLoStato()
    {
        var snap = new StorageHealthSnapshot { PendingLocalDrafts = 3, RecentLocalDrafts = 0, CheckedUtc = DateTime.UtcNow };
        Assert.False(snap.NeedsIncidentGuide);
        Assert.Equal(0, snap.ActiveLocalDrafts);
    }

    [Fact]
    public void BozzeRecenti_SiSegnalano()
    {
        var snap = new StorageHealthSnapshot { PendingLocalDrafts = 3, RecentLocalDrafts = 1, CheckedUtc = DateTime.UtcNow };
        Assert.True(snap.NeedsIncidentGuide);
        Assert.Equal(1, snap.ActiveLocalDrafts);
    }

    [Fact]
    public void BozzeNonMisurate_UsanoIlTotale_ComportamentoPrecedente()
    {
        var snap = new StorageHealthSnapshot { PendingLocalDrafts = 2 };
        Assert.True(snap.NeedsIncidentGuide);
    }

    [Fact]
    public void DueMarkerDelloStessoPc_UnaSolaFrase_ConGiornoEPcNominato()
    {
        var ieri1 = DateTime.Now.Date.AddDays(-1).AddHours(14).AddMinutes(39).ToUniversalTime();
        var ieri2 = DateTime.Now.Date.AddDays(-1).AddHours(15).AddMinutes(12).ToUniversalTime();
        var snap = new StorageHealthSnapshot
        {
            Abandoned = [new AbandonedNotice("", "FEDERICO", ieri1, false, 10), new AbandonedNotice("", "FEDERICO", ieri2, false, 10)],
        };
        var t = ConLingua("it", () => StorageHealthText.AbandonedBanner(snap));
        Assert.Equal(1, t.Split("FEDERICO").Length - 1 == 1 ? 1 : 0);
        Assert.Contains("ieri alle 14:39", t);
        Assert.Contains("ieri alle 15:12", t);
        Assert.Contains("Non devi fare nulla", t);
        Assert.DoesNotContain("sconosciuto", t);
    }

    [Fact]
    public void QuandoAmichevole_OggiIeriData()
    {
        var adesso = new DateTime(2026, 12, 12, 13, 0, 0);
        var oggi = new DateTime(2026, 12, 12, 9, 5, 0).ToUniversalTime();
        var ieri = new DateTime(2026, 12, 11, 14, 39, 0).ToUniversalTime();
        var prima = new DateTime(2026, 12, 9, 8, 0, 0).ToUniversalTime();
        Assert.StartsWith("oggi alle", ConLingua("it", () => StorageHealthText.QuandoAmichevole(oggi, adesso)));
        Assert.StartsWith("ieri alle", ConLingua("it", () => StorageHealthText.QuandoAmichevole(ieri, adesso)));
        Assert.StartsWith("il ", ConLingua("it", () => StorageHealthText.QuandoAmichevole(prima, adesso)));
    }

    [Fact]
    public void Sintesi_StatoOk_DiceDiNonFareNulla()
    {
        var snap = new StorageHealthSnapshot { CheckedUtc = DateTime.UtcNow, State = new OperationalStateResult(OperationalState.Online, OperationalReason.None, Array.Empty<string>(), SyncEvidence.Verified) };
        var (titolo, azioni) = ConLingua("it", () => StorageHealthText.Sintesi(snap));
        Assert.Equal("Tutto in ordine", titolo);
        Assert.Contains("Niente", Assert.Single(azioni));
    }

    [Fact]
    public void Sintesi_MarkerDiAltroPc_NominaIlPcEIlTempo()
    {
        var snap = new StorageHealthSnapshot
        {
            CheckedUtc = DateTime.UtcNow,
            Abandoned = [new AbandonedNotice("", "FEDERICO", DateTime.UtcNow.AddHours(-20), false, 10)],
            State = new OperationalStateResult(OperationalState.Recovering, OperationalReason.TransactionRecovering, Array.Empty<string>(), SyncEvidence.NotVerified),
        };
        var (_, azioni) = ConLingua("it", () => StorageHealthText.Sintesi(snap));
        var t = string.Join(" ", azioni);
        Assert.Contains("FEDERICO", t);
        Assert.Contains("10 minuti", t);
        Assert.DoesNotContain("baseline", t, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sintesi_UploadInCorso_SpiegaCheNonSiPerdeNulla()
    {
        var snap = new StorageHealthSnapshot
        {
            CheckedUtc = DateTime.UtcNow, PendingUploads = 19,
            State = new OperationalStateResult(OperationalState.SyncPending, OperationalReason.PendingUploads, Array.Empty<string>(), SyncEvidence.NotVerified),
        };
        var (_, azioni) = ConLingua("it", () => StorageHealthText.Sintesi(snap));
        Assert.Contains("19", azioni[0]);
        Assert.Contains("Non perdi nulla", azioni[0]);
    }

    [Fact]
    public void Sintesi_TuttiGliStatiELeLingue_NonRestituisconoChiaviGrezze()
    {
        foreach (var lingua in new[] { "it", "en", "fr" })
            foreach (var motivo in Enum.GetValues<OperationalReason>())
            {
                var snap = new StorageHealthSnapshot
                {
                    CheckedUtc = DateTime.UtcNow, PendingUploads = 2, PendingLocalDrafts = 1,
                    State = new OperationalStateResult(OperationalState.Recovering, motivo, new[] { "A", "B" }, SyncEvidence.NotVerified),
                };
                var (titolo, azioni) = ConLingua(lingua, () => StorageHealthText.Sintesi(snap));
                Assert.DoesNotContain("Salute", titolo);
                Assert.NotEmpty(azioni);
                foreach (var a in azioni) { Assert.DoesNotContain("SaluteFare", a); Assert.False(string.IsNullOrWhiteSpace(a)); }
            }
    }

    [Fact]
    public void GuidaIncidente_Nuova_HaIntroEPassiSemplici()
    {
        var snap = new StorageHealthSnapshot { LocalTransactionLeftovers = 1 };
        var t = ConLingua("it", () => StorageHealthText.IncidentGuide(snap));
        Assert.Contains("dati sono al sicuro", t);
        Assert.Contains("COSA DEVI FARE", t);
        Assert.Contains("Aggiornato", t);
    }

    [Fact]
    public void FinestraBozze_TextBoxDiSolaLettura_HannoBindingOneWay()
    {
        // Regressione: con un binding TwoWay e un convertitore senza ConvertBack, assegnare Text da codice sollevava InvalidCastException ('(unset)' -> String).
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && !File.Exists(Path.Combine(dir, "src", "TestLoom.App", "Views", "FailedSaveDraftsWindow.axaml")); i++) dir = Path.GetFullPath(Path.Combine(dir, ".."));
        var xaml = File.ReadAllText(Path.Combine(dir, "src", "TestLoom.App", "Views", "FailedSaveDraftsWindow.axaml"));
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(xaml, @"<TextBox\b[^>]*?>", System.Text.RegularExpressions.RegexOptions.Singleline))
            if (m.Value.Contains("TraduciConverter")) Assert.Contains("Mode=OneWay", m.Value);
    }
}

[Collection("Localization")]
public class BozzeAmichevoliTests
{
    [Fact]
    public void RigaBozza_UsaNomiComprensibiliENonUnGuid()
    {
        var loc = LocalizationService.Instance; var prima = loc.Lingua;
        try
        {
            loc.Lingua = "it";
            var riga = new FailedSaveDraftInspector.DraftRow("x.json", "x.json", "nonconformita", Guid.NewGuid(), 1, "Rubagotti P.",
                new DateTime(2026, 10, 30, 14, 8, 37, DateTimeKind.Utc),
                "NC-0652 è stato modificato da un altro operatore (revisione aperta 1, revisione corrente 2). Le modifiche locali non sono state sovrascritte.", true, "");
            Assert.Contains("Non conformità", riga.Label);
            Assert.Contains("NC-0652", riga.Label);
            Assert.DoesNotContain(riga.EntityUid.ToString("N"), riga.Label);
            Assert.Contains("al sicuro", riga.Details);
            Assert.Contains("Confronta con la versione attuale", riga.Details);
        }
        finally { loc.Lingua = prima; }
    }

    [Fact]
    public void RigaBozzaNonLeggibile_RestaDistinguibile()
    {
        var loc = LocalizationService.Instance; var prima = loc.Lingua;
        try
        {
            loc.Lingua = "it";
            var riga = new FailedSaveDraftInspector.DraftRow("p", "zz_corrupt.json", "", Guid.Empty, 0, "", DateTime.MinValue, "", false, "");
            Assert.Contains("NON LEGGIBILE", riga.Label);
        }
        finally { loc.Lingua = prima; }
    }
}

public class AvvisoCapitoTests
{
    [Fact]
    public void AvvisoRisolto_DopoHoCapito_NonTornaPiu_EIlCondivisoNonSiToccaMai()
    {
        var root = Path.Combine(Path.GetTempPath(), "TestLoom_capito_" + Guid.NewGuid().ToString("N"));
        var locale = Path.Combine(Path.GetTempPath(), "TestLoom_capito_loc_" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "_ditm", "quarantine", "transactions");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "tx-1.json");
            File.WriteAllText(file, "{\"Marker\":{\"DeviceId\":\"altro\",\"MachineName\":\"FEDERICO\",\"OperatorName\":\"Op\",\"StartedUtc\":\"2026-12-11T14:39:00Z\"}}");

            var prima = IncidentNoticeService.RecentlyResolved(root, "mio", locale);
            var nota = Assert.Single(prima);
            Assert.True(nota.Resolved);
            Assert.NotEqual(Guid.Empty, nota.Id);

            IncidentNoticeService.MarkRead(root, nota.Id, locale);

            Assert.Empty(IncidentNoticeService.RecentlyResolved(root, "mio", locale));
            Assert.True(File.Exists(file)); // nulla cancellato dal condiviso
            // un altro PC (altra cartella locale) continua a vederlo
            Assert.Single(IncidentNoticeService.RecentlyResolved(root, "mio", locale + "_altro"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
            try { Directory.Delete(locale, true); } catch { }
        }
    }
}
