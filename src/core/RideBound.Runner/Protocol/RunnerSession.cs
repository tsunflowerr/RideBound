using System.Text.Json;
using RideBound.Algorithms.Candidates;
using RideBound.Algorithms.Dispatch;
using RideBound.Algorithms.Policies;
using RideBound.Algorithms.Shareability;
using RideBound.Application.State;
using RideBound.Contracts.Protocol;
using RideBound.Contracts.Serialization;
using RideBound.Runner.Configuration;
using RideBound.Runner.Online;
using RideBound.Solvers.OrTools;

namespace RideBound.Runner.Protocol;

public enum RunnerSessionStatus
{
    New,
    Negotiated,
    Initialized,
    AwaitingDecisionApplied,
    Failed,
    Shutdown,
}

public enum RunnerExecutionMode
{
    StructuralConformance,
    OnlineRollingCost,
}

public sealed record RunnerSessionResult(
    ProtocolEnvelope? Response,
    bool ShouldTerminate = false)
{
    public StreamedResponse? Streamed { get; private init; }

    internal static RunnerSessionResult FromStreamed(StreamedResponse response) =>
        new((ProtocolEnvelope?)null) { Streamed = response };
}

public sealed partial class RunnerSession
{
    private readonly CapabilityRequirementProfile _requirements;
    private readonly RunnerExecutionMode _executionMode;
    private readonly OnlineEventMapper _onlineEventMapper;
    private readonly RollingCostPolicy _rollingCostPolicy;
    private readonly CandidateGenerationOptions _candidateOptions;
    private readonly RollingCostSolverConfiguration? _solverConfiguration;
    private readonly OrToolsCandidateSelectionSolver? _solver;
    private readonly C1RunnerConfiguration? _c1Configuration;
    private readonly DispatchStep? _commitmentDispatch;
    private HelloPayload? _hello;
    private HelloAckPayload? _helloAcknowledgement;
    private InitializedSessionIdentity? _identity;
    private PendingDecision? _pending;
    private CachedBatch? _lastBatch;
    private long _appliedEpoch;
    private long _nextEventSequence = 1;
    private long _simulationTimeMilliseconds;
    private Sha256Hex _manifestHash = ProtocolHash.ZeroHash;
    private Sha256Hex _stateHash = ProtocolHash.ZeroHash;
    private Sha256Hex _previousDecisionHash = ProtocolHash.ZeroHash;
    private EventReductionCoordinator? _onlineCoordinator;

    public RunnerSession(
        CapabilityRequirementProfile requirements,
        RunnerExecutionMode executionMode =
            RunnerExecutionMode.StructuralConformance,
        OnlineEventMapper? onlineEventMapper = null,
        RollingCostPolicy? rollingCostPolicy = null,
        CandidateGenerationOptions? candidateOptions = null,
        RollingCostSolverConfiguration? solverConfiguration = null,
        C1RunnerConfiguration? c1Configuration = null)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        if (solverConfiguration is not null && c1Configuration is not null)
        {
            throw new ArgumentException("Choose one online solver configuration.", nameof(c1Configuration));
        }

        if ((solverConfiguration is not null || c1Configuration is not null)
            && (executionMode != RunnerExecutionMode.OnlineRollingCost || candidateOptions is not null))
        {
            throw new ArgumentException(
                "The solver configuration supplies the candidate options and requires online mode.",
                nameof(solverConfiguration));
        }

