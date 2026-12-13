using System.Text;

namespace TestLoom.App.Services;

/// <summary>Testi localizzati e colori del chip di stato e della finestra di diagnostica. Nessun I/O.</summary>
public static class StorageHealthText
{
    private static string T(string key) => LocalizationService.Instance.Traduci(key);

    public static string StateLabel(OperationalState state, bool verified = true) => !verified ? T("SaluteStatoNonVerificato") : state switch
    {
        OperationalState.Online => T("SaluteStatoOnline"),
        OperationalState.SyncPending => T("SaluteStatoSyncPending"),
        OperationalState.OfflineWorking => T("SaluteStatoOffline"),
        OperationalState.Recovering => T("SaluteStatoRecovering"),
        OperationalState.ConflictDetected => T("SaluteStatoConflitto"),
        _ => T("SaluteStatoCritico"),
    };

    /// <summary>Colore di sfondo del chip (testo bianco; tutti i valori superano il contrasto 4.5:1).</summary>
    public static string ChipColorHex(OperationalState state) => state switch
    {
        OperationalState.Online => "#15803D",
        OperationalState.SyncPending => "#1D4ED8",
        OperationalState.OfflineWorking => "#475569",
        OperationalState.Recovering => "#B45309",
        OperationalState.ConflictDetected => "#C2410C",
        _ => "#B91C1C",
    };

    public static string Reason(StorageHealthSnapshot s)
    {
        var r = s.State;
        return r.Reason switch
        {
            OperationalReason.None => T("SaluteMotivoNone"),
            OperationalReason.NotChecked => T("SaluteMotivoNotChecked"),
            OperationalReason.RootNotVerifiable => T("SaluteMotivoRootNotVerifiable"),
            OperationalReason.VersionIncompatible => T("SaluteMotivoVersionIncompatible"),
            OperationalReason.DiskCritical => T("SaluteMotivoDiskCritical"),
            OperationalReason.RootUnreachable => T("SaluteMotivoRootUnreachable"),
            OperationalReason.RootSlow => T("SaluteMotivoRootSlow"),
            OperationalReason.CatalogIncomplete => T("SaluteMotivoCatalogIncomplete"),
            OperationalReason.TransactionRecovering => string.Format(T("SaluteMotivoTransactionRecoveringFmt"), s.TransactionsInRecovery),
            OperationalReason.JournalTailDamaged => T("SaluteMotivoJournalTailDamaged"),
            OperationalReason.RecentIoError => T("SaluteMotivoRecentIoError"),
            OperationalReason.OneDriveGate => T("SaluteMotivoOneDriveGate"),
            OperationalReason.Conflicts => string.Format(T("SaluteMotivoConflictsFmt"), r.AffectedEntities.Count) +
                " " + string.Join(", ", r.AffectedEntities.Take(5)) + (r.AffectedEntities.Count > 5 ? ", ..." : ""),
            OperationalReason.PendingUploads => string.Format(T("SaluteMotivoPendingUploadsFmt"), s.PendingUploads),
            OperationalReason.PendingLocalDrafts => string.Format(T("SaluteMotivoPendingDraftsFmt"), s.PendingLocalDrafts),
            _ => "",
        };
    }

    public static string Sync(SyncEvidence e) => e switch
    {
        SyncEvidence.Verified => T("SaluteSyncVerificata"),
        SyncEvidence.NotVerified => T("SaluteSyncNonVerificata"),
        _ => T("SaluteSyncNonApplicabile"),
    };

    public static string Tooltip(StorageHealthSnapshot s)
    {
        var sb = new StringBuilder(Reason(s));
        if (s.State.Sync == SyncEvidence.NotVerified) sb.Append(" (").Append(T("SaluteSyncNonVerificata")).Append(')');
        return string.Format(T("SaluteChipTooltipFmt"), sb.ToString());
    }

