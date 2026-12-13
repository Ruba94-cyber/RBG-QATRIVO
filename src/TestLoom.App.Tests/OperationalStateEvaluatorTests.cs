using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Tabella di verita' del valutatore puro dello stato operativo (nessun I/O).</summary>
public class OperationalStateEvaluatorTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    private static OperationalInputs Sano() => new() { NowUtc = Now, LastVerifiedReadUtc = Now.AddSeconds(-10) };

    private static OperationalStateResult Ev(OperationalInputs i) => OperationalStateEvaluator.Evaluate(i);

    [Fact]
    public void Sano_SenzaOneDrive_Online_SyncNonApplicabile()
    {
        var r = Ev(Sano());
        Assert.Equal(OperationalState.Online, r.State);
        Assert.Equal(SyncEvidence.NotApplicable, r.Sync);
    }

    public static IEnumerable<object[]> Casi() => new[]
    {
        new object[] { Sano() with { Checked = false }, OperationalState.Recovering, OperationalReason.NotChecked },
        new object[] { Sano() with { Root = SharedRootCondition.NotVerifiable }, OperationalState.Critical, OperationalReason.RootNotVerifiable },
        new object[] { Sano() with { VersionIncompatible = true }, OperationalState.Critical, OperationalReason.VersionIncompatible },
        new object[] { Sano() with { LocalDiskCritical = true }, OperationalState.Critical, OperationalReason.DiskCritical },
        new object[] { Sano() with { RootDiskCritical = true }, OperationalState.Critical, OperationalReason.DiskCritical },
        new object[] { Sano() with { Root = SharedRootCondition.Unreachable }, OperationalState.OfflineWorking, OperationalReason.RootUnreachable },
        new object[] { Sano() with { Root = SharedRootCondition.Slow }, OperationalState.Recovering, OperationalReason.RootSlow },
        new object[] { Sano() with { TransactionsInRecovery = 1 }, OperationalState.Recovering, OperationalReason.TransactionRecovering },
        new object[] { Sano() with { CatalogIncomplete = true }, OperationalState.Recovering, OperationalReason.CatalogIncomplete },
        new object[] { Sano() with { JournalTailDamaged = true }, OperationalState.Recovering, OperationalReason.JournalTailDamaged },
        new object[] { Sano() with { RecentIoError = true }, OperationalState.Recovering, OperationalReason.RecentIoError },
        new object[] { Sano() with { OneDriveGateActive = true }, OperationalState.Recovering, OperationalReason.OneDriveGate },
        new object[] { Sano() with { ConflictEntities = ["TC-1"] }, OperationalState.ConflictDetected, OperationalReason.Conflicts },
        new object[] { Sano() with { PendingUploads = 3 }, OperationalState.SyncPending, OperationalReason.PendingUploads },
        new object[] { Sano() with { PendingLocalDrafts = 2 }, OperationalState.SyncPending, OperationalReason.PendingLocalDrafts },
        // Un salvataggio in corso su un altro PC (lease valido) e' normale: non cambia lo stato.
        new object[] { Sano() with { TransactionsInProgressElsewhere = 2 }, OperationalState.Online, OperationalReason.None },
    };

    [Theory]
    [MemberData(nameof(Casi))]
    public void TabellaDiVerita(OperationalInputs input, OperationalState atteso, OperationalReason motivo)
    {
        var r = Ev(input);
        Assert.Equal(atteso, r.State);
        Assert.Equal(motivo, r.Reason);
    }

    [Fact]
    public void Precedenze_CriticoBatteOfflineEConflitti_RecoveringBatteConflitti()
    {
        Assert.Equal(OperationalState.Critical, Ev(Sano() with { Root = SharedRootCondition.NotVerifiable, ConflictEntities = ["x"], PendingUploads = 9 }).State);
        Assert.Equal(OperationalState.OfflineWorking, Ev(Sano() with { Root = SharedRootCondition.Unreachable, TransactionsInRecovery = 1 }).State);
        Assert.Equal(OperationalState.Recovering, Ev(Sano() with { TransactionsInRecovery = 1, ConflictEntities = ["x"] }).State);
        Assert.Equal(OperationalState.ConflictDetected, Ev(Sano() with { ConflictEntities = ["x"], PendingUploads = 5 }).State);
    }

    [Fact]
    public void Conflitto_ElencaSoloLeEntitaInteressate()
    {
        var r = Ev(Sano() with { ConflictEntities = ["TC-1", "NC-7"] });
        Assert.Equal(["TC-1", "NC-7"], r.AffectedEntities);
        Assert.Empty(Ev(Sano() with { PendingUploads = 1 }).AffectedEntities);
    }

    [Fact]
    public void RadiceNonVerificabile_NonPermetteLavoro_OfflinePermette()
    {
        Assert.False(Ev(Sano() with { Root = SharedRootCondition.NotVerifiable }).LocalWorkAllowed);
        Assert.True(Ev(Sano() with { Root = SharedRootCondition.Unreachable }).LocalWorkAllowed);
    }

    // ---- evidenza di sincronizzazione: mai "sincronizzato" senza prove ----

    private static OperationalInputs OneDriveVerificato() => Sano() with
    {
        OneDriveManaged = true, PendingUploadsKnown = true, PendingUploads = 0, ControlFilesHydrated = true,
        LastVerifiedReadUtc = Now.AddSeconds(-20)
    };

    [Fact]
    public void OneDrive_ConTutteLeProve_Verificata() =>
        Assert.Equal(SyncEvidence.Verified, Ev(OneDriveVerificato()).Sync);

    [Fact]
    public void OneDrive_CodaNonMisurata_NonVerificata() =>
        Assert.Equal(SyncEvidence.NotVerified, Ev(OneDriveVerificato() with { PendingUploadsKnown = false }).Sync);

    [Fact]
    public void OneDrive_UploadPendenti_NonVerificata() =>
        Assert.Equal(SyncEvidence.NotVerified, Ev(OneDriveVerificato() with { PendingUploads = 1 }).Sync);

    [Fact]
    public void OneDrive_FileDiControlloNonIdratati_NonVerificata() =>
        Assert.Equal(SyncEvidence.NotVerified, Ev(OneDriveVerificato() with { ControlFilesHydrated = false }).Sync);

    [Fact]
    public void OneDrive_LetturaTroppoVecchiaOMancante_NonVerificata()
    {
        Assert.Equal(SyncEvidence.NotVerified, Ev(OneDriveVerificato() with { LastVerifiedReadUtc = Now.AddMinutes(-10) }).Sync);
        Assert.Equal(SyncEvidence.NotVerified, Ev(OneDriveVerificato() with { LastVerifiedReadUtc = null }).Sync);
    }

    [Fact]
    public void OneDrive_BozzeLocaliInAttesa_NonVerificata() =>
        Assert.Equal(SyncEvidence.NotVerified, Ev(OneDriveVerificato() with { PendingLocalDrafts = 1 }).Sync);

    [Fact]
    public void OneDrive_RadiceNonOk_NonVerificata() =>
        Assert.Equal(SyncEvidence.NotVerified, Ev(OneDriveVerificato() with { Root = SharedRootCondition.Unreachable }).Sync);
}
