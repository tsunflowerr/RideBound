using System.Text.Json;
using System.Text.Json.Nodes;
using RideBound.Contracts.Protocol;
using RideBound.Contracts.Serialization;

namespace RideBound.Contracts.Tests.Protocol;

/// <summary>Checks that streamed checkpoint bytes match the canonical envelope.</summary>
public sealed class CheckpointStreamingHashTests
{
    [Theory]
    [InlineData("""{"appliedEpoch":2,"commitmentLedger":[],"incidentLedger":{}}""")]
    [InlineData("""{"a":"plus+less<amp&quote'tick`","b":"é中😀","c":"esc\"\\\n\t\u0001","d":[1,-2,9007199254740991],"e":true,"f":false}""")]
    [InlineData("""{"onlineState":{},"nested":{"onlineState":[{}]},"x":"\"onlineState\":{}"}""")]
    public void Streamed_hash_equals_the_envelope_path_hash_for_every_split(string stateJson)
    {
        var canonicalState = CanonicalJson.Canonicalize(System.Text.Encoding.UTF8.GetBytes(stateJson));
        using var state = JsonDocument.Parse(canonicalState);
        var content = Content(state.RootElement.Clone());
        var expected = CheckpointPayloadCodec.CalculateHash(content);
        using var empty = JsonDocument.Parse("{}");
        var shell = content with { OnlineState = empty.RootElement.Clone() };
        var random = new Random(canonicalState.Length);

        for (var trial = 0; trial < 50; trial++)
        {
            var parts = RandomSplit(canonicalState, random);

            Assert.Equal(expected, CheckpointPayloadCodec.CalculateHash(shell, parts));
        }
    }

    [Fact]
    public void Shell_split_and_state_rebuild_the_canonical_payload()
    {
        var canonicalState = CanonicalJson.Canonicalize(
            """{"z":"é+","a":[{"onlineState":{}}]}"""u8);
        using var state = JsonDocument.Parse(canonicalState);
        var content = Content(state.RootElement.Clone());
        var hash = CheckpointPayloadCodec.CalculateHash(content);
        var expected = CanonicalJson.Canonicalize(
            CheckpointPayloadCodec.Encode(new CheckpointPayload("1.0.0", hash, content)));
        using var empty = JsonDocument.Parse("{}");
        var shell = content with { OnlineState = empty.RootElement.Clone() };

        var (before, after) = CheckpointPayloadCodec.SplitAtEmptyOnlineState(
            CanonicalJson.Canonicalize(CheckpointPayloadCodec.EncodeShell(hash, shell)));
        var rebuilt = before.ToArray().Concat(canonicalState).Concat(after.ToArray()).ToArray();

        Assert.Equal(expected, rebuilt);
    }

    [Fact]
    public void Shell_requires_an_empty_online_state()
    {
        using var state = JsonDocument.Parse("""{"a":1}""");

        Assert.Throws<ArgumentException>(
            () => CheckpointPayloadCodec.CalculateHash(Content(state.RootElement.Clone()), []));
    }

    [Fact]
    public void Shell_split_ignores_similar_member_names_and_rejects_ambiguity()
    {
        var canonical = """{"prefix\"onlineState":{},"onlineState":{}}"""u8.ToArray();
        var (before, after) = CheckpointPayloadCodec.SplitAtEmptyOnlineState(canonical);
        Assert.Equal("""{"prefix\"onlineState":{},"onlineState":"""u8.ToArray(), before.ToArray());
        Assert.Equal("}"u8.ToArray(), after.ToArray());

        Assert.Throws<ArgumentException>(() => CheckpointPayloadCodec.SplitAtEmptyOnlineState(
            """{"nested":{"onlineState":{}},"onlineState":{}}"""u8.ToArray()));
        Assert.Throws<ArgumentException>(() => CheckpointPayloadCodec.SplitAtEmptyOnlineState(
            """{"prefix\"onlineState":{}}"""u8.ToArray()));
    }

    [Fact]
    public void Checkpoint_hash_detects_mutation_of_the_decoded_state()
    {
        using var state = JsonDocument.Parse("""{"appliedEpoch":3,"incidentLedger":{}}""");
        var content = Content(state.RootElement);
        var hash = CheckpointPayloadCodec.CalculateHash(content);
        var encoded = CheckpointPayloadCodec.Encode(new CheckpointPayload("1.0.0", hash, content));
        using var document = JsonDocument.Parse(encoded);

        var decoded = CheckpointPayloadCodec.Decode(document.RootElement);
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Equal(hash, decoded.Value!.CheckpointHash);

        var tampered = JsonNode.Parse(encoded)!;
        tampered["content"]!["nextEventSeq"] = content.NextEventSequence + 1;
        var rejected = CheckpointPayloadCodec.Decode(JsonSerializer.SerializeToElement(tampered));
        Assert.Equal("$.payload.checkpointHash", rejected.Error?.Field);
    }

    [Fact]
    public void Checkpoint_decoder_rejects_an_unknown_version()
    {
        using var state = JsonDocument.Parse("{}");
        var content = Content(state.RootElement);
        var hash = CheckpointPayloadCodec.CalculateHash(content);
        var encoded = CheckpointPayloadCodec.Encode(new CheckpointPayload("1.0.0", hash, content));
        var changed = JsonNode.Parse(encoded)!;
        changed["checkpointVersion"] = "2.0.0";

        var rejected = CheckpointPayloadCodec.Decode(JsonSerializer.SerializeToElement(changed));

        Assert.Equal("$.payload.checkpointVersion", rejected.Error?.Field);
    }

    private static CheckpointContent Content(JsonElement onlineState) =>
        new(
            ProtocolHash.ZeroHash,
            ProtocolHash.ZeroHash,
            ProtocolHash.ZeroHash,
            3,
            11,
            42_000,
            onlineState);

    private static ReadOnlyMemory<byte>[] RandomSplit(byte[] bytes, Random random)
    {
        var parts = new List<ReadOnlyMemory<byte>>();
        var offset = 0;

        while (offset < bytes.Length)
        {
            var length = random.Next(0, Math.Min(7, bytes.Length - offset) + 1);
            parts.Add(bytes.AsMemory(offset, length));
            offset += length;
        }

        return [.. parts];
    }
}
