using RideBound.Domain.Common;
using RideBound.Domain.Requests;

namespace RideBound.Domain.Validation;

/// <summary>Identifies the one waiting rider allowed to move from donor to receiver during validation.</summary>
public sealed record WaitingRiderRelocation(
    RequestId RequestId,
    VehicleId DonorVehicleId,
    VehicleId ReceiverVehicleId)
{
    /// <summary>Returns a relocation when the waiting request differs only by vehicle assignment.</summary>
    public static WaitingRiderRelocation? FromChange(RideRequest current, RideRequest proposed)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(proposed);

        return current.Lifecycle == RequestLifecycle.WaitingPickup
            && current.AssignedVehicleId is VehicleId donor
            && proposed.AssignedVehicleId is VehicleId receiver
            && donor != receiver
            && current.ReassignWaiting(receiver).Value == proposed
                ? new WaitingRiderRelocation(current.Id, donor, receiver)
                : null;
    }
}
