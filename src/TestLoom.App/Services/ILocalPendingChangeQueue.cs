using System.Text.Json;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Stato di una modifica accodata localmente. Pending -> Replaying -> Applied | Conflict | Rejected.</summary>
public enum PendingChangeState { Pending, Replaying, Applied, Conflict, Rejected }

public enum PendingChangeEntityType { Test, NonConformita, ChangeRequest, Segnalazione }

/// <summary>Solo <see cref="Save"/> e' accodabile. Le altre operazioni sono ad alto rischio e vengono rifiutate.</summary>
public enum PendingChangeOperation { Save, Delete, MergeMasters, RoleChange, Import }

/// <summary>Operazione ad alto rischio o tipo di entita' non supportato dalla coda: l'editor deve restare aperto.</summary>
public sealed class PendingChangeNotQueueableException : InvalidOperationException
{
    public PendingChangeNotQueueableException(string message) : base(message) { }
}

/// <summary>Richiesta di accodamento. <see cref="CandidateJson"/> e' l'entita' completa da salvare; <see cref="BaseJson"/>
/// la versione letta all'apertura (serve al merge a tre vie in replay).</summary>
public sealed class PendingChangeRequest
{
    public Guid ChangeId { get; init; } = Guid.NewGuid();
    public PendingChangeOperation Operation { get; init; } = PendingChangeOperation.Save;
    public PendingChangeEntityType EntityType { get; init; } = PendingChangeEntityType.Test;
    public Guid EntityUid { get; init; }
    public string EntityId { get; init; } = "";
    public long BaseRevision { get; init; }
    public string BaseHash { get; init; } = "";
    public string CandidateJson { get; init; } = "";
    public string? BaseJson { get; init; }
    public string OperatorName { get; init; } = "";
    public string? DeviceId { get; init; }
    /// <summary>Modifica accodata da cui questa deriva (stessa sessione di editing: il candidato la contiene per intero). Null se la
    /// modifica nasce da una base riaperta da zero: solo una catena esplicita autorizza il replay a "sostituire" la precedente.</summary>
    public Guid? ParentChangeId { get; init; }

    public static PendingChangeRequest ForTest(TestCase candidate, TestCase baseVersion, string operatorName, string? deviceId = null,
        Guid? parentChangeId = null) => new()
    {
        ParentChangeId = parentChangeId,
        EntityType = PendingChangeEntityType.Test,
        EntityUid = candidate.Uid,
        EntityId = candidate.Id,
        BaseRevision = baseVersion.RevisioneDati,
        BaseHash = TestCaseFingerprint.Compute(baseVersion),
        CandidateJson = JsonSerializer.Serialize(candidate, JsonIo.Options),
        BaseJson = JsonSerializer.Serialize(baseVersion, JsonIo.Options),
        OperatorName = operatorName,
        DeviceId = deviceId
    };
}

/// <summary>Ricevuta restituita SOLO dopo la scrittura durevole (flush su disco) della modifica.</summary>
public sealed record PendingChangeReceipt(Guid ChangeId, long Sequence, string FilePath, bool GiaPresente);

/// <summary>Vista di sola lettura per la diagnostica (nessun payload).</summary>
public sealed record PendingChangeInfo(
    Guid ChangeId, long Sequence, PendingChangeEntityType EntityType, Guid EntityUid, string EntityId,
    long BaseRevision, string OperatorName, string DeviceId, DateTime CreatedUtc,
    PendingChangeState State, string Reason, int Attempts, DateTime UpdatedUtc, bool RichiedeAttenzione = false);

/// <summary>Coda locale, persistente e append-only delle modifiche che non si possono scrivere ora sul workspace condiviso.</summary>
public interface ILocalPendingChangeQueue
{
    /// <summary>Modifiche in attesa di replay (Pending + Replaying).</summary>
    int PendingCount { get; }
    /// <summary>Modifiche che richiedono una decisione umana (Conflict + Rejected) o rimaste Pending oltre la soglia di tentativi transitori falliti.</summary>
    int AttentionCount { get; }
    IReadOnlyList<PendingChangeInfo> Snapshot();
    PendingChangeReceipt Enqueue(PendingChangeRequest request);
    event EventHandler? Changed;
}
