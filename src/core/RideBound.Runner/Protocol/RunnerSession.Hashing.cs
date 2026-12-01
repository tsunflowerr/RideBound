using RideBound.Application.State;
using RideBound.Contracts.Protocol;
using RideBound.Contracts.Serialization;
using RideBound.Runner.StateAudit;

namespace RideBound.Runner.Protocol;

public sealed partial class RunnerSession
{
    private static readonly byte[] EventBatchMember = "{\"eventBatch\":"u8.ToArray();
    private static readonly byte[] OnlineStateMember = ",\"onlineStateBefore\":"u8.ToArray();
    private static readonly byte[] StateIdentityMember = ",\"stateIdentityBefore\":"u8.ToArray();
    private static readonly byte[] InputEnd = "}"u8.ToArray();

    private readonly OnlineStateCanonicalCache _canonicalCache = new();

    // The member names, including those in stateIdentityBefore, are in canonical ordinal order.
    private IReadOnlyList<ReadOnlyMemory<byte>> CreateCanonicalInputParts(byte[] canonicalBatch)
    {
        var identity = new CanonicalBuffer(160);
        var item = new CanonicalObject(identity);
        item.Member("epochId"u8).Integer(_appliedEpoch);
        item.Member("nextEventSeq"u8).Integer(_nextEventSequence);
        item.Member("simTimeMs"u8).Integer(_simulationTimeMilliseconds);
        item.Member("stateHash"u8).String(_stateHash.Value);
        item.End();

        return _c1Configuration is null && _onlineCoordinator is { } coordinator
            ?
            [
                EventBatchMember, canonicalBatch,
                OnlineStateMember, .. _canonicalCache.State(coordinator.CommittedState).Parts,
                StateIdentityMember, identity.WrittenMemory, InputEnd,
            ]
            : [EventBatchMember, canonicalBatch, StateIdentityMember, identity.WrittenMemory, InputEnd];
    }

    private static Sha256Hex CalculateOnlineStateIdentityHash(OnlineState state)
    {
        if (!EpochId.TryCreate(state.Run.AppliedEpoch, out var epoch)
            || !EventSequence.TryCreate(state.NextEventSequence, out var sequence)
            || !SimulationTimeMilliseconds.TryCreate(state.Run.SimulationTime.Milliseconds, out var time))
        {
            throw new InvalidOperationException("The online state has an invalid protocol identity.");
        }

        return ProtocolHash.CalculateStateIdentityHash(epoch, sequence, time);
    }
}
