using System.Diagnostics;
using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;
using Xunit.Abstractions;

namespace TestLoom.App.Tests;

/// <summary>
/// Stress di lunga durata: >= 10.000 operazioni simulate di persistenza/riconciliazione (salvataggi via WorkflowTransactionService, repository Test reali,
/// interruzioni casuali a seed fisso, riordino del simulatore OneDrive, passaggi di recovery) con verifica di integrita' continua e finale.
/// SIMULAZIONE su disco locale, NON OneDrive reale. Scrive il riepilogo JSON in chaos_results/stress_&lt;seed&gt;.json.
/// Le operazioni che innescano i difetti noti (vedi Chaos05c/24b/15/31/30) NON sono nel mix, altrimenti il test non potrebbe misurare altro: sono dichiarate nel JSON.
/// </summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class ChaosStressTests(ITestOutputHelper output)
{
    private const string ResultsDir = @"C:\Users\tester\Desktop\TestLoom\incident\02_FORENSIC_ANALYSIS\chaos_results";

    [Theory]
    [InlineData(20261211)]
    public void ChaosStress_10000Operations(int seed) => ChaosRun.Execute(output, "ChaosStress_10000Operations", seed, env =>
    {
        var TotalOps = int.TryParse(Environment.GetEnvironmentVariable("CHAOS_STRESS_OPS"), out var o) && o > 0 ? o : 10_000;
        long msVerify = 0, msConv = 0; var swX = new Stopwatch();
        var sw = Stopwatch.StartNew();
        var rng = new Random(seed);
        var rootB = Path.Combine(env.Root + "_pcs", "PCB");
        var sim = new OneDriveFolderSyncSimulator(env.Root, rootB, seed) { OrdineArbitrario = true };
        var peer = new ChaosEnv(seed, env.Pairs, rootB, seedData: false);
        env.Rebind();
        sim.PropagaFinoAConvergenza();

        var repoA = new TestCaseRepository(env.Paths, new LocalTestIndexStore(env.Root, Path.Combine(env.Root + "_local", "a")), "stress-a");
        var repoTests = Enumerable.Range(0, 3).Select(i => new TestCase { Uid = Guid.NewGuid(), Id = $"TC-STRESS-{i}", Componente = "ECM", Veicoli = ["Dalia"], Veicolo = "Dalia", ModificatoDa = "stress" }).ToList();
        foreach (var t in repoTests) repoA.Save(t, isNew: true);
        var repoRev = repoTests.ToDictionary(t => t.Id, t => t.RevisioneDati);

        int saves = 0, savesRejected = 0, faults = 0, crashes = 0, recoveries = 0, repoSaves = 0, repoConflicts = 0, propagations = 0, probes = 0, convergenceChecks = 0, quarantined = 0;
        var violations = new List<string>();
        string[] crashPhases = ["afterMarker", "afterCapture1", "afterWrite1", "afterCapture2", "afterWrite2", "beforeReceipt", "afterReceipt"];
        string[] foreignSafe = ["afterMarker", "afterCapture1", "afterWrite2", "beforeReceipt", "afterReceipt"];

        void Verify(string where, bool markers = true)
        {
            swX.Restart();
            try { env.AssertIntegrity(where, markersMustBeClear: markers); msVerify += swX.ElapsedMilliseconds; }
            catch (Exception ex) { violations.Add($"[{where}] {ex.Message}"); throw; }
        }

        var done = 0;
        for (var op = 0; op < TotalOps; op++)
        {
            var roll = rng.Next(100);
            var k = rng.Next(env.Pairs);
            if (roll < 42)                                   // salvataggio normale
            {
                var r = env.PairSave(k, $"op{op}", env.ReadTc(k)!.RevisioneDati);
                if (r.Committed) saves++; else { savesRejected++; Assert.Fail($"salvataggio normale rifiutato all'op {op}: {r.Error}"); }
            }
            else if (roll < 50)                              // errore iniettato durante il salvataggio (rollback atteso)
            {
                faults++;
                var kind = rng.Next(4);
                var phases = new[] { "afterMarker", "afterCapture1", "afterWrite1", "afterCapture2", "afterWrite2", "beforeReceipt" };
                var at = phases[rng.Next(phases.Length)];
                ChaosSaveResult r;
                switch (kind)
                {
                    case 0: r = env.PairSave(k, $"fault{op}", null, f => { if (f == at) throw new IOException("guasto iniettato"); }); break;
                    case 1:
                        using (ChaosFault.ReadOnly(env.NcPath(k))) r = env.PairSave(k, $"ro{op}", null);
                        break;
                    case 2:
                        using (ChaosFault.Lock(env.TcPath(k))) r = env.PairSave(k, $"lock{op}", null);
                        break;
                    default:
                        r = env.PairSave(k, $"stale{op}", env.ReadTc(k)!.RevisioneDati - 1);   // revisione obsoleta
                        break;
                }
                Assert.False(r.Committed, $"op {op}: un salvataggio con guasto iniettato ({kind}) non doveva essere committato");
                if (Directory.Exists(env.LocalTxDir) && Directory.GetDirectories(env.LocalTxDir, "tx-*").Length > 0)
                {   // rollback non concluso (es. file read-only): il proprietario riprova dopo la scadenza del lease
                    env.AdvanceMinutes(4);
                    WorkflowTransactionService.RecoverPending(env.Paths);
                    recoveries++;
                }
            }
            else if (roll < 55)                              // crash a una fase + recovery
            {
                crashes++;
                var phase = crashPhases[rng.Next(crashPhases.Length)];
                var id = ChaosCrashTests.Fabricate(env, phase, k);
                if (id != Guid.Empty && rng.Next(100) < 30 && foreignSafe.Contains(phase))
                {
                    env.MakeOwnerForeign(id, 30);
                    env.DriveGuardUntilClear();
                    if (env.ReadTc(k)!.RevisioneDati == env.ReadNc(k)!.RevisioneDati && env.ReadTc(k)!.RevisioneDati > env.Successes[k] + 1) env.AdoptPair(k);
                    quarantined++;
                }
                else
                {
                    env.AdvanceMinutes(10);
                    WorkflowTransactionService.RecoverPending(env.Paths);
                    if (phase == "afterReceipt") env.AdoptPair(k);
                }
                recoveries++;
                Verify($"dopo crash {phase} (op {op})");
            }
            else if (roll < 60)                              // repository reale (CAS) con conflitti
            {
                var t = repoTests[rng.Next(repoTests.Count)];
                var stale = rng.Next(4) == 0;
                var expected = stale ? repoRev[t.Id] - 1 : repoRev[t.Id];
                t.Descrizione = $"r{op}";
                try { repoA.Save(t, isNew: false, revisioneAttesa: expected); repoRev[t.Id] = t.RevisioneDati; repoSaves++; Assert.False(stale, "una revisione obsoleta e' stata accettata"); }
                catch (ConflittoRevisioneException) { repoConflicts++; Assert.True(stale, "conflitto inatteso su revisione corrente"); t.RevisioneDati = repoRev[t.Id]; }
            }
            else if (roll < 80)                              // propagazione OneDrive riordinata
            {
                propagations++;
                sim.Propaga(ritardoTickPerNuoviCambiamenti: rng.Next(0, 4), scritturaAMetaBytesPerNuoviCambiamenti: rng.Next(5) == 0 ? rng.Next(5, 80) : null);
                if (rng.Next(3) == 0) sim.CompletaScrittureAMeta();
            }
            else                                             // passaggio di guard/recovery periodico
            {
                probes++;
                env.AdvanceMinutes(rng.Next(1, 30));
                WorkflowTransactionService.RecoverPending(env.Paths);
                SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(env.Paths, "stress");
            }
            done++;

            if (env.Pairs > 0 && (op + 1) % 500 == 0)
            {
                Verify($"periodico op {op + 1}");
                swX.Restart();
                sim.PropagaFinoAConvergenza(200);
                sim.CompletaScrittureAMeta();
                sim.PropagaFinoAConvergenza(200);
                msConv += swX.ElapsedMilliseconds;
                output.WriteLine($"op {op + 1}: {sw.Elapsed.TotalSeconds:F0}s verifyMs={msVerify} convMs={msConv} saves={saves} crashes={crashes} faults={faults}");
                for (var p = 0; p < env.Pairs; p++)
                {
                    Assert.Equal(File.ReadAllBytes(env.TcPath(p)), File.ReadAllBytes(peer.TcPath(p)));
                    Assert.Equal(File.ReadAllBytes(env.NcPath(p)), File.ReadAllBytes(peer.NcPath(p)));
                }
                convergenceChecks++;
                var qdir = Path.Combine(env.Root, "_ditm", "quarantine", "transactions");
                if (Directory.Exists(qdir) && Directory.GetFiles(qdir).Length > 150)
                {
                    foreach (var f in Directory.GetFiles(qdir)) File.Delete(f);   // evidenza gia' contata; evita crescita del test
                    sim.PropagaFinoAConvergenza(200);
                }
                env.AdvanceMinutes(1);
            }
        }

        // verifica finale: convergenza, parsing di ogni JSON, oracolo, operatori, nessun marker
        sim.PropagaFinoAConvergenza(300);
        sim.CompletaScrittureAMeta();
        sim.PropagaFinoAConvergenza(300);
        env.AdvanceMinutes(200);
        WorkflowTransactionService.RecoverPending(env.Paths);
        SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(env.Paths, "finale");
        Verify("finale");
        for (var p = 0; p < env.Pairs; p++) Assert.Equal(File.ReadAllBytes(env.TcPath(p)), File.ReadAllBytes(peer.TcPath(p)));
        foreach (var t in repoTests) Assert.Equal(repoRev[t.Id], JsonIo.TryRead<TestCase>(repoA.FilePathOf(t), out _)!.RevisioneDati);
        peer.AdoptDiskAsCommitted();
        peer.AssertIntegrity("lato B finale");
        peer.Dispose();
        sw.Stop();

        var summary = new
        {
            kind = "SIMULATION on local disk (NOT real OneDrive)",
            seed,
            operations = done,
            workflowSavesCommitted = saves,
            workflowSavesRejectedUnexpectedly = savesRejected,
            injectedFaults = faults + crashes,
            injectedWriteFaults = faults,
            injectedCrashesByPhase = crashes,
            recoveries,
            ownerIndependentRecoveries = quarantined,
            repositorySaves = repoSaves,
            repositoryStaleRevisionRejections = repoConflicts,
            simulatorPropagations = propagations,
            guardProbes = probes,
            convergenceChecks,
            violations = violations.Count,
            violationDetails = violations.Take(20),
            durationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
            excludedKnownDefects = new[] { "Chaos05c torn pair after owner loss", "Chaos24b owner blocked after other PC edit", "RollbackTrackedEntry not resumable (duringRollback)", "Chaos15 corrupt ledger", "Chaos31 root renamed mid-save", "Chaos30 clock skew", "ChaosDefect01 in-process threads" },
            utc = DateTime.UtcNow
        };
        Directory.CreateDirectory(ResultsDir);
        File.WriteAllText(Path.Combine(ResultsDir, $"stress_{seed}.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        output.WriteLine(JsonSerializer.Serialize(summary));
        Assert.True(done >= 10_000);
        Assert.Empty(violations);
        Assert.True(sw.Elapsed < TimeSpan.FromMinutes(10), "lo stress deve completare in meno di 10 minuti");
    });
}
