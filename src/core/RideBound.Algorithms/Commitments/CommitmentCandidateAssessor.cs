using RideBound.Application.Commitments;
using RideBound.Application.State;
using RideBound.Domain.Validation;

namespace RideBound.Algorithms.Commitments;

public sealed record CommitmentMechanismContext(
    OnlineState BeforeEventState,
    OnlineState ReducedState,
    ICommitmentPolicyProvider Policies,
    IStopDistanceLookup StopDistances,
    string PublicationScope,
    long SourceEventSequence);

/// <summary>The error code and message of a failed C1 candidate assessment.</summary>
public sealed record CommitmentAssessmentWitness(string Code, string Message);
