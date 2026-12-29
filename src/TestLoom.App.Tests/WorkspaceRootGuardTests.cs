using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// D7: la radice condivisa rinominata/spostata/sostituita a meta' salvataggio non deve mai essere ricreata in silenzio ne' ricevere un commit.
/// </summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class WorkspaceRootGuardTests
{
    [Fact]
    public void WriteUnderAnEstablishedRoot_ThatVanished_FailsWithoutRecreatingIt()
    {
        using var env = new ChaosEnv(11, 1);
        var away = env.Root + "_away";
        Directory.Move(env.Root, away);
        try
        {
            var tc = new TestCase { Uid = Guid.NewGuid(), Id = "T-NEW", Componente = "ECM", Descrizione = "x" };
            var ex = Assert.Throws<WorkspaceRootChangedException>(() => JsonIo.WriteAtomic(env.Paths.TestCaseFile("ECM", "T-NEW"), tc));
            Assert.IsAssignableFrom<IOException>(ex);                  // i flussi esistenti (bozza, coda locale) lo trattano come errore di I/O
            Assert.False(Directory.Exists(env.Root), "la radice non va mai ricreata implicitamente");
        }
        finally { Directory.Move(away, env.Root); }
    }

    [Fact]
    public void WriteUnderAnUnknownRoot_StillCreatesFolders()
    {
        var root = Path.Combine(Path.GetTempPath(), "TestLoom_NoGuard_" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(root, "a", "b.json");
            JsonIo.WriteAtomic(path, new { X = 1 });
            Assert.True(File.Exists(path));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void CommitOnAReplacedRoot_IsRefused_NoReceiptOnThePhantom_AndRecoveryRestoresAfterTheRootReturns()
    {
        using var env = new ChaosEnv(12, 1);
        Assert.NotNull(WorkspaceIdentityService.EnsureOrReadSharedId(env.Paths, allowWrite: true));   // id del workspace: identita' stabile
        var away = env.Root + "_away";
        var r = env.PairSave(0, "radice sostituita", 1, f =>
        {
            if (f != "afterWrite2") return;
            Directory.Move(env.Root, away);                              // OneDrive rinomina la cartella...
            Directory.CreateDirectory(Path.Combine(env.Root, "testcases"));   // ...e qualcosa ne crea una nuova allo stesso percorso
        });
        output();
        Assert.False(r.Committed, "il commit non deve riuscire su una radice diversa");
        Assert.False(Directory.Exists(Path.Combine(env.Root, "_ditm", "transactions", "committed")), "nessuna ricevuta sulla radice fantasma");

        Directory.Delete(env.Root, recursive: true);                    // la radice fantasma sparisce, torna l'originale
        Directory.Move(away, env.Root);
        env.AdvanceMinutes(10);
        WorkflowTransactionService.RecoverPending(env.Paths);
        env.AssertIntegrity("radice sostituita");
        Assert.True(env.PairSave(0, "dopo", 1).Committed);

        static void output() { }
    }

    [Fact]
    public void RootRenamedBetweenTwoWrites_SecondWriteFailsBeforeTouchingAnything()
    {
        using var env = new ChaosEnv(13, 1);
        var away = env.Root + "_away";
        var r = env.PairSave(0, "rename", 1, f => { if (f == "afterWrite1") Directory.Move(env.Root, away); });
        Assert.False(r.Committed);
        Assert.Contains("WorkspaceRootChangedException", r.Error);
        Assert.False(Directory.Exists(env.Root));
        Directory.Move(away, env.Root);
        env.AdvanceMinutes(10);
        WorkflowTransactionService.RecoverPending(env.Paths);
        env.AssertIntegrity("rename tra due scritture");
    }

    [Fact]
    public void TestCaseCommitLock_OnVanishedRoot_ThrowsImmediatelyWithoutRecreatingRoot()
    {
        using var env = new ChaosEnv(14, 1);
        var away = env.Root + "_away";
        Directory.Move(env.Root, away);
        try
        {
            var target = env.Paths.TestCaseFile("ECM", "T-LOCK-GONE");
            Assert.Throws<WorkspaceRootChangedException>(() => TestCaseCommitLock.AcquireAll("T-LOCK-GONE", new[] { target }));
            Assert.False(Directory.Exists(env.Root));
        }
        finally { Directory.Move(away, env.Root); }
    }

    [Fact]
    public void TestCaseRepositorySave_OnVanishedRoot_ThrowsWorkspaceRootChangedNotConflict()
    {
        using var env = new ChaosEnv(15, 1);
        var repo = new TestCaseRepository(env.Paths);
        var away = env.Root + "_away";
        Directory.Move(env.Root, away);
        try
        {
            var tc = new TestCase { Uid = Guid.NewGuid(), Id = "T-ROOT-GONE", Componente = "ECM", Descrizione = "x" };
            var ex = Record.Exception(() => repo.Save(tc, isNew: true));
            Assert.NotNull(ex);
            Assert.True(ex is WorkspaceRootChangedException or IOException, $"Eccezione inattesa: {ex.GetType().FullName}");
            Assert.IsNotType<ConflittoRevisioneException>(ex);
            Assert.False(Directory.Exists(env.Root));
        }
        finally { Directory.Move(away, env.Root); }
    }

    [Fact]
    public void SegnalazioneRepositorySave_OnVanishedRoot_ThrowsWithoutRecreatingRoot()
    {
        using var env = new ChaosEnv(16, 1);
        var repo = new SegnalazioneRepository(env.Paths);
        var away = env.Root + "_away";
        Directory.Move(env.Root, away);
        try
        {
            var seg = new SegnalazioneDaClassificare { Uid = Guid.NewGuid(), MotivazioneEsclusione = "x" };
            var ex = Record.Exception(() => repo.Save(seg));
            Assert.NotNull(ex);
            Assert.True(ex is WorkspaceRootChangedException or IOException, $"Eccezione inattesa: {ex.GetType().FullName}");
            Assert.False(Directory.Exists(env.Root));
        }
        finally { Directory.Move(away, env.Root); }
    }

    [Fact]
    public void IsConflittoScritturaConcorrente_DistingueErroriInfrastrutturaDaConflitto()
    {
        using var env = new ChaosEnv(17, 1);
        var rootPresente = env.Root;
        var rootAssente = env.Root + "_assente";
        var discoPieno = new IOException("disk full") { HResult = unchecked((int)0x80070070) };
        var sharingViolation = new IOException("sharing violation") { HResult = unchecked((int)0x80070020) };

        Assert.False(TestCaseRepository.IsConflittoScritturaConcorrente(new WorkspaceRootChangedException("radice"), rootPresente));
        Assert.False(TestCaseRepository.IsConflittoScritturaConcorrente(new DirectoryNotFoundException("dir"), rootPresente));
        Assert.False(TestCaseRepository.IsConflittoScritturaConcorrente(new DriveNotFoundException("drive"), rootPresente));
        Assert.False(TestCaseRepository.IsConflittoScritturaConcorrente(new PathTooLongException("path"), rootPresente));
        Assert.False(TestCaseRepository.IsConflittoScritturaConcorrente(new NegazioneFileCondivisoException("neg", new UnauthorizedAccessException("denied")), rootPresente));
        Assert.False(TestCaseRepository.IsConflittoScritturaConcorrente(discoPieno, rootPresente));
        Assert.False(TestCaseRepository.IsConflittoScritturaConcorrente(sharingViolation, rootAssente));
        Assert.True(TestCaseRepository.IsConflittoScritturaConcorrente(sharingViolation, rootPresente));
    }
}

/// <summary>Revisione avversariale, punti 12 e 13: la guardia non deve annullare salvataggi su falsi positivi di OneDrive/SMB.</summary>
[Collection("SharedGuardStatics")]
public sealed class WorkspaceRootGuardIdentityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TestLoom_RootGuard_" + Guid.NewGuid().ToString("N"));

    public WorkspaceRootGuardIdentityTests() => Directory.CreateDirectory(_root);

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private void ConIdentita() => Assert.NotNull(WorkspaceIdentityService.EnsureOrReadSharedId(new DataPaths(_root), allowWrite: true));

    [Fact]
    public void Punto12_DataDiCreazioneCambiata_ConIdPresente_NonAnnullaIlSalvataggio()
    {
        ConIdentita();
        var identita = WorkspaceRootGuard.Capture(_root);
        Assert.NotNull(identita.WorkspaceId);

        // OneDrive/SMB ricalcolano i metadati della cartella: la data di creazione cambia ma l'id del workspace e' lo stesso.
        Directory.SetCreationTimeUtc(_root, identita.CreationUtc.AddHours(-3));

        WorkspaceRootGuard.Verify(identita, completo: false);   // prima del fix: WorkspaceRootChangedException
        WorkspaceRootGuard.Verify(identita, completo: true);
    }

    [Fact]
    public void Punto12_SenzaId_LaDataDiCreazioneResta_ILFallback_ConTolleranza()
    {
        var identita = WorkspaceRootGuard.Capture(_root);
        Assert.Null(identita.WorkspaceId);

        Directory.SetCreationTimeUtc(_root, identita.CreationUtc.AddMilliseconds(800));      // dentro la tolleranza
        WorkspaceRootGuard.Verify(identita, completo: false);

        Directory.SetCreationTimeUtc(_root, identita.CreationUtc.AddHours(-1));              // cartella davvero diversa
        Assert.Throws<WorkspaceRootChangedException>(() => WorkspaceRootGuard.Verify(identita, completo: false));
    }

    [Fact]
    public void Punto13_SharingViolationTransitoriaSulFileId_NonEIdentitaCambiata()
    {
        ConIdentita();
        var identita = WorkspaceRootGuard.Capture(_root);
        var file = WorkspaceIdentityService.SharedIdFile(new DataPaths(_root));

        // Il client di sync (o un antivirus) tiene il file in esclusiva per un attimo: prima del fix la lettura dava null -> "identita' cambiata".
        var blocco = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        var rilascio = Task.Run(async () => { await Task.Delay(60); blocco.Dispose(); });
        WorkspaceRootGuard.Verify(identita, completo: true);
        rilascio.Wait();
    }

    [Fact]
    public void Punto13_ErroreDiIoPersistente_EInconcludente_NonFallisce()
    {
        ConIdentita();
        var identita = WorkspaceRootGuard.Capture(_root);
        var file = WorkspaceIdentityService.SharedIdFile(new DataPaths(_root));

        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            WorkspaceRootGuard.Verify(identita, completo: true);     // lettura inconcludente: il salvataggio non si annulla
    }

    [Fact]
    public void Punto13_IdDiversoOIdSparito_FallisceComunque()
    {
        ConIdentita();
        var identita = WorkspaceRootGuard.Capture(_root);
        var file = WorkspaceIdentityService.SharedIdFile(new DataPaths(_root));
        var originale = File.ReadAllText(file);

        File.Delete(file);                                           // radice sostituita da una priva di identita'
        Assert.Throws<WorkspaceRootChangedException>(() => WorkspaceRootGuard.Verify(identita, completo: true));

        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { WorkspaceId = Guid.NewGuid() }));   // altro workspace
        Assert.Throws<WorkspaceRootChangedException>(() => WorkspaceRootGuard.Verify(identita, completo: true));

        File.WriteAllText(file, originale);
        WorkspaceRootGuard.Verify(identita, completo: true);
    }
}