        _requirements = requirements;
        _executionMode = executionMode;
        _onlineEventMapper = onlineEventMapper ?? new OnlineEventMapper();
        _rollingCostPolicy = rollingCostPolicy ?? new RollingCostPolicy();
        _solverConfiguration = solverConfiguration;
        _c1Configuration = c1Configuration;
        _solver = solverConfiguration is null && c1Configuration is null
            ? null
            : new OrToolsCandidateSelectionSolver();
        _commitmentDispatch = c1Configuration is null
            ? null
            : new DispatchStep(
                new SolverBackedRidePoolingPolicy(_solver!),
                c1Configuration.ShadowAllocation is { } shadow ? new ShadowAllocator(shadow) : null);
        _candidateOptions = c1Configuration?.CandidateGeneration
            ?? solverConfiguration?.CandidateGeneration
            ?? candidateOptions
            ?? new CandidateGenerationOptions(
                maximumCandidatesPerVehicle: 10_000,
                maximumNewRequestsPerVehicle: 4);
    }

    public RunnerSessionStatus Status { get; private set; } = RunnerSessionStatus.New;

    public long AppliedEpoch => _appliedEpoch;

    public long NextEventSequence => _nextEventSequence;

    public Sha256Hex PreviousDecisionHash => _previousDecisionHash;

    public RunnerSessionResult Process(ReadOnlySpan<byte> utf8Json)
    {
        if (Status == RunnerSessionStatus.Shutdown)
        {
            return new RunnerSessionResult(null, ShouldTerminate: true);
        }

        var envelopeResult = ProtocolEnvelopeCodec.Decode(utf8Json);

        if (!envelopeResult.IsSuccess)
        {
            var envelopeError = envelopeResult.Error!;
            var protocolCode = MapEnvelopeError(envelopeError.Code);
            return Error(
                protocolCode,
                envelopeError.Disposition,
                envelopeError.Message);
        }

        var envelope = envelopeResult.Envelope!;

        if (envelope.MessageType.Value == "shutdown")
        {
            if (envelope.Payload.EnumerateObject().Any())
            {
                return Error(
                    "UNKNOWN_FIELD",
                    ProtocolFailureDisposition.RejectMessage,
                    "shutdown payload must be empty.",
                    envelope);
            }

            Status = RunnerSessionStatus.Shutdown;
            return new RunnerSessionResult(null, ShouldTerminate: true);
        }

        if (Status == RunnerSessionStatus.Failed)
        {
            return Error(
                "INVALID_SESSION_STATE",
                ProtocolFailureDisposition.RejectMessage,
                "A failed session accepts only shutdown.",
                envelope);
        }

        return envelope.MessageType.Value switch
        {
            "hello" => ProcessHello(envelope),
            "initializeRun" => ProcessInitialize(envelope),
            "eventBatch" => ProcessEventBatch(envelope),
            "decisionApplied" => ProcessDecisionApplied(envelope),
            "checkpoint" => ProcessCheckpoint(envelope),
            _ => Error(
                "INVALID_SESSION_STATE",
                ProtocolFailureDisposition.RejectMessage,
                $"Message '{envelope.MessageType.Value}' is not valid in state '{Status}'.",
                envelope),
        };
    }

    private bool IdentityMatches(ProtocolEnvelope envelope) =>
        _identity is not null
        && envelope.RunId == _identity.RunId
        && envelope.ScenarioId == _identity.ScenarioId;

    private RunnerSessionResult PayloadError(
        ProtocolPayloadError error,
        ProtocolEnvelope envelope)
    {
        var code = error.Code == ProtocolPayloadErrorCode.UnknownField
            ? "UNKNOWN_FIELD"
            : "SCHEMA_VALIDATION_FAILED";
        return Error(
            code,
            ProtocolFailureDisposition.RejectMessage,
            error.Message,
            envelope);
    }

    private RunnerSessionResult Error(
        string code,
        ProtocolFailureDisposition disposition,
        string message,
        ProtocolEnvelope? context = null)
    {
        if (disposition == ProtocolFailureDisposition.FailSession)
        {
            Status = RunnerSessionStatus.Failed;
        }

        var payload = new ErrorPayload(
            code,
            disposition,
            ErrorPayloadCodec.Sanitize(message));

        return new RunnerSessionResult(
            CreateEnvelope(
                "error",
                ErrorPayloadCodec.Encode(payload),
                context?.RunId,
                context?.ScenarioId,
                context?.EpochId,
                context?.SimTime),
            ShouldTerminate:
                disposition == ProtocolFailureDisposition.TerminateProcess);
    }

    private static ProtocolEnvelope CreateEnvelope(
        string messageType,
        byte[] payloadBytes,
        RunId? runId = null,
        ScenarioId? scenarioId = null,
        EpochId? epochId = null,
        SimulationTimeMilliseconds? simTime = null)
    {
        ProtocolMessageType.TryParse(messageType, out var parsedMessageType);
        using var document = JsonDocument.Parse(payloadBytes);

        return new ProtocolEnvelope(
            ProtocolVersion.Current,
            parsedMessageType!,
            document.RootElement.Clone(),
            runId,
            scenarioId,
            epochId,
            simTime);
    }

    private static string MapEnvelopeError(ProtocolEnvelopeErrorCode code) =>
        code switch
        {
            ProtocolEnvelopeErrorCode.MalformedJson => "MALFORMED_JSON",
            ProtocolEnvelopeErrorCode.UnknownField => "UNKNOWN_FIELD",
            ProtocolEnvelopeErrorCode.InvalidSchemaVersion =>
                "INVALID_SCHEMA_VERSION",
            ProtocolEnvelopeErrorCode.UnknownMessageType => "UNKNOWN_MESSAGE_TYPE",
            ProtocolEnvelopeErrorCode.UnsupportedSchemaMajor =>
                "UNSUPPORTED_SCHEMA_MAJOR",
            ProtocolEnvelopeErrorCode.UnsupportedSchemaMinor =>
                "UNSUPPORTED_SCHEMA_MINOR",
            _ => "SCHEMA_VALIDATION_FAILED",
        };

    private sealed record BatchKey(
        RunId RunId,
        ScenarioId ScenarioId,
        long Epoch,
        long FirstEventSequence,
        long LastEventSequence);

    private sealed record CachedBatch(
        BatchKey Key,
        string CanonicalBatchHash,
        ProtocolEnvelope Response);

    private sealed record PendingDecision(
        long Epoch,
        long NextEventSequence,
        long SimulationTimeMilliseconds,
        Sha256Hex StateHash,
        Sha256Hex DecisionHash);
}