    /// <summary>"oggi alle 14:39" / "ieri alle 14:39" / "il 09/12 alle 14:39": l'ora da sola e' ambigua quando l'interruzione risale a ieri.</summary>
    public static string QuandoAmichevole(DateTime utc, DateTime? adessoLocale = null)
    {
        if (utc == default) return T("TxSconosciuto");
        var l = utc.ToLocalTime();
        var oggi = (adessoLocale ?? DateTime.Now).Date;
        var ora = l.ToString("t");
        if (l.Date == oggi) return string.Format(T("SaluteQuandoOggiFmt"), ora);
        if (l.Date == oggi.AddDays(-1)) return string.Format(T("SaluteQuandoIeriFmt"), ora);
        return string.Format(T("SaluteQuandoDataFmt"), l.ToString("d"), ora);
    }

    public static string AbandonedText(AbandonedNotice n)
    {
        var op = string.IsNullOrWhiteSpace(n.Operator) ? T("SaluteOperatoreSconosciuto") : n.Operator;
        var machine = string.IsNullOrWhiteSpace(n.Machine) ? T("TxSconosciuto") : n.Machine;
        var quando = QuandoAmichevole(n.StartedUtc);
        return n.Resolved
            ? string.Format(T("SaluteInterrottoRisoltoFmt"), op, machine, quando)
            : string.Format(T("SaluteInterrottoAttesaFmt"), op, machine, quando, n.RemainingMinutes);
    }

    /// <summary>Testo del banner non bloccante per i salvataggi interrotti da altri PC: una frase per PC (non una per marker), senza gergo.</summary>
    public static string AbandonedBanner(StorageHealthSnapshot s)
    {
        var frasi = new List<string>();
        foreach (var g in s.Abandoned.GroupBy(n => (string.IsNullOrWhiteSpace(n.Machine) ? T("TxSconosciuto") : n.Machine, n.Resolved)).Take(2))
        {
            var quando = string.Join(", ", g.OrderBy(n => n.StartedUtc).Select(n => QuandoAmichevole(n.StartedUtc)).Distinct());
            frasi.Add(g.Key.Resolved
                ? string.Format(T("SaluteBannerRisoltoFmt"), g.Key.Item1, g.Count(), quando)
                : string.Format(T("SaluteBannerAttesaFmt"), g.Key.Item1, g.Count(), quando, g.Max(n => n.RemainingMinutes)));
        }
        return string.Join(" ", frasi);
    }

    /// <summary>Sintesi in parole semplici: titolo e cosa deve fare (davvero) chi sta guardando. Nessun gergo, nessun elenco di campi tecnici.</summary>
    private static string UploadConNomi(StorageHealthSnapshot s)
    {
        var testo = string.Format(T("SaluteFareUploadFmt"), s.PendingUploads);
        return s.PendingUploadFiles.Count == 0 ? testo : testo + " " + string.Format(T("SaluteFareUploadFileFmt"), string.Join(", ", s.PendingUploadFiles));
    }

