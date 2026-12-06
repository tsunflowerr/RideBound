using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RideBound.Algorithms.Candidates;
using RideBound.Contracts.Protocol;
using RideBound.Contracts.Serialization;
using RideBound.Contracts.Tests.Fixtures;
using RideBound.Runner.Configuration;
using RideBound.Runner.Protocol;

namespace RideBound.Runner.Tests.Online;

public sealed partial class OnlineRunnerSessionTests
{
    [Theory]
    [InlineData("incidentOpened")]
    [InlineData("incidentResolved")]
    public void Retired_incident_events_are_rejected_without_advancing_state(string eventType)
    {
        var session = OpenC1(C1RunnerConfiguration.Decode(ReadFixture("runner/ridebound-hard-vector.config.json")));
        BootstrapAndAcknowledge(session);
        var checkpoint = ReadCheckpoint(session);
        var batch = JsonNode.Parse(CreateTimerBatch(2, 4, 1_100))!;
        batch["payload"]!["events"]![0]!["eventType"] = eventType;

        var result = session.Process(Bytes(batch));

        Assert.Equal("error", result.Response?.MessageType.Value);
        Assert.Equal("SCHEMA_VALIDATION_FAILED", result.Response!.Payload.GetProperty("code").GetString());
        Assert.Equal(checkpoint.CheckpointHash, ReadCheckpoint(session).CheckpointHash);
        Assert.Equal(4, session.NextEventSequence);
        Assert.Equal("decision", session.Process(CreateTimerBatch(2, 4, 1_100)).Response?.MessageType.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Executable_config_flag_runs_cp_sat_for_the_bound_manifest(bool separated)
    {
        var file = Path.GetTempFileName();
        string? commitmentFile = null;
        try
        {
            var configurationBytes = ReadFixture("runner/ridebound-hard-vector.config.json");
            C1RunnerConfiguration c1Configuration;
            if (separated)
            {
                var (commitment, dispatch) = SplitC1Configuration(configurationBytes);
                commitmentFile = Path.GetTempFileName();
                var commitmentBytes = Bytes(commitment);
                configurationBytes = Bytes(dispatch);
                await File.WriteAllBytesAsync(commitmentFile, commitmentBytes);
                c1Configuration = C1RunnerConfiguration.DecodeSeparated(commitmentBytes, configurationBytes);
            }
            else
            {
                c1Configuration = C1RunnerConfiguration.Decode(configurationBytes);
            }

            await File.WriteAllBytesAsync(file, configurationBytes);
            var startInfo = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in new[]
                     {
                         typeof(RunnerHost).Assembly.Location, "--mode", "online",
                         "--c1-solver-config", file,
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }

            if (commitmentFile is not null)
            {
                startInfo.ArgumentList.Add("--commitment-config");
                startInfo.ArgumentList.Add(commitmentFile);
            }

            using var process = Process.Start(startInfo);
            Assert.NotNull(process);
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync(
                JsonNode.Parse(ReadFixture("hello/valid-hello.json"))!.ToJsonString());
            var initialize = CreateC1Initialize(c1Configuration);
            await process.StandardInput.WriteLineAsync(initialize.ToJsonString());
            await process.StandardInput.WriteLineAsync(
                JsonNode.Parse(ReadFixture("wp2/valid-bootstrap-event-batch.json"))!.ToJsonString());
            process.StandardInput.Close();
            await process.WaitForExitAsync();

            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await stderrTask);
            var frames = (await stdoutTask).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, frames.Length);
            var lastFrame = JsonNode.Parse(frames[^1])!;
            Assert.Equal("decision", lastFrame["messageType"]!.GetValue<string>());
            Assert.Equal("completed", lastFrame["payload"]!["solver"]!["status"]!.GetValue<string>());
        }
        finally
        {
            File.Delete(file);
            if (commitmentFile is not null)
            {
                File.Delete(commitmentFile);
            }
        }
    }

