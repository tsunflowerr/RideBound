using System.Security.Cryptography;
using System.Text.Json.Nodes;
using RideBound.Contracts.Protocol;
using RideBound.Contracts.Serialization;
using RideBound.Runner.Configuration;

namespace RideBound.Runner.Tests.Online;

public sealed partial class OnlineRunnerSessionTests
{
    [Fact]
    public void Split_c1_configuration_binds_both_files_and_canonicalizes_formatting()
    {
        var (commitment, dispatch) = SplitC1Configuration(ReadFixture("runner/ridebound-hard-vector.config.json"));
        var commitmentBytes = Bytes(commitment);
        var dispatchBytes = Bytes(dispatch);
        var configured = C1RunnerConfiguration.DecodeSeparated(commitmentBytes, dispatchBytes);
        var expected = Wp4PolicyConfigurationBinding.Calculate(HashConfiguration(commitmentBytes), HashConfiguration(dispatchBytes));

        Assert.Equal(expected, configured.ContentHash);
        var formatted = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(dispatch,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        Assert.Equal(expected, C1RunnerConfiguration.DecodeSeparated(commitmentBytes, formatted).ContentHash);

        commitment["policies"]![0]!["limits"]![1]!["hardLimit"] = 601;
        var changedPolicy = C1RunnerConfiguration.DecodeSeparated(Bytes(commitment), dispatchBytes);
        Assert.NotEqual(expected, changedPolicy.ContentHash);

        dispatch["auditHash"] = "light-v1";
        var changedDispatch = C1RunnerConfiguration.DecodeSeparated(commitmentBytes, Bytes(dispatch));
        Assert.NotEqual(expected, changedDispatch.ContentHash);

        var wrongManifest = CreateC1Session(changedDispatch).Process(Bytes(CreateC1Initialize(configured))).Response;
        Assert.Equal("error", wrongManifest?.MessageType.Value);
        Assert.Equal("initialized",
            CreateC1Session(configured).Process(Bytes(CreateC1Initialize(configured))).Response?.MessageType.Value);
    }

    [Fact]
    public void Split_c1_configuration_rejects_unknown_fields_and_requires_each_version()
    {
        var (commitment, dispatch) = SplitC1Configuration(ReadFixture("runner/ridebound-hard-vector.config.json"));
        commitment["configurationVersion"] = "2.0.0";
        Assert.Throws<InvalidDataException>(() => C1RunnerConfiguration.DecodeSeparated(Bytes(commitment), Bytes(dispatch)));
        commitment["configurationVersion"] = "1.0.0";

        dispatch["policies"] = commitment["policies"]!.DeepClone();
        var error = Assert.Throws<InvalidDataException>(
            () => C1RunnerConfiguration.DecodeSeparated(Bytes(commitment), Bytes(dispatch)));
        Assert.Equal("Unknown field 'policies' in dispatch.", error.Message);
        dispatch.Remove("policies");

        commitment.Remove("policies");
        error = Assert.Throws<InvalidDataException>(
            () => C1RunnerConfiguration.DecodeSeparated(Bytes(commitment), Bytes(dispatch)));
        Assert.Equal("Missing field 'policies' in commitment.", error.Message);
    }

    [Theory]
    [InlineData("finalConfirmationLocks", "dropStop")]
    [InlineData("finalConfirmationLocks", "dropEta")]
    [InlineData("ratchetLocks", "dropEta")]
    public void C1_configuration_rejects_retired_drop_off_locks(string field, string lockName)
    {
        var configuration = JsonNode.Parse(ReadFixture("runner/ridebound-hard-vector.config.json"))!;
        configuration["policies"]![0]![field] = new JsonArray(JsonValue.Create(lockName));

        var error = Assert.Throws<InvalidDataException>(() => C1RunnerConfiguration.Decode(Bytes(configuration)));

        Assert.Contains("Unknown promise lock", error.Message);
    }

    [Fact]
    public void C1_configuration_rejects_the_retired_stop_distance_table_in_both_forms()
    {
        var fixture = ReadFixture("runner/ridebound-hard-vector.config.json");
        var combined = JsonNode.Parse(fixture)!.AsObject();
        combined["stopDistances"] = new JsonArray();
        var combinedError = Assert.Throws<InvalidDataException>(() => C1RunnerConfiguration.Decode(Bytes(combined)));
        Assert.Contains("Unknown field 'stopDistances'", combinedError.Message);

        var (commitment, dispatch) = SplitC1Configuration(fixture);
        commitment["stopDistances"] = new JsonArray();
        var splitError = Assert.Throws<InvalidDataException>(
            () => C1RunnerConfiguration.DecodeSeparated(Bytes(commitment), Bytes(dispatch)));
        Assert.Equal("Unknown field 'stopDistances' in commitment.", splitError.Message);
    }

    [Fact]
    public void C1_configuration_rejects_the_retired_material_revision_rule()
    {
        var configuration = JsonNode.Parse(ReadFixture("runner/ridebound-hard-vector.config.json"))!;
        configuration["policies"]![0]!["materialRevisionRule"] = new JsonObject { ["rawEtaThresholdMs"] = 1000 };
        var error = Assert.Throws<InvalidDataException>(() => C1RunnerConfiguration.Decode(Bytes(configuration)));
        Assert.Equal("Unknown field 'materialRevisionRule' in policy.", error.Message);
    }

    [Theory]
    [InlineData("material_eta_revision_count")]
    [InlineData("pickup_stop_relocation_mm")]
    [InlineData("drop_stop_relocation_mm")]
    [InlineData("incumbent_order_inversion_count")]
    [InlineData("pre_pickup_inserted_stop_count")]
    public void C1_configuration_rejects_retired_commitment_dimensions(string dimension)
    {
        var configuration = JsonNode.Parse(ReadFixture("runner/ridebound-hard-vector.config.json"))!;
        configuration["policies"]![0]!["limits"]!.AsArray().Add(new JsonObject
        {
            ["dimension"] = dimension,
            ["applicablePhases"] = new JsonArray("waitingPickup"),
        });
        var error = Assert.Throws<InvalidDataException>(() => C1RunnerConfiguration.Decode(Bytes(configuration)));
        Assert.Equal($"Unknown commitment dimension '{dimension}'.", error.Message);
    }

    private static (JsonObject Commitment, JsonObject Dispatch) SplitC1Configuration(byte[] combined)
    {
        var dispatch = JsonNode.Parse(combined)!.AsObject();
        var commitment = new JsonObject
        {
            ["configurationVersion"] = dispatch["configurationVersion"]!.DeepClone(),
            ["policies"] = dispatch["policies"]!.DeepClone(),
        };
        dispatch.Remove("policies");
        return (commitment, dispatch);
    }

    private static Sha256Hex HashConfiguration(byte[] bytes)
    {
        Assert.True(Sha256Hex.TryCreate(
            Convert.ToHexStringLower(SHA256.HashData(CanonicalJson.Canonicalize(bytes))), out var digest));
        return digest!;
    }
}