    public static (string Titolo, IReadOnlyList<string> Azioni) Sintesi(StorageHealthSnapshot s)
    {
        var azioni = new List<string>();
        var inAttesa = s.Abandoned.Where(n => !n.Resolved).ToList();
        if (s.CheckedUtc == default) return (T("SaluteSintesiAttesa"), new[] { T("SaluteFareNonControllato") });
        string titolo;
        switch (s.State.Reason)
        {
            case OperationalReason.None:
                titolo = T("SaluteSintesiOk"); azioni.Add(T("SaluteFareOk")); break;
            case OperationalReason.NotChecked:
                titolo = T("SaluteSintesiAttesa"); azioni.Add(T("SaluteFareNonControllato")); break;
            case OperationalReason.RootNotVerifiable:
            case OperationalReason.RootUnreachable:
            case OperationalReason.RootSlow:
                titolo = T("SaluteSintesiCritico"); azioni.Add(T("SaluteFareCartella")); break;
            case OperationalReason.VersionIncompatible:
                titolo = T("SaluteSintesiAttenzione"); azioni.Add(T("SaluteFareVersione")); break;
            case OperationalReason.DiskCritical:
                titolo = T("SaluteSintesiAttenzione"); azioni.Add(T("SaluteFareDisco")); break;
            case OperationalReason.CatalogIncomplete:
                titolo = T("SaluteSintesiAttenzione"); azioni.Add(T("SaluteFareOperatori")); break;
            case OperationalReason.TransactionRecovering:
                titolo = T("SaluteSintesiAttesa");
                azioni.Add(inAttesa.Count > 0
                    ? string.Format(T("SaluteFareAltroPcFmt"), string.Join(", ", inAttesa.Select(n => string.IsNullOrWhiteSpace(n.Machine) ? T("TxSconosciuto") : n.Machine).Distinct()), inAttesa.Max(n => n.RemainingMinutes))
                    : T("SaluteFareSincronizzazione"));
                break;
            case OperationalReason.Conflicts:
                titolo = T("SaluteSintesiAttenzione");
                azioni.Add(string.Format(T("SaluteFareConflittiFmt"), string.Join(", ", s.State.AffectedEntities.Take(5)) + (s.State.AffectedEntities.Count > 5 ? ", ..." : "")));
                break;
            case OperationalReason.PendingUploads:
                titolo = T("SaluteSintesiAttesa"); azioni.Add(UploadConNomi(s)); break;
            case OperationalReason.PendingLocalDrafts:
                titolo = T("SaluteSintesiAttenzione"); azioni.Add(string.Format(T("SaluteFareBozzeFmt"), s.ActiveLocalDrafts)); break;
            default:
                titolo = T("SaluteSintesiAttesa"); azioni.Add(T("SaluteFareSincronizzazione")); break;
        }
        // Cose in piu' che non cambiano lo stato ma che chi legge deve sapere.
        if (s.State.Reason != OperationalReason.TransactionRecovering && inAttesa.Count > 0)
            azioni.Add(string.Format(T("SaluteFareAltroPcFmt"), string.Join(", ", inAttesa.Select(n => string.IsNullOrWhiteSpace(n.Machine) ? T("TxSconosciuto") : n.Machine).Distinct()), inAttesa.Max(n => n.RemainingMinutes)));
        if (s.State.Reason != OperationalReason.PendingUploads && s.PendingUploads > 0)
            azioni.Add(UploadConNomi(s));
        if (s.State.Reason != OperationalReason.PendingLocalDrafts && s.ActiveLocalDrafts > 0)
            azioni.Add(string.Format(T("SaluteFareBozzeFmt"), s.ActiveLocalDrafts));
        return (titolo, azioni);
    }

