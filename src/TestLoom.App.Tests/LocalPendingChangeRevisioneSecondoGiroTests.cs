using System.Diagnostics;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Revisione di secondo giro, punti 7 e 8: RetryLater senza tetto non scrive un file di stato a ogni passaggio; i retry di lettura non tengono il lock della coda.</summary>
[Collection("LocalPendingChange")]
public sealed class LocalPendingChangeRevisioneSecondoGiroTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_PendingSG_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class ApplierRetry(Func<string> motivo) : IPendingChangeApplier
    {
        public PendingChangeEntityType EntityType => PendingChangeEntityType.Test;
        public PendingApplyResult Apply(PendingChangeEntry entry) => new(PendingApplyOutcome.RetryLater, motivo());
    }

    private static PendingChangeReplayService Replay(LocalPendingChangeQueue q, Func<string> motivo) =>
        new(q, new IPendingChangeApplier[] { new ApplierRetry(motivo) }, _ => PendingAuthorization.Ok, () => true);

    private int FileDiStato() => Directory.GetFiles(_dir, "*.state-*.json").Length;

    [Fact]
    public void P7_RetryLaterConMotivoIdentico_NonScriveUnNuovoStatoAOgniPassaggio_ESegnalaAttenzioneOltreLaSoglia()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var id = q.Enqueue(LocalPendingChangeQueueTests.Req()).ChangeId;
        using var replay = Replay(q, () => "cartella non scrivibile");

        replay.ReplayOnce();
        Assert.Equal(1, FileDiStato());                       // il primo motivo si persiste

        for (var i = 2; i < LocalPendingChangeQueue.RetryAttentionThreshold; i++) replay.ReplayOnce();
        Assert.Equal(1, FileDiStato());                       // prima del fix: un file per passaggio
        Assert.Equal(0, q.AttentionCount);
        Assert.False(q.Get(id)!.RichiedeAttenzione);

        replay.ReplayOnce();                                  // attraversa la soglia: persistito UNA volta (sopravvive al riavvio)
        Assert.Equal(2, FileDiStato());
        for (var i = 0; i < 10; i++) replay.ReplayOnce();
        Assert.Equal(2, FileDiStato());

        var entry = q.Get(id)!;
        Assert.Equal(PendingChangeState.Pending, entry.State);   // mai Rejected
        Assert.True(entry.RichiedeAttenzione);
        Assert.Equal(1, q.AttentionCount);
        Assert.True(q.Snapshot().Single().RichiedeAttenzione);

        var riaperta = new LocalPendingChangeQueue(_dir);
        Assert.Equal(PendingChangeState.Pending, riaperta.Get(id)!.State);
        Assert.True(riaperta.Get(id)!.RichiedeAttenzione);
        Assert.Equal(1, riaperta.AttentionCount);
    }

    [Fact]
    public void P7_UnMotivoDiverso_SiPersisteComeSempre()
    {
        var q = new LocalPendingChangeQueue(_dir);
        q.Enqueue(LocalPendingChangeQueueTests.Req());
        var motivo = "A";
        using var replay = Replay(q, () => motivo);

        replay.ReplayOnce(); replay.ReplayOnce(); replay.ReplayOnce();
        Assert.Equal(1, FileDiStato());
        motivo = "B";
        replay.ReplayOnce(); replay.ReplayOnce();
        Assert.Equal(2, FileDiStato());
        Assert.Equal("B", q.Snapshot().Single().Reason);
    }

    [Fact]
    public void P8_RetryUnreadable_NonTieneIlLockDellaCodaDuranteIRetryDiLettura()
    {
        var q = new LocalPendingChangeQueue(_dir);
        var id = q.Enqueue(LocalPendingChangeQueueTests.Req()).ChangeId;
        var path = Directory.GetFiles(_dir, "*.change.json").Single();

        LocalPendingChangeQueue riaperta;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            riaperta = new LocalPendingChangeQueue(_dir);     // caricamento iniziale fallito (file bloccato)
            var retry = Task.Run(() => riaperta.RetryUnreadable());   // ~850 ms di retry di lettura, file ancora bloccato
            Thread.Sleep(150);

            var sw = Stopwatch.StartNew();
            _ = riaperta.PendingCount;                         // prima del fix aspettava la fine dei retry (lock _gate tenuto)
            _ = riaperta.Snapshot();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 400, $"la coda e' rimasta bloccata {sw.ElapsedMilliseconds} ms durante i retry di lettura");
            Assert.Equal(0, retry.GetAwaiter().GetResult());   // ancora illeggibile
        }

        Assert.Equal(1, riaperta.RetryUnreadable());           // il file torna leggibile: caricato
        Assert.Equal(id, Assert.Single(riaperta.Snapshot()).ChangeId);
    }
}
