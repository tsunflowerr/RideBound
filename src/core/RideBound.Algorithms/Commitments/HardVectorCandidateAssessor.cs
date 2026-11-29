using RideBound.Algorithms.Candidates;
using RideBound.Application.Commitments;
using RideBound.Domain.Commitments;

namespace RideBound.Algorithms.Commitments;

public sealed record HardVectorCandidateAssessmentBatch(
    IReadOnlyList<VehicleCandidateSet> FeasibleCandidateSets);

public sealed record HardVectorCandidateAssessmentResult
{
    private HardVectorCandidateAssessmentResult(
        HardVectorCandidateAssessmentBatch? batch,
        CommitmentAssessmentWitness? witness)
    {
        Batch = batch;
        Witness = witness;
    }

    public bool IsSuccess => Batch is not null;

    public HardVectorCandidateAssessmentBatch? Batch { get; }

    public CommitmentAssessmentWitness? Witness { get; }

    public static HardVectorCandidateAssessmentResult Success(
        HardVectorCandidateAssessmentBatch batch) => new(batch, null);

    public static HardVectorCandidateAssessmentResult Failure(
        CommitmentAssessmentWitness witness) => new(null, witness);
}

/// <summary>
/// Performs the C1 hard gate with the commitment validator.
/// Raw candidates are never added or mutated; only validator-invalid candidates
/// are removed.
/// </summary>
public sealed class HardVectorCandidateAssessor
{
    private readonly CommitmentDecisionValidator _validator = new();

    public HardVectorCandidateAssessmentResult AssessAndFilter(
        CommitmentMechanismContext context,
        IReadOnlyList<VehicleCandidateSet> rawCandidateSets)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(rawCandidateSets);