    /// <summary>Passi per chi ha causato l'interruzione, con cio' che TestLoom ha gia' fatto automaticamente.</summary>
    public static string IncidentGuide(StorageHealthSnapshot s)
    {
        var sb = new StringBuilder();
        sb.AppendLine(T("IncidenteGuida2Intro")).AppendLine();
        sb.AppendLine(T("IncidenteGuida2FareTitolo"));
        // Passi dalla nota (localizzati chiave per chiave, ContactMaster incluso); senza note con passi, i passi generali.
        var passi = PassiIncidente(s);
        if (passi.Count == 0)
        {
            sb.AppendLine(T("IncidenteGuida2Passo1")).AppendLine(T("IncidenteGuida2Passo2"));
        }
        else
            foreach (var p in passi) sb.AppendLine(p);
        if (s.ActiveLocalDrafts > 0) sb.AppendLine(string.Format(T("IncidenteGuida2PassoBozzeFmt"), s.ActiveLocalDrafts));
        sb.AppendLine(T("IncidenteGuida2Passo4"));
        if (s.IncidentNotices.Any(n => n.RequiresMaster)) sb.AppendLine().AppendLine(T("IncidenteRichiedeMaster"));
        sb.AppendLine();
        sb.AppendLine(T("IncidenteGiaFattoTitolo"));
        var risolti = s.IncidentNotices.Where(n => n.Resolved).ToList();
        foreach (var n in risolti)
        {
            sb.AppendLine(string.Format(T("IncidenteGiaFattoRisoltoFmt"), n.ResolvedUtc.ToLocalTime().ToString("g"), EsitoLocalizzato(n.Outcome)));
            var dettaglio = DettaglioLocalizzato(n);
            if (dettaglio.Length > 0) sb.AppendLine(string.Format(T("IncidenteDettaglioFmt"), dettaglio));
            if (!string.IsNullOrWhiteSpace(n.Reason)) sb.AppendLine(string.Format(T("IncidenteMotivoFmt"), MotivoLocalizzato(n.Reason)));
        }
        if (risolti.Count < Math.Max(1, s.IncidentNotices.Count) || s.LocalTransactionLeftovers > 0)
            sb.AppendLine(T("IncidenteGiaFattoInCorso"));
        if (s.LocalTransactionLeftovers > 0) sb.AppendLine().Append(string.Format(T("IncidenteGuida2LocaliFmt"), s.LocalTransactionLeftovers));
        return sb.ToString().TrimEnd();
    }

    /// <summary>Chiave localizzata se esiste, altrimenti il valore grezzo (note scritte da versioni precedenti o chiavi sconosciute).</summary>
    private static string TraduciOppure(string chiave, string fallback)
    {
        var t = T(chiave);
        return string.Equals(t, chiave, StringComparison.Ordinal) ? fallback : t;
    }

    public static string EsitoLocalizzato(string outcome) => TraduciOppure("IncidenteEsito_" + outcome, outcome);
    public static string MotivoLocalizzato(string reason) => TraduciOppure("IncidenteMotivo_" + reason, reason);

    /// <summary>Dettaglio nella lingua corrente: dalla chiave+argomenti della nota se presenti, altrimenti il testo italiano originale.</summary>
    public static string DettaglioLocalizzato(IncidentNotice n)
    {
        if (!string.IsNullOrEmpty(n.DetailKey))
        {
            var fmt = T(n.DetailKey);
            if (!string.Equals(fmt, n.DetailKey, StringComparison.Ordinal))
            {
                try { return string.Format(fmt, (n.DetailArgs ?? Array.Empty<string>()).Cast<object>().ToArray()); }
                catch (FormatException) { /* argomenti incoerenti: ricade sul testo originale */ }
            }
        }
        return n.Detail ?? "";
    }

