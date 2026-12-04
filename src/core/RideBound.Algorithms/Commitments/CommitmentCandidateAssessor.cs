using RideBound.Application.Commitments;
using RideBound.Application.State;

namespace RideBound.Algorithms.Commitments;

public sealed record CommitmentMechanismContext(
    OnlineState BeforeEventState,
    OnlineState ReducedState,
    ICommitmentPolicyProvider Policies,
    string PublicationScope,
    long SourceEventSequence);

public sealed record CommitmentAssessmentWitness(string Code, string Message);
