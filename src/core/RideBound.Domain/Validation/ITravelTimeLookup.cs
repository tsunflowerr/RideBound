using RideBound.Domain.Common;

namespace RideBound.Domain.Validation;

public interface ITravelTimeLookup
{
    bool TryGetTravelTime(
        NodeId fromNodeId,
        NodeId toNodeId,
        out Duration travelTime);

    /// <summary>
    /// Returns the arrival time. The default adds travel time to departure.
    /// <see cref="TravelTimeForecast"/> can integrate the leg across time-of-day bins.
    /// </summary>
    SimTime Arrive(
        SimTime evaluationTime,
        SimTime departure,
        Duration travelTime) =>
        departure + travelTime;
}