        var candidateIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var set in rawCandidateSets)
        {
            foreach (var candidate in set.Candidates)
            {
                if (candidate.VehicleId != set.VehicleId
                    || !candidateIds.Add(candidate.CandidateId)
                    || (candidate.RelocatedRequestId is null) != (candidate.RelocationRole is null)
                    || candidate.RelocationRole is { } role && (!Enum.IsDefined(role) || candidate.IsNoOp))
                {
                    return HardVectorCandidateAssessmentResult.Failure(
                        new CommitmentAssessmentWitness(
                            "INVALID_CANDIDATE_SET",
                            "C1 requires unique candidate IDs, matching vehicles, and consistent relocation metadata."));
                }
            }
        }

        var outputSets = new List<VehicleCandidateSet>(rawCandidateSets.Count);

        foreach (var set in rawCandidateSets.OrderBy(
                     value => value.VehicleId.Value,
                     StringComparer.Ordinal))
        {
            var retained = new List<InsertionCandidate>();
            var pruned = set.PrunedCandidates.ToList();
            var hardPruned = new List<CandidatePruneWitness>();

            // G2 candidates are half of a move; they are assessed as pairs after this loop.
            // Without G2 this is every candidate.
            foreach (var candidate in set.Candidates
                         .Where(value => value.RelocationRole is null)
                         .OrderBy(
                             value => value.CandidateId,
                             StringComparer.Ordinal))
            {
                var updated = CandidateStateApplicator.Apply(
                    context.ReducedState.Run,
                    candidate);

                if (!updated.IsSuccess)
                {
                    var prune = new CandidatePruneWitness(
                        candidate.CandidateId,
                        set.VehicleId,
                        candidate.NewRequestIds,
                        updated.Failure!.Code,
                        updated.Failure.Message);
                    pruned.Add(prune);
                    hardPruned.Add(prune);
                    continue;
                }

                var validation = _validator.Validate(
                    new CommitmentValidationContext(
                        context.BeforeEventState,
                        context.ReducedState,
                        context.ReducedState with { Run = updated.Value! },
                        context.Policies,
                        context.StopDistances,
                        context.PublicationScope,
                        context.SourceEventSequence,
                        RevisionReasonCode: "C1_HARD_VECTOR",
                        ScopedVehicleId: set.VehicleId));

                if (!validation.IsValid)
                {
                    var witness = validation.Witnesses[0];
                    var prune = new CandidatePruneWitness(
                        candidate.CandidateId,
                        set.VehicleId,
                        candidate.NewRequestIds,
                        witness.Code,
                        witness.Message,
                        CommitmentWitnesses: validation.Witnesses);
                    pruned.Add(prune);
                    hardPruned.Add(prune);
                    continue;
                }

                retained.Add(candidate);
            }

            // Prefer the safety no-op rejection when a vehicle loses its fallback.
            var noOps = set.Candidates.Where(value => value.IsNoOp).ToArray();
            var noOpPrune = noOps.Length == 1
                ? hardPruned.FirstOrDefault(
                    value => value.CandidateId == noOps[0].CandidateId)
                : null;

            if (retained.Count == 0)
            {
                var first = noOpPrune ?? hardPruned
                    .OrderBy(value => value.CandidateId, StringComparer.Ordinal)
                    .FirstOrDefault();
                var citation = noOpPrune is not null
                    ? "No-op rejection"
                    : "First rejection";
                return HardVectorCandidateAssessmentResult.Failure(
                    new CommitmentAssessmentWitness(
                        CommitmentFailureCodes.VehicleHasNoFeasibleCandidate,
                        first is null
                            ? "C1 reached a vehicle without any generated " +
                              "candidate; even the safety no-op was absent."
                            : "C1 rejected every generated candidate for this " +
                              $"vehicle. {citation}: {first.Message}"));
            }

            if (noOpPrune is not null)
            {
                return HardVectorCandidateAssessmentResult.Failure(
                    new CommitmentAssessmentWitness(
                        CommitmentFailureCodes.SafetyNoOpRejected,
                        "C1 rejected the safety no-op while other candidates survived. " +
                        $"No-op rejection: {noOpPrune.Message}"));
            }

            outputSets.Add(
                new VehicleCandidateSet(
                    set.VehicleId,
                    retained.AsReadOnly(),
                    pruned
                        .OrderBy(value => value.CandidateId, StringComparer.Ordinal)
                        .ToArray(),
                    set.Loss));
        }

        if (rawCandidateSets.Any(set => set.Candidates.Any(value => value.RelocationRole is not null)))
        {
            var relocated = AssessRelocations(context, rawCandidateSets);
            MergeRelocations(outputSets, relocated);
        }

        return HardVectorCandidateAssessmentResult.Success(
            new HardVectorCandidateAssessmentBatch(outputSets.AsReadOnly()));
    }

    public const string RelocationDonorOnlyRejected = "RELOCATION_DONOR_ONLY_REJECTED";
    public const string RelocationNoReceiver = "RELOCATION_NO_RECEIVER";
    public const string RelocationMalformed = "RELOCATION_MALFORMED";

    // Check the donor-only route, then each receiver with that donor.
    // Validate other donors with the first surviving receiver.
    private RelocationAssessment AssessRelocations(
        CommitmentMechanismContext context,
        IReadOnlyList<VehicleCandidateSet> rawCandidateSets)
    {
        var result = new RelocationAssessment();
        var byRider = rawCandidateSets
            .SelectMany(set => set.Candidates)
            .Where(value => value.RelocationRole is not null)
            .GroupBy(value => value.RelocatedRequestId!.Value)
            .OrderBy(group => group.Key.Value, StringComparer.Ordinal);

        foreach (var group in byRider)
        {
            var donors = group
                .Where(value => value.RelocationRole == RelocationRole.Donor)
                .OrderBy(value => value.CandidateId, StringComparer.Ordinal)
                .ToArray();
            var receivers = group
                .Where(value => value.RelocationRole == RelocationRole.Receiver)
                .OrderBy(value => value.VehicleId.Value, StringComparer.Ordinal)
                .ThenBy(value => value.CandidateId, StringComparer.Ordinal)
                .ToArray();
            var donorOnly = donors.Where(value => value.NewRequestIds.Count == 0).ToArray();
            var donorVehicle = context.ReducedState.Run.Requests.TryGetValue(group.Key, out var rider)
                ? rider.AssignedVehicleId
                : null;

            if (donorOnly.Length != 1
                || receivers.Length == 0
                || donorVehicle is null
                || donors.Any(value => value.VehicleId != donorVehicle)
                || receivers.Any(value => value.VehicleId == donorVehicle))
            {
                result.PruneAll(group, RelocationMalformed, "G2 candidates of this rider do not form a donor-only route and receivers on other vehicles.");
                continue;
            }

            var d0 = donorOnly[0];
            var donorPrune = ValidatePair(context, d0, d0, receivers[0]);

            if (donorPrune is not null)
            {
                result.Pruned.Add(donorPrune);
                result.PruneAll(
                    donors.Where(value => value.CandidateId != d0.CandidateId).Concat(receivers),
                    RelocationDonorOnlyRejected,
                    "The donor route without this waiting rider is not admissible, so it cannot move.");
                continue;
            }

            var survivingReceivers = new List<InsertionCandidate>();

            foreach (var receiver in receivers)
            {
                var prune = ValidatePair(context, receiver, d0, receiver);

                if (prune is not null)
                {
                    result.Pruned.Add(prune);
                    continue;
                }

                survivingReceivers.Add(receiver);
                result.Retained.Add(receiver);
            }

            if (survivingReceivers.Count == 0)
            {
                result.PruneAll(donors, RelocationNoReceiver, "Every receiver of this waiting rider was rejected.");
                continue;
            }

            result.Retained.Add(d0);

            foreach (var donor in donors.Where(value => value.CandidateId != d0.CandidateId))
            {
                var prune = ValidatePair(context, donor, donor, survivingReceivers[0]);

                if (prune is not null)
                {
                    result.Pruned.Add(prune);
                    continue;
                }

                result.Retained.Add(donor);
            }
        }

        return result;
    }

    // Validate one vehicle in the paired state.
    private CandidatePruneWitness? ValidatePair(
        CommitmentMechanismContext context,
        InsertionCandidate candidate,
        InsertionCandidate donor,
        InsertionCandidate receiver)
    {
        var updated = CandidateStateApplicator.ApplyRelocationPair(
            context.ReducedState.Run,
            donor,
            receiver);

        if (!updated.IsSuccess)
        {
            return new CandidatePruneWitness(
                candidate.CandidateId,
                candidate.VehicleId,
                candidate.NewRequestIds,
                updated.Failure!.Code,
                updated.Failure.Message);
        }

        var validation = _validator.Validate(
            new CommitmentValidationContext(
                context.BeforeEventState,
                context.ReducedState,
                context.ReducedState with { Run = updated.Value! },
                context.Policies,
                context.StopDistances,
                context.PublicationScope,
                context.SourceEventSequence,
                RevisionReasonCode: "C1_HARD_VECTOR",
                ScopedVehicleId: candidate.VehicleId));

        if (!validation.IsValid)
        {
            var witness = validation.Witnesses[0];
            return new CandidatePruneWitness(
                candidate.CandidateId,
                candidate.VehicleId,
                candidate.NewRequestIds,
                witness.Code,
                witness.Message,
                CommitmentWitnesses: validation.Witnesses);
        }

        return null;
    }

    private static void MergeRelocations(
        List<VehicleCandidateSet> outputSets,
        RelocationAssessment relocated)
    {
        for (var index = 0; index < outputSets.Count; index++)
        {
            var set = outputSets[index];
            var retained = relocated.Retained
                .Where(value => value.VehicleId == set.VehicleId)
                .ToArray();
            var pruned = relocated.Pruned
                .Where(value => value.VehicleId == set.VehicleId)
                .ToArray();

            if (retained.Length != 0 || pruned.Length != 0)
            {
                outputSets[index] = set with
                {
                    Candidates = set.Candidates
                        .Concat(retained)
                        .OrderBy(value => value.CandidateId, StringComparer.Ordinal)
                        .ToArray(),
                    PrunedCandidates = set.PrunedCandidates
                        .Concat(pruned)
                        .OrderBy(value => value.CandidateId, StringComparer.Ordinal)
                        .ToArray(),
                };
            }
        }
    }

    private sealed class RelocationAssessment
    {
        public List<InsertionCandidate> Retained { get; } = [];

        public List<CandidatePruneWitness> Pruned { get; } = [];


        public void Prune(InsertionCandidate candidate, string code, string message) =>
            Pruned.Add(
                new CandidatePruneWitness(
                    candidate.CandidateId,
                    candidate.VehicleId,
                    candidate.NewRequestIds,
                    code,
                    message));

        public void PruneAll(IEnumerable<InsertionCandidate> candidates, string code, string message)
        {
            foreach (var candidate in candidates.OrderBy(value => value.CandidateId, StringComparer.Ordinal))
            {
                Prune(candidate, code, message);
            }
        }
    }
}
