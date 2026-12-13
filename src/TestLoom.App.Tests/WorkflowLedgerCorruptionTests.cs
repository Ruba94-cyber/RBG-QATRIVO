using System.Text;
using System.Text.Json;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// D6: una riga illeggibile nel commit ledger non deve bloccare per sempre un PC, ne' far credere "committed" una transazione non committata.
/// Lettura tollerante, file irregolare preservato, nuove ricevute in un file nuovo, esito Sconosciuto solo se la ricevuta e' davvero non provabile.
/// </summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class WorkflowLedgerCorruptionTests
{
    private static string Device => DeviceIdentityService.GetOrCreate();

    private static WorkflowTransactionCommitReceipt Receipt(ChaosEnv env, Guid id, DateTime completedUtc) => new()
    {
        Id = id, StartedUtc = completedUtc.AddSeconds(-1), CompletedUtc = completedUtc, DeviceId = Device, Device = "PC", Description = "t",
        Entries = [new WorkflowTransactionCommitEntry
        {
            RelativePath = WorkflowTransactionVisibilityService.NormalizeRelativePath(env.Root, env.Paths.NonConformitaFile("NC-X")),
            FinalSha256 = WorkflowTransactionVisibilityService.Hash(new byte[] { 1 })
        }]
    };

    private static string Line(WorkflowTransactionCommitReceipt r) => JsonSerializer.Serialize(r, JsonIo.CompactOptions);

    private static string WriteLedger(ChaosEnv env, params string[] lines)
    {
        var dir = env.LedgerDir(Device);
        Directory.CreateDirectory(dir);
        var cur = Path.Combine(dir, "current.ndjson");
        File.WriteAllText(cur, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        return cur;
    }

    [Fact]
    public void ValidReceiptsBeforeAndAfterACorruptLine_AreStillProvenCommitted()
    {
        using var env = new ChaosEnv(1, 1);
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        WriteLedger(env, Line(Receipt(env, a, DateTime.UtcNow.AddHours(-2))), "\u0001\u0001garbage", Line(Receipt(env, b, DateTime.UtcNow.AddHours(-1))));
        Assert.Equal(EsitoRicevutaCommit.Committed, WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, Device, a, out _));
        Assert.Equal(EsitoRicevutaCommit.Committed, WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, Device, b, out _));
    }

    [Fact]
    public void UnreadableLine_IsUnknownForAnUnprovableTransaction_ButNeverCommitted()
    {
        using var env = new ChaosEnv(2, 1);
        WriteLedger(env, Line(Receipt(env, Guid.NewGuid(), DateTime.UtcNow.AddHours(-2))), "\u0001\u0001garbage",
            Line(Receipt(env, Guid.NewGuid(), DateTime.UtcNow.AddHours(-1))));
        var x = Guid.NewGuid();

        // senza l'avvio della transazione la riga non e' escludibile: fail-closed
        var senzaAvvio = WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, Device, x, out _);
        Assert.Equal(EsitoRicevutaCommit.Sconosciuto, senzaAvvio);

        // avvio dentro la finestra della riga illeggibile (precede la ricevuta valida successiva): ancora non provabile
        Assert.Equal(EsitoRicevutaCommit.Sconosciuto,
            WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, Device, x, out _, DateTime.UtcNow.AddHours(-1.5)));

        // transazione avviata dopo la ricevuta valida che segue la riga illeggibile: la riga non puo' essere sua
        Assert.Equal(EsitoRicevutaCommit.AssenteCertificata,
            WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, Device, x, out _, DateTime.UtcNow));
    }

    [Fact]
    public void UnreadableLineNamingTheTransaction_IsNeverExcluded()
    {
        using var env = new ChaosEnv(3, 1);
        var x = Guid.NewGuid();
        WriteLedger(env, $"{{\"Id\":\"{x:N}\",\"Entries\":[{{\"RelativePath\":\"a", Line(Receipt(env, Guid.NewGuid(), DateTime.UtcNow.AddHours(-1))));
        Assert.Equal(EsitoRicevutaCommit.Sconosciuto,
            WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, Device, x, out _, DateTime.UtcNow));
    }

    [Fact]
    public void UnreadableLineNamingAnotherTransaction_DoesNotAffectThisOne()
    {
        using var env = new ChaosEnv(4, 1);
        var other = Guid.NewGuid();
        WriteLedger(env, $"{{\"Id\":\"{other:D}\",\"Entries\":[{{\"RelativePath\":\"a");
        Assert.Equal(EsitoRicevutaCommit.AssenteCertificata, WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, Device, Guid.NewGuid(), out _));
    }

    [Fact]
    public void Publish_OnCorruptLedger_IsolatesTheFileByteForByte_AndAppendsToAFreshOne()
    {
        using var env = new ChaosEnv(5, 1);
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid();
        var cur = WriteLedger(env, Line(Receipt(env, a, DateTime.UtcNow.AddHours(-2))), "\u0001\u0001garbage", Line(Receipt(env, b, DateTime.UtcNow.AddHours(-1))));
        var original = File.ReadAllBytes(cur);

        WorkflowCommitLedgerService.Publish(env.Paths, Receipt(env, c, DateTime.UtcNow));

        var dir = Path.GetDirectoryName(cur)!;
        Assert.Single(Directory.GetFiles(dir, "segment-*.ndjson").Where(f => File.ReadAllBytes(f).SequenceEqual(original)));
        Assert.Equal(1, File.ReadAllLines(cur).Count(l => l.Length > 0));          // solo la nuova ricevuta
        foreach (var id in new[] { a, b, c })
            Assert.Equal(EsitoRicevutaCommit.Committed, WorkflowCommitLedgerService.VerificaRicevuta(env.Paths, Device, id, out _));
        // ripubblicare e' idempotente
        WorkflowCommitLedgerService.Publish(env.Paths, Receipt(env, c, DateTime.UtcNow));
    }

    // ---- il proprietario ritorna con un ledger illeggibile: nessun blocco permanente, nessuna perdita ----

    [Fact]
    public void OwnerReturns_UnprovableReceipt_MixedState_RollsBackByHashProof()
    {
        using var env = new ChaosEnv(6, 1);
        // Rollback interrotto: il Test e' ancora allo stato finale, la NC (scritta dalla transazione) e' gia' tornata alla before-image.
        // Un commit richiede tutti i file allo stato finale: la transazione non e' committata, quindi il rollback e' provato dagli hash.
        ChaosCrashTests.Fabricate(env, "duringRollback");
        WriteLedger(env, "\u0001\u0001garbage");
        env.AdvanceMinutes(10);
        WorkflowTransactionService.RecoverPending(env.Paths);
        env.AssertIntegrity("stato misto con ledger illeggibile");
    }

    [Fact]
    public void OwnerReturns_UnprovableReceipt_AllFinal_IsQuarantinedLocally_NothingRestored_NotBlocked()
    {
        using var env = new ChaosEnv(7, 1);
        ChaosCrashTests.Fabricate(env, "beforeReceipt");          // tutti i file allo stato finale: potrebbe essere un commit riuscito
        var tc = File.ReadAllBytes(env.TcPath(0)); var nc = File.ReadAllBytes(env.NcPath(0));
        WriteLedger(env, "\u0001\u0001garbage");
        env.AdvanceMinutes(10);

        WorkflowTransactionService.RecoverPending(env.Paths);     // non lancia: nessun blocco permanente

        Assert.Equal(tc, File.ReadAllBytes(env.TcPath(0)));       // nessun ripristino alla cieca
        Assert.Equal(nc, File.ReadAllBytes(env.NcPath(0)));
        Assert.Empty(Directory.GetFiles(env.MarkersDir, "*.pending.json"));
        Assert.True(Directory.Exists(Path.Combine(env.LocalTxDir, "quarantine")), "before-image conservate in quarantena locale");
        WorkflowTransactionService.RecoverPending(env.Paths);     // ripetibile
        env.AdoptPair(0);
        env.AssertIntegrity("tutto allo stato finale con ledger illeggibile");
    }

    [Fact]
    public void OwnerReturns_ExcludableCorruptLine_BehavesAsCertifiedAbsent_AndRollsBack()
    {
        using var env = new ChaosEnv(8, 1);
        // riga illeggibile PRECEDENTE a una ricevuta completata da piu' di 5 minuti: la transazione, avviata dopo, non puo' essere in quella riga
        WriteLedger(env, "\u0001\u0001garbage", Line(Receipt(env, Guid.NewGuid(), DateTime.UtcNow.AddHours(-1))));
        ChaosCrashTests.Fabricate(env, "beforeReceipt");
        env.AdvanceMinutes(10);
        WorkflowTransactionService.RecoverPending(env.Paths);
        env.AssertIntegrity("riga escludibile: rollback normale");   // ripristinato alla versione committata
    }
}