    /// <summary>Unione ordinata, senza duplicati, dei passi consigliati nelle note, ciascuno localizzato. Passo sconosciuto: omesso.</summary>
    public static IReadOnlyList<string> PassiIncidente(StorageHealthSnapshot s)
    {
        var res = new List<string>();
        var visti = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in s.IncidentNotices)
            foreach (var passo in n.Steps ?? Array.Empty<string>())
            {
                if (!visti.Add(passo)) continue;
                var t = T("IncidenteStep_" + passo);
                if (!string.Equals(t, "IncidenteStep_" + passo, StringComparison.Ordinal)) res.Add(t);
            }
        return res;
    }

    public static string Time(DateTime? utc) =>
        utc is DateTime d && d != default ? d.ToLocalTime().ToString("g") : T("SaluteMai");

    private static string Mb(long? bytes) => bytes is long b ? $"{b / (1024 * 1024)} MB" : T("SaluteNonDisponibile");

    /// <summary>Elenco etichetta/valore mostrato nella finestra (stesso ordine della richiesta di prodotto).</summary>
    public static IReadOnlyList<(string Label, string Value)> Rows(StorageHealthSnapshot s)
    {
        var rows = new List<(string, string)>
        {
            (T("SaluteTitolo"), StateLabel(s.State.State, s.CheckedUtc != default) + " - " + Reason(s)),
            (T("SaluteSincronizzazione"), Sync(s.State.Sync)),
            (T("SaluteCartella"), s.RootCondition == SharedRootCondition.Ok
                ? (s.RootLooksNew ? T("SaluteCartellaNuova") : T("SaluteCartellaOk"))
                : s.RootDetail),
            (T("SaluteUltimaLettura"), Time(s.LastVerifiedReadUtc)),
            (T("SaluteUltimoSalvataggio"), Time(s.LastSaveUtc)),
            (T("SaluteModificheLocali"), string.Format(T("SaluteModificheLocaliFmt"), s.PendingUploads, s.PendingLocalDrafts)),
            (T("SaluteModificheAttenzione"), s.PendingChangesNeedAttention == 0 ? T("SaluteNessuno") : string.Format(T("SaluteModificheAttenzioneFmt"), s.PendingChangesNeedAttention)),
            (T("SaluteTransazioni"), string.Format(T("SaluteTransazioniFmt"), s.TransactionsInRecovery, s.TransactionsInProgressElsewhere, s.QuarantinedTransactions)),
            (T("SaluteInterrotti"), s.Abandoned.Count == 0 ? T("SaluteNessuno") : string.Join(" ", s.Abandoned.Select(AbandonedText))),
            (T("SaluteConflitti"), s.ConflictEntities.Count == 0 ? T("SaluteNessuno") : string.Join(", ", s.ConflictEntities.Take(20))),
            (T("SaluteIntegrita"), IntegrityOk(s) ? T("SaluteIntegritaOk") : T("SaluteIntegritaKo")),
            (T("SaluteUltimoBackup"), Time(s.LastBackupUtc)),
            (T("SaluteAnomalieOperatori"), s.CatalogState switch
            {
                StatoCatalogoOperatori.Completo => T("SaluteOperatoriOk"),
                StatoCatalogoOperatori.VuotoCertificato => T("SaluteOperatoriVuoto"),
                _ => T("SaluteOperatoriKo") + (string.IsNullOrEmpty(s.CatalogDetail) ? "" : ": " + s.CatalogDetail),
            }),
            (T("SaluteDisco"), string.Format(T("SaluteDiscoFmt"), Mb(s.LocalFreeBytes), Mb(s.RootFreeBytes))),
        };
        return rows;
    }

    public static bool IntegrityOk(StorageHealthSnapshot s) =>
        s.MarkersConsistent && !s.JournalTailDamaged && s.LedgerVisible && s.VersionCompatible && s.RootCondition == SharedRootCondition.Ok;

    public static string Report(StorageHealthSnapshot s, IReadOnlyList<HealthLogEntry>? log = null)
    {
        var sb = new StringBuilder();
        foreach (var (l, v) in Rows(s)) sb.Append(l).Append(": ").AppendLine(v);
        sb.AppendLine(string.Format(T("SaluteControllatoFmt"), Time(s.CheckedUtc), (int)s.Duration.TotalMilliseconds, s.Trigger));
        foreach (var m in s.Markers)
            sb.AppendLine($"  marker {m.Id:N} PC={m.Device} {m.Description} avvio={Time(m.StartedUtc)} scaduto={m.Expired} {m.Verdict}");
        if (!string.IsNullOrEmpty(s.MarkersMessage)) sb.AppendLine("  " + s.MarkersMessage);
        if (!string.IsNullOrEmpty(s.JournalTailDetail)) sb.AppendLine("  journal: " + s.JournalTailDetail);
        foreach (var w in s.Warnings) sb.AppendLine("  ! " + w);
        if (log != null && log.Count > 0)
        {
            sb.AppendLine();
            foreach (var e in log.TakeLast(50)) sb.AppendLine($"{e.Utc.ToLocalTime():HH:mm:ss} [{e.Kind}] {e.Message}");
        }
        return sb.ToString();
    }
}
