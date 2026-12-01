using System.Runtime.CompilerServices;
using RideBound.Application.State;
using RideBound.Application.Travel;
using RideBound.Runner.Online;

namespace RideBound.Runner.StateAudit;

/// <summary>Reuses canonical fragments by immutable object identity within a Runner session.</summary>
internal sealed class OnlineStateCanonicalCache
{
    private readonly ConditionalWeakTable<OnlineState, CanonicalSegments> _states = new();
    private readonly ConditionalWeakTable<TravelTimeSnapshot, CanonicalSegments> _travel = new();
    private readonly ConditionalWeakTable<object, byte[]> _entities = new();

    public CanonicalSegments State(OnlineState state) =>
        _states.GetValue(state, value => OnlineStateCanonicalizer.CanonicalizeSegments(value, this));

    public CanonicalSegments Travel(TravelTimeSnapshot snapshot) =>
        _travel.GetValue(snapshot, OnlineStateCanonicalizer.CanonicalizeTravelTimes);

    // Each entity type has one projection, cached only while the entity is alive.
    public ReadOnlyMemory<byte> Entity<T>(T item, Action<CanonicalBuffer, T> write)
        where T : class
    {
        if (_entities.TryGetValue(item, out var canonical))
        {
            return canonical;
        }

        return _entities.GetValue(item, key =>
        {
            var buffer = new CanonicalBuffer(256);
            write(buffer, (T)key);
            return buffer.WrittenMemory.ToArray();
        });
    }
}