    [Fact]
    public void C1_relocates_a_waiting_rider_and_replays_the_acknowledged_ledger()
    {
        static string[] Trace()
        {
            var configuration = C1RunnerConfiguration.Decode(
                ReadFixture("runner/ridebound-hard-vector.config.json"));
            var session = CreateC1Session(configuration);
            Assert.Equal("initialized", session.Process(Bytes(CreateC1Initialize(configuration))).Response?.MessageType.Value);
            var boot = JsonNode.Parse(ReadFixture("wp2/valid-bootstrap-event-batch.json"))!;
            var events = boot["payload"]!["events"]!.AsArray();
            events[2]!["payload"]!["vehicle"]!["route"]!["mutableSuffix"] = new JsonArray();
            var receiver = events[2]!.DeepClone();
            receiver["eventSeq"] = 4;
            receiver["payload"]!["vehicle"]!["vehicleId"] = "v-2";
            receiver["payload"]!["vehicle"]!["position"]!["nodeId"] = "n-3";
            events.Add(receiver);
            var accepted = ReadDecision(session, Bytes(boot));
            Assert.Equal(CertificateStatus.Produced, accepted.Decision.Certificate.Status);
            Assert.Empty(accepted.Decision.Certificate.Body!.PublicationIds);
            Assert.Equal(2, accepted.Decision.Certificate.Body.PhysicalPlanCount);
            var acceptedAction = Assert.Single(accepted.Decision.Actions, x => IsAction(x, "requestAccepted"));
            Assert.Equal("v-1", acceptedAction.GetProperty("payload").GetProperty("vehicleId").GetString());
            Assert.DoesNotContain(accepted.Decision.Actions, x => IsAction(x, "promisePublished"));
            Assert.Null(session.Process(CreateDecisionApplied(1, 1_000, accepted.Decision.DecisionHash.Value)).Response);

            var booking = JsonNode.Parse(CreateTimerBatch(2, 5, 1_100))!;
            var bookingEvent = booking["payload"]!["events"]![0]!;
            bookingEvent["eventType"] = "bookingConfirmed";
            bookingEvent["payload"] = new JsonObject { ["requestId"] = "r-1" };
            var confirmed = ReadDecision(session, Bytes(booking));
            var initial = Assert.Single(confirmed.Decision.Actions, x => IsAction(x, "promisePublished"))
                .GetProperty("payload");
            Assert.Equal(1, initial.GetProperty("promiseVersion").GetInt64());
            Assert.Equal("v-1", initial.GetProperty("promise").GetProperty("vehicleId").GetString());
            Assert.Null(session.Process(CreateDecisionApplied(2, 1_100, confirmed.Decision.DecisionHash.Value)).Response);

            var update = JsonNode.Parse(CreateTimerBatch(3, 6, 1_200))!;
            var travelEvent = events[0]!.DeepClone();
            travelEvent["eventSeq"] = 6;
            var snapshot = travelEvent["payload"]!["snapshot"]!;
            snapshot["version"] = 2;
            snapshot["snapshotHash"] = new string('b', 64);
            snapshot["arcs"]!.AsArray().Add(
                new JsonObject { ["fromNodeId"] = "n-3", ["toNodeId"] = "n-1", ["travelTimeMs"] = 10 });
            update["payload"]!["events"]![0] = travelEvent;
            var moved = ReadDecision(session, Bytes(update));
            Assert.Equal(SolverStatus.Completed, moved.Decision.Solver.Status);
            Assert.Equal(confirmed.Decision.StateAfterHash, moved.Decision.StateBeforeHash);
            var routes = moved.Decision.Actions.Where(x => IsAction(x, "vehiclePlanUpdated"))
                .Select(x => x.GetProperty("payload").GetProperty("vehicleId").GetString());
            Assert.Equal(["v-1", "v-2"], routes);
            var revision = Assert.Single(moved.Decision.Actions, x => IsAction(x, "promisePublished"))
                .GetProperty("payload");
            Assert.Equal("v-2", revision.GetProperty("promise").GetProperty("vehicleId").GetString());
            Assert.Equal(2, revision.GetProperty("promiseVersion").GetInt64());
            Assert.Equal(CertificateStatus.Produced, moved.Decision.Certificate.Status);
            var certificate = moved.Decision.Certificate.Body!;
            Assert.True(certificate.NormalOperation);
            Assert.Equal(moved.Decision.StateBeforeHash, certificate.InputStateHash);
            Assert.Equal(moved.Decision.StateAfterHash, certificate.ProposedStateHash);
            Assert.Equal([revision.GetProperty("publicationId").GetString()!], certificate.PublicationIds);
            Assert.Equal(1, certificate.PromiseCount);
            Assert.Empty(certificate.Witnesses);
            Assert.Equal(1, revision.GetProperty("budgetAfter").GetProperty("vehicleSwitchCount").GetInt64());
            Assert.Equal(moved.Frame, ReadDecision(session, Bytes(update)).Frame);
            var pendingCheckpoint = session.Process(CreateCheckpointRequest());
            Assert.Equal("INVALID_SESSION_STATE", pendingCheckpoint.Response?.Payload.GetProperty("code").GetString());

            var following = CreateTimerBatch(4, 7, 1_200);
            Assert.Equal("error", session.Process(following).Response?.MessageType.Value);
            Assert.Equal(2, session.AppliedEpoch);
            Assert.Null(session.Process(CreateDecisionApplied(3, 1_200, moved.Decision.DecisionHash.Value)).Response);
            var checkpoint = ReadCheckpoint(session);
            Assert.Equal(moved.Decision.StateAfterHash, checkpoint.Content.StateHash);
            Assert.Equal(moved.Decision.DecisionHash, checkpoint.Content.PreviousDecisionHash);

            Assert.Equal(3, checkpoint.Content.AppliedEpoch);
            Assert.Equal(7, checkpoint.Content.NextEventSequence);

            var next = ReadDecision(session, following);
            Assert.Equal(moved.Decision.StateAfterHash, next.Decision.StateBeforeHash);
            Assert.DoesNotContain(next.Decision.Actions, x => IsAction(x, "promisePublished"));

            var invalid = JsonNode.Parse(moved.Frame)!["payload"]!;
            var publication = invalid["actions"]!.AsArray()
                .Single(x => x!["decisionType"]!.GetValue<string>() == "promisePublished")!;
            publication["payload"]!.AsObject().Remove("budgetAfter");
            Assert.False(DecisionPayloadCodec.Decode(JsonSerializer.SerializeToElement(invalid)).IsSuccess);
            return [accepted.Frame, confirmed.Frame, moved.Frame, next.Frame];
        }

        Assert.Equal(Trace(), Trace());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void C1_requires_the_bound_manifest_configuration(bool loadConfiguration)
    {
        var configuration = C1RunnerConfiguration.Decode(
            ReadFixture("runner/ridebound-hard-vector.config.json"));
        var session = CreateC1Session(loadConfiguration ? configuration : null);
        var initialize = CreateC1Initialize(configuration);
        if (loadConfiguration)
        {
            initialize["payload"]!["manifest"]!["policyConfigurationHash"] = new string('f', 64);
        }

        var result = session.Process(Bytes(initialize));
        Assert.Equal("IDENTITY_MISMATCH", result.Response?.Payload.GetProperty("code").GetString());
        Assert.Equal(0, session.AppliedEpoch);
    }

    [Fact]
    public void C1_rejects_an_unknown_rider_policy_before_reduction()
    {
        var configuration = C1RunnerConfiguration.Decode(
            ReadFixture("runner/ridebound-hard-vector.config.json"));
        var session = CreateC1Session(configuration);
        Assert.Equal("initialized", session.Process(Bytes(CreateC1Initialize(configuration))).Response?.MessageType.Value);
        var original = ReadFixture("wp2/valid-bootstrap-event-batch.json");
        var invalid = JsonNode.Parse(original)!;
        invalid["payload"]!["events"]![1]!["payload"]!["request"]!["commitmentPolicyId"] = "absent-policy";
        var result = session.Process(Bytes(invalid));
        Assert.Equal("SCHEMA_VALIDATION_FAILED", result.Response?.Payload.GetProperty("code").GetString());
        Assert.Equal(0, session.AppliedEpoch);
        Assert.Equal(SolverStatus.Completed, ReadDecision(session, original).Decision.Solver.Status);
    }

    [Fact]
    public void Restore_message_is_rejected_without_changing_the_checkpoint()
    {
        var session = CreateInitializedOnlineSession();
        var checkpoint = ReadCheckpoint(session);
        var restore = CheckpointEnvelope(
            "restore", JsonNode.Parse(CheckpointPayloadCodec.Encode(checkpoint))!);

        var rejected = session.Process(restore);

        Assert.Equal("error", rejected.Response?.MessageType.Value);
        Assert.Equal("UNKNOWN_MESSAGE_TYPE", rejected.Response!.Payload.GetProperty("code").GetString());
        Assert.Equal(RunnerSessionStatus.Initialized, session.Status);
        Assert.Equal(checkpoint.CheckpointHash, ReadCheckpoint(session).CheckpointHash);
    }

    private static CheckpointPayload ReadCheckpoint(RunnerSession session)
    {
        var response = ReadStreamedEnvelope(session.Process(CreateCheckpointRequest()));
        Assert.Equal("checkpoint", response.MessageType.Value);
        return DecodeCheckpoint(response.Payload);
    }

    private static CheckpointPayload DecodeCheckpoint(JsonElement payload)
    {
        var content = payload.GetProperty("content");
        var checkpoint = new CheckpointPayload(
            payload.GetProperty("checkpointVersion").GetString()!,
            ReadHash(payload, "checkpointHash"),
            new CheckpointContent(
                ReadHash(content, "manifestHash"),
                ReadHash(content, "stateHash"),
                ReadHash(content, "previousDecisionHash"),
                content.GetProperty("appliedEpoch").GetInt64(),
                content.GetProperty("nextEventSeq").GetInt64(),
                content.GetProperty("simTimeMs").GetInt64(),
                content.GetProperty("onlineState").Clone()));
        Assert.Equal(checkpoint.CheckpointHash, CheckpointPayloadCodec.CalculateHash(checkpoint.Content));
        return checkpoint;
    }

    private static Sha256Hex ReadHash(JsonElement element, string name)
    {
        Assert.True(Sha256Hex.TryCreate(element.GetProperty(name).GetString(), out var hash));
        return hash!;
    }

    private static byte[] CreateCheckpointRequest() =>
        CheckpointEnvelope("checkpoint", new JsonObject());

    private static byte[] CheckpointEnvelope(string type, JsonNode payload) =>
        Bytes(new JsonObject
        {
            ["schemaVersion"] = "1.0.0",
            ["messageType"] = type,
            ["runId"] = "wp2-run-001",
            ["scenarioId"] = "wp2-two-epoch-small",
            ["payload"] = payload,
        });

    private static (DecisionPayload Decision, string Frame) ReadDecision(RunnerSession session, byte[] batch)
    {
        var response = session.Process(batch).Response;
        Assert.True(response?.MessageType.Value == "decision", response?.Payload.GetRawText());
        var decoded = DecisionPayloadCodec.Decode(response!.Payload);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        return (decoded.Value!, Encoding.UTF8.GetString(ProtocolEnvelopeCodec.Encode(response)));
    }

    private static bool IsAction(JsonElement action, string type) =>
        action.GetProperty("decisionType").GetString() == type;

    private static byte[] Bytes(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString());

    private static RunnerSession OpenC1(C1RunnerConfiguration configuration)
    {
        var session = CreateC1Session(configuration);
        var initialized = session.Process(Bytes(CreateC1Initialize(configuration)));
        Assert.Equal("initialized", initialized.Response?.MessageType.Value);
        return session;
    }

    private static void BootstrapAndAcknowledge(RunnerSession session)
    {
        var bootstrap = ReadDecision(session, ReadFixture("wp2/valid-bootstrap-event-batch.json"));
        Assert.Contains(bootstrap.Decision.Actions, value => IsAction(value, "requestAccepted"));
        Assert.Null(session.Process(CreateDecisionApplied(1, 1_000, bootstrap.Decision.DecisionHash.Value)).Response);
    }

    private static RunnerSession CreateC1Session(C1RunnerConfiguration? configuration)
    {
        var session = new RunnerSession(
            RunnerDefaults.CapabilityRequirements, RunnerExecutionMode.OnlineRollingCost, c1Configuration: configuration);
        Assert.Equal("helloAck", session.Process(ReadFixture("hello/valid-hello.json")).Response?.MessageType.Value);
        return session;
    }

    private static JsonNode CreateC1Initialize(C1RunnerConfiguration configuration)
    {
        var initialize = CreateInitialize();
        var manifest = initialize["payload"]!["manifest"]!;
        manifest["policyId"] = C1RunnerConfiguration.PolicyId;
        manifest["policyVersion"] = configuration.PolicyVersion;
        manifest["policyConfigurationHash"] = configuration.ContentHash.Value;
        return initialize;
    }

    private static RunnerSession CreateInitializedOnlineSession()
    {
        var session = CreateNegotiatedSession();
        var initialized = session.Process(
            Encoding.UTF8.GetBytes(CreateInitialize().ToJsonString()));
        Assert.Equal("initialized", initialized.Response?.MessageType.Value);
        return session;
    }

    private static RunnerSession CreateNegotiatedSession()
    {
        var session = new RunnerSession(
            RunnerDefaults.CapabilityRequirements,
            RunnerExecutionMode.OnlineRollingCost);
        var hello = session.Process(ReadFixture("hello/valid-hello.json"));
        Assert.Equal("helloAck", hello.Response?.MessageType.Value);
        return session;
    }

    private static JsonNode CreateInitialize()
    {
        var initialize = JsonNode.Parse(
            ReadFixture("initialize/valid-initialize-run.json"))!;
        initialize["runId"] = "wp2-run-001";
        initialize["scenarioId"] = "wp2-two-epoch-small";
        var manifest = initialize["payload"]!["manifest"]!;
        manifest["travelTimeSnapshotHash"] = new string('a', 64);
        return initialize;
    }

    private static byte[] CreateTimerBatch(
        long epoch,
        long eventSequence,
        long simTime) =>
        Encoding.UTF8.GetBytes(
            $$"""
            {
              "schemaVersion":"1.0.0",
              "messageType":"eventBatch",
              "runId":"wp2-run-001",
              "scenarioId":"wp2-two-epoch-small",
              "epochId":{{epoch}},
              "simTimeMs":{{simTime}},
              "payload":{
                "events":[{
                  "eventSeq":{{eventSequence}},
                  "eventType":"timerTick",
                  "payload":{}
                }]
              }
            }
            """);

    private static byte[] CreateDecisionApplied(
        long epoch,
        long simTime,
        string decisionHash) =>
        Encoding.UTF8.GetBytes(
            $$"""
            {
              "schemaVersion":"1.0.0",
              "messageType":"decisionApplied",
              "runId":"wp2-run-001",
              "scenarioId":"wp2-two-epoch-small",
              "epochId":{{epoch}},
              "simTimeMs":{{simTime}},
              "payload":{"decisionHash":"{{decisionHash}}"}
            }
            """);

    private static byte[] ReadFixture(string path) =>
        Encoding.UTF8.GetBytes(FixtureLoader.ReadUtf8(path));
}
