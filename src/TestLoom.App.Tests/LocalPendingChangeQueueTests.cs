using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Coda locale persistente (filesystem reale): durabilita', crash a meta' scrittura, quarantena, idempotenza.</summary>
[Collection("LocalPendingChange")]
public sealed class LocalPendingChangeQueueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_PendingQ_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        LocalPendingChangeQueue.AfterTempFlushedForTests = null;
        try { Directory.Delete(_dir, true); } catch { }
    }

    internal static PendingChangeRequest Req(Guid? uid = null, string op = "Anna", long baseRev = 3, string payload = "{\"Uid\":\"x\"}", Guid? id = null) => new()
    {
        ChangeId = id ?? Guid.NewGuid(), EntityUid = uid ?? Guid.NewGuid(), EntityId = "T-0001",
        BaseRevision = baseRev, BaseHash = "HASH", CandidateJson = payload, BaseJson = "{}", OperatorName = op, DeviceId = "pc-a"
    };

    [Fact]
    public void Enqueue_WritesDurableFileWithValidChecksum_AndSnapshotShowsIt()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var r = q.Enqueue(Req());

        Assert.True(File.Exists(r.FilePath));
        var file = JsonSerializer.Deserialize<PendingChangeFile>(File.ReadAllBytes(r.FilePath), JsonIo.Options)!;
        Assert.Equal(file.ComputeChecksum(), file.Sha256);
        Assert.Equal(64, file.Sha256.Length);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Equal(1, q.PendingCount);
        var info = Assert.Single(q.Snapshot());
        Assert.Equal(PendingChangeState.Pending, info.State);
        Assert.Equal("Anna", info.OperatorName);
        Assert.Equal("pc-a", info.DeviceId);
        Assert.Equal(3, info.BaseRevision);
    }

    [Fact]
    public void Enqueue_SameChangeIdTwice_IsIdempotent()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var req = Req();
        var a = q.Enqueue(req);
        var b = q.Enqueue(req);
        Assert.False(a.GiaPresente);
        Assert.True(b.GiaPresente);
        Assert.Equal(a.ChangeId, b.ChangeId);
        Assert.Single(q.Snapshot());
        Assert.Single(Directory.GetFiles(_dir, "*.change.json"));
    }

    [Fact]
    public void CrashBetweenFlushAndRename_LeavesTmp_PreviousChangesSurvive_TmpIsQuarantinedOnReopen()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var ok = q.Enqueue(Req());
        LocalPendingChangeQueue.AfterTempFlushedForTests = tmp => { if (tmp.StartsWith(_dir)) throw new LocalPendingChangeQueue.SimulatedCrashException(); };

        Assert.Throws<LocalPendingChangeQueue.SimulatedCrashException>(() => q.Enqueue(Req()));
        Assert.Single(Directory.GetFiles(_dir, "*.tmp"));      // il processo "muore": il temp resta
        LocalPendingChangeQueue.AfterTempFlushedForTests = null;
        // Contratto aggiornato (punto 15): un .tmp recente (<10 min) puo' essere la scrittura in corso di un'altra istanza dello
        // stesso PC e non si tocca. Qui il temp e' di un processo morto da tempo: lo si invecchia oltre il periodo di tolleranza.
        foreach (var t in Directory.GetFiles(_dir, "*.tmp")) File.SetLastWriteTimeUtc(t, DateTime.UtcNow.AddMinutes(-30));

        var reopened = new LocalPendingChangeQueue(_dir);
        Assert.Equal(1, reopened.PendingCount);                 // la scrittura mai completata non e' mai stata "salvata"
        Assert.Equal(ok.ChangeId, Assert.Single(reopened.Snapshot()).ChangeId);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Single(Directory.GetFiles(reopened.QuarantineDirectory));   // conservato, non cancellato
    }

    [Fact]
    public void Punto15_TmpRecente_DiUnAltraIstanzaDelloStessoPc_NonSiTocca()
    {
        var q = new LocalPendingChangeQueue(_dir);
        q.Enqueue(Req());
        var recente = Path.Combine(_dir, "000000000099-" + Guid.NewGuid().ToString("N") + ".change.json." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(recente, "{parziale");

        var seconda = new LocalPendingChangeQueue(_dir);   // seconda istanza dello stesso PC che si apre mentre la prima scrive

        Assert.True(File.Exists(recente), "un .tmp recente non va messo in quarantena");
        Assert.False(Directory.Exists(seconda.QuarantineDirectory) && Directory.GetFiles(seconda.QuarantineDirectory).Length > 0);
    }

    [Fact]
    public void Punto15_TmpVecchioMaConHandleAperto_NonSiTocca()
    {
        new LocalPendingChangeQueue(_dir);
        var tmp = Path.Combine(_dir, "000000000099-" + Guid.NewGuid().ToString("N") + ".change.json." + Guid.NewGuid().ToString("N") + ".tmp");
        using (var aperto = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            aperto.WriteByte(1); aperto.Flush();
            File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow.AddHours(-2));   // data vecchia, ma qualcuno sta ancora scrivendo
            var seconda = new LocalPendingChangeQueue(_dir);
            Assert.True(File.Exists(tmp));
            Assert.False(Directory.Exists(seconda.QuarantineDirectory) && Directory.GetFiles(seconda.QuarantineDirectory).Length > 0);
        }
    }

    [Fact]
    public void Punto15_IOExceptionTransitoriaInRecover_NonMandaInQuarantenaUnFileValido()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var id = q.Enqueue(Req()).ChangeId;
        var path = Directory.GetFiles(_dir, "*.change.json").Single();

        // Un antivirus/indicizzatore tiene il file aperto in esclusiva per un attimo mentre l'app si apre.
        var blocco = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var rilascio = Task.Run(async () => { await Task.Delay(150); blocco.Dispose(); });
        var riaperta = new LocalPendingChangeQueue(_dir);
        rilascio.Wait();

        Assert.Equal(id, Assert.Single(riaperta.Snapshot()).ChangeId);   // prima del fix: in quarantena alla prima IOException
        Assert.True(File.Exists(path));
        Assert.False(Directory.Exists(riaperta.QuarantineDirectory) && Directory.GetFiles(riaperta.QuarantineDirectory).Length > 0);
    }

    [Fact]
    public void Punto15_IOExceptionPersistente_NonQuarantena_ESiRecuperaQuandoIlFileTornaLeggibile()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var id = q.Enqueue(Req()).ChangeId;
        var path = Directory.GetFiles(_dir, "*.change.json").Single();

        LocalPendingChangeQueue riaperta;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            riaperta = new LocalPendingChangeQueue(_dir);   // i 3 ritentativi falliscono: il file e' ancora bloccato

        Assert.True(File.Exists(path), "non si quarantena un file solo perche' non e' leggibile ora");
        Assert.Empty(riaperta.Snapshot());
        Assert.Equal(1, riaperta.RetryUnreadable());        // il replay successivo lo ritrova
        Assert.Equal(id, Assert.Single(riaperta.Snapshot()).ChangeId);
        Assert.True(riaperta.Enqueue(Req()).Sequence > 1);  // la sequenza non riusa il numero del file non ancora letto
    }

    [Fact]
    public void Punto15_FileDavveroCorrotto_VieneComunqueMessoInQuarantena()
    {
        var q = new LocalPendingChangeQueue(_dir);
        q.Enqueue(Req());
        var path = Directory.GetFiles(_dir, "*.change.json").Single();
        File.WriteAllText(path, "{\"troncato\":");

        var riaperta = new LocalPendingChangeQueue(_dir);

        Assert.Empty(riaperta.Snapshot());
        Assert.Single(Directory.GetFiles(riaperta.QuarantineDirectory));
    }

    [Fact]
    public void ReopenAfterRestart_KeepsPendingAndStates_ReplayingGoesBackToPending()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var a = q.Enqueue(Req());
        var b = q.Enqueue(Req());
        q.Transition(a.ChangeId, PendingChangeState.Replaying, "", countAttempt: true);
        q.Transition(b.ChangeId, PendingChangeState.Conflict, "campi sovrapposti");

        var reopened = new LocalPendingChangeQueue(_dir);   // "riavvio dell'app"
        var snap = reopened.Snapshot();
        Assert.Equal(PendingChangeState.Pending, snap[0].State);
        Assert.Equal(0, snap[0].Attempts);   // Replaying e' solo in memoria: dopo un kill riparte da Pending
        Assert.Equal(PendingChangeState.Conflict, snap[1].State);
        Assert.Equal("campi sovrapposti", snap[1].Reason);
        Assert.Equal(1, reopened.PendingCount);
        Assert.Equal(1, reopened.AttentionCount);
        // la sequenza prosegue senza riusare numeri
        Assert.True(reopened.Enqueue(Req()).Sequence > snap[1].Sequence);
    }

    [Theory]
    [InlineData("flip")]
    [InlineData("truncate")]
    [InlineData("garbage")]
    public void CorruptedChangeFile_IsQuarantinedNotDeleted_OthersUnaffected(string how)
    {
        var q = new LocalPendingChangeQueue(_dir);
        var good = q.Enqueue(Req(payload: "{\"a\":1}"));
        var bad = q.Enqueue(Req(payload: "{\"b\":2}"));
        var bytes = File.ReadAllBytes(bad.FilePath);
        switch (how)
        {
            case "flip": File.WriteAllText(bad.FilePath, System.Text.Encoding.UTF8.GetString(bytes).Replace("\"b\\u0022", "\"c\\u0022").Replace("T-0001", "T-0002")); break;
            case "truncate": File.WriteAllBytes(bad.FilePath, bytes[..(bytes.Length / 2)]); break;
            default: File.WriteAllText(bad.FilePath, "not json at all"); break;
        }

        var reopened = new LocalPendingChangeQueue(_dir);

        Assert.Equal(good.ChangeId, Assert.Single(reopened.Snapshot()).ChangeId);
        Assert.False(File.Exists(bad.FilePath));
        Assert.Single(Directory.GetFiles(reopened.QuarantineDirectory, "*.quarantined"));
    }

    [Fact]
    public void CorruptedStateFile_IsQuarantined_ChangeFallsBackToPreviousState()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var a = q.Enqueue(Req());
        q.Transition(a.ChangeId, PendingChangeState.Conflict, "x");
        var stateFile = Directory.GetFiles(_dir, "*.state-001.json").Single();
        File.WriteAllText(stateFile, File.ReadAllText(stateFile).Replace("\"x\"", "\"y\""));   // checksum non piu' valido

        var reopened = new LocalPendingChangeQueue(_dir);

        Assert.Equal(PendingChangeState.Pending, Assert.Single(reopened.Snapshot()).State);
        Assert.Single(Directory.GetFiles(reopened.QuarantineDirectory));
    }

    [Theory]
    [InlineData(PendingChangeOperation.Delete)]
    [InlineData(PendingChangeOperation.MergeMasters)]
    [InlineData(PendingChangeOperation.RoleChange)]
    [InlineData(PendingChangeOperation.Import)]
    public void HighRiskOperations_AreRefused_WithClearMessage_NothingWritten(PendingChangeOperation op)
    {
        var q = new LocalPendingChangeQueue(_dir);
        var req = new PendingChangeRequest
        {
            Operation = op, EntityUid = Guid.NewGuid(), CandidateJson = "{}", OperatorName = "Anna"
        };
        var ex = Assert.Throws<PendingChangeNotQueueableException>(() => q.Enqueue(req));
        Assert.Contains(op.ToString(), ex.Message);
        Assert.Empty(q.Snapshot());
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void UnsupportedEntityType_IsRefused()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var req = new PendingChangeRequest { EntityType = PendingChangeEntityType.NonConformita, EntityUid = Guid.NewGuid(), CandidateJson = "{}", OperatorName = "Anna" };
        Assert.Throws<PendingChangeNotQueueableException>(() => q.Enqueue(req));
    }

    [Fact]
    public void Transitions_AreValidated_AppliedAndRejectedAreTerminal()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var a = q.Enqueue(Req());
        q.Transition(a.ChangeId, PendingChangeState.Replaying, "");
        q.Transition(a.ChangeId, PendingChangeState.Applied, "ok");
        Assert.False(q.Transition(a.ChangeId, PendingChangeState.Applied, "ok"));   // idempotente
        Assert.Throws<InvalidOperationException>(() => q.Transition(a.ChangeId, PendingChangeState.Pending, "no"));
        var b = q.Enqueue(Req());
        q.Transition(b.ChangeId, PendingChangeState.Rejected, "disattivato");
        Assert.Throws<InvalidOperationException>(() => q.Transition(b.ChangeId, PendingChangeState.Applied, "no"));
        Assert.Equal(0, q.PendingCount);
        Assert.Equal(1, q.AttentionCount);
    }

    [Fact]
    public void ArchiveApplied_MovesFilesWithoutDeleting()
    {
        var now = DateTime.UtcNow;
        var q = new LocalPendingChangeQueue(_dir, () => now);
        var a = q.Enqueue(Req());
        q.Transition(a.ChangeId, PendingChangeState.Replaying, "");
        q.Transition(a.ChangeId, PendingChangeState.Applied, "ok");
        now = now.AddDays(40);
        Assert.Equal(1, q.ArchiveApplied(TimeSpan.FromDays(30)));
        Assert.Empty(q.Snapshot());
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_dir, LocalPendingChangeQueue.ArchiveFolderName)));
    }
}
