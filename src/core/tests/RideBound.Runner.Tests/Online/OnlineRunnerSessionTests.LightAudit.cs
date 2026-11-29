using System.Text.Json.Nodes;
using RideBound.Contracts.Protocol;
using RideBound.Contracts.Serialization;
using RideBound.Runner.Configuration;

namespace RideBound.Runner.Tests.Online;

public sealed partial class OnlineRunnerSessionTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("light-v1")]
    public void C1_uses_light_audit_with_or_without_the_explicit_setting(string? auditHash)
    {
        var configuration = ReadAuditConfiguration(auditHash);
        if (auditHash is not null)
        {
            Assert.NotEqual(ReadAuditConfiguration(null).ContentHash, configuration.ContentHash);
        }

        var session = OpenC1(configuration);
        var before = ReadCheckpoint(session).Content;
        var bootstrap = ReadFixture("wp2/valid-bootstrap-event-batch.json");
        var decision = ReadDecision(session, bootstrap).Decision;

        var input = new JsonObject
        {
            ["eventBatch"] = JsonNode.Parse(bootstrap),
            ["stateIdentityBefore"] = new JsonObject
            {
                ["epochId"] = before.AppliedEpoch,
                ["nextEventSeq"] = before.NextEventSequence,
                ["simTimeMs"] = before.SimulationTimeMs,
                ["stateHash"] = before.StateHash.Value,
            },
        };
        var canonicalInput = CanonicalJson.Canonicalize(Bytes(input));
        var canonicalDecision = CanonicalJson.Canonicalize(DecisionPayloadCodec.Encode(decision, hashProjection: true));
        var expected = ProtocolHash.CalculateDecisionHashLight(
            before.PreviousDecisionHash, before.ManifestHash, configuration.PolicyVersion, [canonicalInput], canonicalDecision);

        Assert.Equal(expected, decision.DecisionHash);
        Assert.Equal(before.StateHash, decision.StateBeforeHash);
        Assert.Equal(decision.StateAfterHash, decision.Certificate.Body!.ProposedStateHash);
        Assert.Equal(AuditStateIdentity(1, 4, 1_000), decision.StateAfterHash);
    }

    [Fact]
    public void Light_audit_checkpoint_preserves_the_ledger_and_decision_chain()
    {
        var configuration = ReadAuditConfiguration("light-v1");
        var live = OpenC1(configuration);
        _ = BootstrapForServiceQuality(live);
        _ = ConfirmServiceQualityBooking(live);
        var checkpoint = ReadCheckpoint(live);
        Assert.Equal(AuditStateIdentity(2, 5, 1_100), checkpoint.Content.StateHash);
        Assert.Single(checkpoint.Content.OnlineState.GetProperty("commitmentLedger").EnumerateArray());

        var next = CreateTimerBatch(3, 5, 1_200);
        var decision = ReadDecision(live, next);
        Assert.Equal(decision.Frame, ReadDecision(live, next).Frame);
        Assert.Equal(checkpoint.Content.PreviousDecisionHash, decision.Decision.PreviousDecisionHash);
        Assert.Equal(AuditStateIdentity(3, 6, 1_200), decision.Decision.StateAfterHash);
        AcknowledgeServiceQualityDecision(live, decision.Decision, 3, 1_200);
        Assert.Equal(decision.Decision.DecisionHash, ReadCheckpoint(live).Content.PreviousDecisionHash);
    }

    [Theory]
    [InlineData("full-v1")]
    [InlineData("light-v2")]
    public void C1_rejects_unsupported_audit_hash_modes(string mode)
    {
        var error = Assert.Throws<InvalidDataException>(() => ReadAuditConfiguration(mode));
        Assert.Equal("auditHash must be light-v1.", error.Message);
    }

    private static C1RunnerConfiguration ReadAuditConfiguration(string? auditHash)
    {
        if (auditHash is null)
        {
            return ReadServiceQualityConfiguration();
        }

        var root = JsonNode.Parse(ReadFixture("runner/ridebound-hard-vector.config.json"))!;
        root["auditHash"] = auditHash;
        return C1RunnerConfiguration.Decode(Bytes(root));
    }

    private static Sha256Hex AuditStateIdentity(long epoch, long nextSequence, long time)
    {
        Assert.True(EpochId.TryCreate(epoch, out var epochId));
        Assert.True(EventSequence.TryCreate(nextSequence, out var sequence));
        Assert.True(SimulationTimeMilliseconds.TryCreate(time, out var simTime));
        return ProtocolHash.CalculateStateIdentityHash(epochId, sequence, simTime);
    }
}
