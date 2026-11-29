namespace RideBound.Runner.Protocol;

/// <summary>Writes a segmented NDJSON response.</summary>
public sealed class StreamedResponse
{
    private readonly IReadOnlyList<ReadOnlyMemory<byte>> _parts;

    public StreamedResponse(string messageType, IReadOnlyList<ReadOnlyMemory<byte>> parts)
    {
        ArgumentException.ThrowIfNullOrEmpty(messageType);
        ArgumentNullException.ThrowIfNull(parts);
        MessageType = messageType;
        _parts = parts;
    }

    public string MessageType { get; }

    public async ValueTask WriteToAsync(Stream stream, CancellationToken cancellationToken)
    {
        foreach (var part in _parts)
        {
            await stream.WriteAsync(part, cancellationToken).ConfigureAwait(false);
        }
    }
}
