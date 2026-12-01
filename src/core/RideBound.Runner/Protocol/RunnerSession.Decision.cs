using System.Text.Json;
using RideBound.Algorithms.Commitments;
using RideBound.Algorithms.Policies;
using RideBound.Application.Commitments;
using RideBound.Application.Events;
using RideBound.Application.Optimization;
using RideBound.Application.State;
using RideBound.Contracts.Protocol;
using RideBound.Runner.Online;

namespace RideBound.Runner.Protocol;

public sealed partial class RunnerSession
{
    private OnlineDecisionBuildResult BuildOnlineDecision(
        ProtocolEnvelope envelope)
    {
        if (_onlineCoordinator is null)
        {
            return OnlineDecisionBuildResult.Fail(
                "INTERNAL_ERROR",
                ProtocolFailureDisposition.FailSession,
                "Online coordinator was not initialized.");
        }

        var mapped = _onlineEventMapper.Map(envelope);

        if (!mapped.IsSuccess)
        {
            return OnlineDecisionBuildResult.Fail(
                "SCHEMA_VALIDATION_FAILED",
                ProtocolFailureDisposition.RejectMessage,
                mapped.Witness!.Message);
        }

        var batch = WithPlanningForecast(mapped.Batch!);
        if (_c1Configuration is { } c1)
        {
            foreach (var arrived in batch.Events.OfType<RequestArrived>())
            {
                if (!c1.TryGetPolicy(arrived.Request.CommitmentPolicyId, out _))
                {
                    return OnlineDecisionBuildResult.Fail(
                        "SCHEMA_VALIDATION_FAILED",
                        ProtocolFailureDisposition.RejectMessage,
                        "The request references a commitment policy absent from the bound configuration.");
                }
            }
        }

        var reduced = _onlineCoordinator.Propose(batch);

        if (!reduced.IsSuccess)
        {
            return OnlineDecisionBuildResult.Fail(
                "SCHEMA_VALIDATION_FAILED",
                ProtocolFailureDisposition.RejectMessage,
                reduced.Witness!.Message);
        }

        var reducedState = reduced.ProposedState!;
        var (decision, proposedState, publications, witness) = DecideOnline(
            _onlineCoordinator.CommittedState, reducedState, batch.Events[^1].EventSequence);
        if (witness is not null)
        {
            _onlineCoordinator.DiscardPendingProposal();
            return OnlineDecisionBuildResult.Fail(
                "INTERNAL_ERROR",
                ProtocolFailureDisposition.FailSession,
                witness.Message);
        }

        var staged = _onlineCoordinator.StageDecisionState(reducedState, proposedState!);
        if (!staged.IsSuccess)
        {
            _onlineCoordinator.DiscardPendingProposal();
            return OnlineDecisionBuildResult.Fail(
                "INTERNAL_ERROR",
                ProtocolFailureDisposition.FailSession,
                staged.Witness!.Message);
        }

        var actions = OnlineDecisionActionMapper.Map(decision!)
            .Concat(OnlineDecisionActionMapper.MapPublications(publications))
            .ToArray();
        var reasonCode = decision!.RequestActions.Any(
            value => value.Outcome == RequestDecisionOutcome.Accepted)
            || decision.RequestActions.Count == 0
                ? DecisionReasonCodes.Accepted
                : DecisionReasonCodes.NoFeasibleInsertion;
        var solverStatus = decision.SelectionExecution?.SolveResult.Status switch
        {
            CandidateSelectionSolveStatus.SafeFallback => SolverStatus.SafeFallback,
            CandidateSelectionSolveStatus.Optimal or CandidateSelectionSolveStatus.Feasible =>
                SolverStatus.Completed,
            _ => SolverStatus.NotRun,
        };
        var stateAfterHash = _c1Configuration is not null
            ? CalculateOnlineStateIdentityHash(proposedState!)
            : OnlineStateCanonicalizer.HashV1(_canonicalCache.State(proposedState!));
        var certificate = _c1Configuration is null
            ? null
            : new CertificateShell(
                CertificateStatus.Produced,
                "VALIDATED",
                new CommitmentCertificateBody(
                    CommitmentContractCodec.CurrentCertificateVersion,
                    "commitment-validator-v1",
                    NormalOperation: true,
                    _stateHash,
                    stateAfterHash,
                    publications.Select(value => value.PublicationId).Order(StringComparer.Ordinal).ToArray(),
                    proposedState!.Run.Vehicles.Count,
                    proposedState.Run.Requests.Values.Count(value => value.IsAcceptedActive),
                    []));
        return OnlineDecisionBuildResult.Success(
            stateAfterHash, reasonCode, actions, solverStatus, certificate);
    }

    private (RollingCostDecision? Decision, OnlineState? State, IReadOnlyList<PromisePublication> Publications,
        RollingCostWitness? Witness) DecideOnline(OnlineState before, OnlineState reduced, long sourceEventSequence)
    {
        if (_c1Configuration is { } configuration)
        {
            var context = new CommitmentMechanismContext(
                before, reduced, configuration, _manifestHash.Value, sourceEventSequence);
            var result = _commitmentDispatch!.Run(context, _candidateOptions, configuration.Solver);
            return (result.Decision, result.StateToStage, result.Publications, result.Witness);
        }

        var rollingCost = _solverConfiguration is null
            ? _rollingCostPolicy.Decide(reduced, _candidateOptions)
            : _rollingCostPolicy.DecideWithSolver(
                reduced, _candidateOptions, _solver!, _solverConfiguration.ExecutionBudget);
        return (rollingCost.Decision, rollingCost.Decision?.ProposedState, [], rollingCost.Witness);
    }

    private InternalEventBatch WithPlanningForecast(InternalEventBatch batch)
    {
        if (_c1Configuration?.PlanningForecast is not { } forecast
            || !batch.Events.Any(value => value is TravelTimesUpdated))
        {
            return batch;
        }

        return batch with
        {
            Events = batch.Events
                .Select(value => value is TravelTimesUpdated travel
                    ? travel with { Snapshot = travel.Snapshot.WithForecast(forecast) }
                    : value)
                .ToArray(),
        };
    }

    private EventReductionCoordinator CreateOnlineCoordinator(OnlineState state) =>
        new(state, new EventReducer(recordLatePickups: _c1Configuration is not null));

    private sealed record OnlineDecisionBuildResult(
        Sha256Hex? StateAfterHash,
        string? ReasonCode,
        IReadOnlyList<JsonElement>? Actions,
        SolverStatus Solver,
        CertificateShell? Certificate,
        OnlineDecisionBuildError? Error)
    {
        public static OnlineDecisionBuildResult Success(
            Sha256Hex stateAfterHash,
            string reasonCode,
            IReadOnlyList<JsonElement> actions,
            SolverStatus solverStatus,
            CertificateShell? certificate) =>
            new(stateAfterHash, reasonCode, actions, solverStatus, certificate, null);

        public static OnlineDecisionBuildResult Fail(
            string code,
            ProtocolFailureDisposition disposition,
            string message) =>
            new(
                null,
                null,
                null,
                SolverStatus.NotRun,
                null,
                new OnlineDecisionBuildError(code, disposition, message));
    }

    private sealed record OnlineDecisionBuildError(
        string Code,
        ProtocolFailureDisposition Disposition,
        string Message);
}
