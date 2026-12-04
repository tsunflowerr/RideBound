using RideBound.Domain.Common;

namespace RideBound.Domain.Validation;

public interface ITravelTimeLookup
{
    bool TryGetTravelTime(
        NodeId fromNodeId,
        NodeId toNodeId,
        out Duration travelTime);

    /// <summary>Defaults to departure plus travel time. Forecast lookups can integrate across bins.</summary>
    SimTime Arrive(
        SimTime evaluationTime,
        SimTime departure,
        Duration travelTime) =>
        departure + travelTime;
}
