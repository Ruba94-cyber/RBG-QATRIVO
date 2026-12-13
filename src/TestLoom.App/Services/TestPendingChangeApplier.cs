using System.Text.Json;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Replay di una modifica accodata di un Test. Rivalida la base (revisione + hash) sul file condiviso corrente:
/// base invariata -> Save normale (con revisione attesa); base cambiata -> merge a tre vie (TestCaseThreeWayMerge) applicato
/// SOLO se non ci sono campi in conflitto; altrimenti Conflict. Mai last-writer-wins.
/// </summary>
public sealed class TestPendingChangeApplier : IPendingChangeApplier
{
    private readonly TestCaseRepository _repository;

    public TestPendingChangeApplier(TestCaseRepository repository) => _repository = repository;

    public PendingChangeEntityType EntityType => PendingChangeEntityType.Test;

    /// <summary>Solo errori del payload (JSON non deserializzabile, UID incoerente): sono gli unici errori terminali (Rejected).</summary>
    public string? ValidatePayload(PendingChangeEntry entry)
    {
        var change = entry.Change;
        try
        {
            var candidate = JsonSerializer.Deserialize<TestCase>(change.CandidateJson, JsonIo.Options);
            if (candidate == null) return "Payload Test vuoto.";
            if (candidate.Uid != change.EntityUid) return "UID del payload diverso da quello della modifica.";
            if (!string.IsNullOrWhiteSpace(change.BaseJson)) JsonSerializer.Deserialize<TestCase>(change.BaseJson, JsonIo.Options);
            return null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException) { return ex.Message; }
    }

    public PendingApplyResult Apply(PendingChangeEntry entry)
    {
        var change = entry.Change;
        var candidate = JsonSerializer.Deserialize<TestCase>(change.CandidateJson, JsonIo.Options)
            ?? throw new JsonException("Payload Test vuoto.");
        if (candidate.Uid != change.EntityUid) throw new InvalidDataException("UID del payload diverso da quello della modifica.");
        var baseVersion = string.IsNullOrWhiteSpace(change.BaseJson) ? null : JsonSerializer.Deserialize<TestCase>(change.BaseJson, JsonIo.Options);
        var loc = LocalizationService.Instance;

        var current = LoadCurrent(candidate);
        if (current == null)
            return new(PendingApplyOutcome.Conflict, string.Format(loc.Traduci("PendingTestEliminatoFmt"), change.EntityId));

        var currentHash = TestCaseFingerprint.Compute(current);

        // Idempotenza: se il Test condiviso contiene gia' tutte le modifiche (replay interrotto dopo il Save, o stesso
        // contenuto scritto da un altro PC) non si riscrive nulla.
        baseVersion ??= TryLocalBase(change);
        if (ContieneGiaLeModifiche(baseVersion, current, candidate))
            return new(PendingApplyOutcome.AlreadyApplied, "Il Test condiviso contiene gia' le modifiche: nessuna scrittura.");

        if (current.RevisioneDati == change.BaseRevision && currentHash.Equals(change.BaseHash, StringComparison.OrdinalIgnoreCase))
        {
            TestCaseFingerprint.SetStored(candidate, change.BaseHash);
            try
            {
                _repository.Save(candidate, isNew: false, revisioneAttesa: change.BaseRevision);
                return new(PendingApplyOutcome.Applied, $"Applicata sulla revisione base {change.BaseRevision}.");
            }
            catch (ConflittoRevisioneException)
            {
                // Un altro PC ha scritto tra la rilettura e il commit: si rivaluta con il merge.
                current = LoadCurrent(candidate);
                if (current == null) return new(PendingApplyOutcome.Conflict, string.Format(loc.Traduci("PendingTestEliminatoFmt"), change.EntityId));
            }
        }

        if (baseVersion == null)
            return new(PendingApplyOutcome.Conflict, string.Format(loc.Traduci("PendingBaseNonDisponibileFmt"), change.EntityId));

        var merge = TestCaseThreeWayMerge.Prepara(baseVersion, candidate, current, unisciRevisioni: true);
        if (merge.Conflitti.Count > 0)
            return new(PendingApplyOutcome.Conflict, string.Format(loc.Traduci("PendingConflittoCampiFmt"),
                change.EntityId, string.Join(", ", merge.Conflitti.Select(c => c.Nome))));

        var resolved = merge.CreaVersioneRisolta(new Dictionary<string, SceltaMerge>(), change.OperatorName);
        try
        {
            _repository.Save(resolved, isNew: false, revisioneAttesa: current.RevisioneDati);
        }
        catch (ConflittoRevisioneException ex)
        {
            return new(PendingApplyOutcome.Conflict, ex.Message);
        }
        return new(PendingApplyOutcome.Applied, $"Unita automaticamente (campi non sovrapposti) sulla revisione {current.RevisioneDati}.");
    }

    private TestCase? LoadCurrent(TestCase candidate)
    {
        var known = _repository.GetByUid(candidate.Uid);
        return _repository.LoadCurrent(known ?? candidate);
    }

    private TestCase? TryLocalBase(PendingChangeFile change) =>
        _repository.TryGetLocalBase(change.EntityUid, change.BaseHash, out var b) ? b : null;

    private static readonly HashSet<string> Tecnici = new(StringComparer.Ordinal)
    {
        nameof(TestCase.SchemaVersion), nameof(TestCase.RevisioneDati), nameof(TestCase.UltimaModifica),
        nameof(TestCase.ModificatoDa), nameof(TestCase.Changelog), TestCaseFingerprint.StampKey,
        TestCaseForkResolution.StampKey, RevisioniConcorrenti.StampKey
    };

    /// <summary>Vero se OGNI campo che la modifica ha cambiato rispetto alla base ha gia' il valore proposto nel Test condiviso
    /// (replay interrotto dopo il Save, o stesso contenuto scritto altrove). Senza base: uguaglianza dei campi di contenuto.</summary>
    private static bool ContieneGiaLeModifiche(TestCase? baseVersion, TestCase current, TestCase candidate)
    {
        var jc = JsonSerializer.SerializeToNode(current, JsonIo.Options)!.AsObject();
        var jm = JsonSerializer.SerializeToNode(candidate, JsonIo.Options)!.AsObject();
        var jb = baseVersion == null ? null : JsonSerializer.SerializeToNode(baseVersion, JsonIo.Options)!.AsObject();
        foreach (var k in Tecnici) { jc.Remove(k); jm.Remove(k); jb?.Remove(k); }
        foreach (var name in jm.Select(x => x.Key).Union(jc.Select(x => x.Key)).ToList())
        {
            jm.TryGetPropertyValue(name, out var mine);
            jc.TryGetPropertyValue(name, out var cur);
            if (jb != null)
            {
                jb.TryGetPropertyValue(name, out var b);
                if (System.Text.Json.Nodes.JsonNode.DeepEquals(b, mine)) continue;   // campo non toccato dalla modifica
            }
            if (!System.Text.Json.Nodes.JsonNode.DeepEquals(cur, mine)) return false;
        }
        return true;
    }
}
