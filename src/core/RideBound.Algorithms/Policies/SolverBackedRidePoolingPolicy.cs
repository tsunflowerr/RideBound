using RideBound.Algorithms.Candidates;
using RideBound.Algorithms.Commitments;
using RideBound.Application.Commitments;
using RideBound.Application.Optimization;
using RideBound.Domain.Common;
using RideBound.Domain.Validation;

namespace RideBound.Algorithms.Policies;

public sealed record SolverBackedRidePoolingPolicyOptions
{
    public SolverBackedRidePoolingPolicyOptions(DeterministicCandidateSelectionExecutionBudget executionBudget)
    {
        ArgumentNullException.ThrowIfNull(executionBudget);
        ExecutionBudget = executionBudget;
    }

    public DeterministicCandidateSelectionExecutionBudget ExecutionBudget { get; }
}

/// <summary>
/// The proposed fleet decision and the validator's corresponding state and
/// promise publications. The caller controls when to publish the result.
/// </summary>
public sealed record SolverBackedPolicyDecision(
    RollingCostDecision Decision,
    CommitmentDecisionValidationResult CommitmentValidation);

public sealed record SolverBackedPolicyDecisionResult
{
    private SolverBackedPolicyDecisionResult(
        SolverBackedPolicyDecision? decision,
        RollingCostWitness? witness)
    {
        Decision = decision;
        Witness = witness;
    }

    public bool IsSuccess => Decision is not null;

    public SolverBackedPolicyDecision? Decision { get; }

    public RollingCostWitness? Witness { get; }

    public static SolverBackedPolicyDecisionResult Success(
        SolverBackedPolicyDecision decision) => new(decision, null);

    public static SolverBackedPolicyDecisionResult Failure(
        RollingCostWitness witness) => new(null, witness);
}

/// <summary>Generates and filters C1 candidates, then independently validates the selected fleet plan.</summary>
public sealed class SolverBackedRidePoolingPolicy
{
    private readonly InsertionCandidateGenerator _generator;
    private readonly HardVectorCandidateAssessor _hardAssessor;
    private readonly SolverBackedFleetSelector _selector;
    private readonly CommitmentDecisionValidator _commitmentValidator;
    private readonly PhysicalPlanValidator _physicalValidator;

    public SolverBackedRidePoolingPolicy(
        ICandidateSelectionSolver solver,
        CommitmentDecisionValidator? commitmentValidator = null)
    {
        ArgumentNullException.ThrowIfNull(solver);
        _generator = new InsertionCandidateGenerator();
        _hardAssessor = new HardVectorCandidateAssessor();
        _selector = new SolverBackedFleetSelector(solver);
        _commitmentValidator = commitmentValidator
            ?? new CommitmentDecisionValidator();
        _physicalValidator = new PhysicalPlanValidator();
    }

    public SolverBackedPolicyDecisionResult Decide(
        CommitmentMechanismContext context,
        CandidateGenerationOptions generationOptions,
        SolverBackedRidePoolingPolicyOptions policyOptions)
    {
        ArgumentNullException.ThrowIfNull(context);

        ArgumentNullException.ThrowIfNull(generationOptions);
        ArgumentNullException.ThrowIfNull(policyOptions);

        var generated = _generator.Generate(
            context.ReducedState,
            generationOptions);

        if (!generated.IsSuccess)
        {
            return SolverBackedPolicyDecisionResult.Failure(
                CommitmentMechanismPolicies.GenerationFailure(generated.Witness!));
        }

        var validationWork = generated.VehicleCandidates!.Sum(set => (long)set.Candidates.Count);
        var accounting = RollingCostPolicy.CreateAccounting(
            generated.Diagnostics!, policyOptions.ExecutionBudget, validationWork);
        if (!accounting.IsSuccess)
        {
            return SolverBackedPolicyDecisionResult.Failure(
                new RollingCostWitness(
                    accounting.Failure!.Code,
                    accounting.Failure.Message));
        }

        var assessed = _hardAssessor.AssessAndFilter(
            context, generated.VehicleCandidates!);
        if (!assessed.IsSuccess)
        {
            return AssessmentFailure(assessed.Witness!);
        }

        var candidates = assessed.Batch!.FeasibleCandidateSets;
        var validator = new FullFleetValidator(
            context, candidates, generated.Diagnostics!.IsComplete,
            _commitmentValidator, _physicalValidator);

        if (candidates.Count == 0)
        {
            var validation = validator.Validate(new FleetSelection([], 0, 0));
            return validation.IsValid
                ? Success(validator, generated.Diagnostics, null)
                : SolverBackedPolicyDecisionResult.Failure(
                    new RollingCostWitness(validation.ReasonCode!, validation.Message!));
        }

        var selected = _selector.SelectCoupled(
            candidates, policyOptions.ExecutionBudget, accounting.Value!, validator);
        return selected.IsSuccess
            ? Success(validator, generated.Diagnostics, selected.Selection!.Execution)
            : SolverBackedPolicyDecisionResult.Failure(selected.Witness!);
    }

    private static SolverBackedPolicyDecisionResult Success(
        FullFleetValidator validator,
        CandidateGenerationDiagnostics diagnostics,
        CandidateSelectionExecutionResult? execution) =>
        SolverBackedPolicyDecisionResult.Success(
            new SolverBackedPolicyDecision(
                validator.Decision! with
                {
                    SelectionExecution = execution,
                    GenerationDiagnostics = diagnostics,
                },
                validator.CommitmentValidation!));

    private static SolverBackedPolicyDecisionResult AssessmentFailure(
        CommitmentAssessmentWitness witness) =>
        SolverBackedPolicyDecisionResult.Failure(
            new RollingCostWitness(
                "COMMITMENT_ASSESSMENT_FAILED",
                witness.Message));

    private sealed class FullFleetValidator(
        CommitmentMechanismContext context,
        IReadOnlyList<VehicleCandidateSet> candidates,
        bool searchIsComplete,
        CommitmentDecisionValidator commitmentValidator,
        PhysicalPlanValidator physicalValidator) : IFleetSelectionValidator
    {
        public RollingCostDecision? Decision { get; private set; }
        public CommitmentDecisionValidationResult? CommitmentValidation { get; private set; }

        public CandidateSelectionValidationResult Validate(FleetSelection selection)
        {
            Decision = null;
            CommitmentValidation = null;
            var applied = CommitmentMechanismPolicies.ValidateAndApply(
                context.ReducedState, selection, candidates, searchIsComplete, physicalValidator);

            if (!applied.IsSuccess)
            {
                return CandidateSelectionValidationResult.Invalid(
                    applied.Witness!.Code,
                    applied.Witness.Message);
            }

            var validated = commitmentValidator.Validate(
                new CommitmentValidationContext(
                    context.BeforeEventState,
                    context.ReducedState,
                    applied.Decision!.ProposedState,
                    context.Policies,
                    context.StopDistances,
                    context.PublicationScope,
                    context.SourceEventSequence,
                    RevisionReasonCode: "WP4_SOLVER_SELECTION"));
            if (!validated.IsValid)
            {
                return CandidateSelectionValidationResult.Invalid(
                    validated.Witnesses[0].Code,
                    validated.Witnesses[0].Message);
            }

            Decision = applied.Decision;
            CommitmentValidation = validated;
            return CandidateSelectionValidationResult.Valid();
        }
    }
}
