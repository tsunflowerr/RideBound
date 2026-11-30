using RideBound.Application.Promises;
using RideBound.Domain.Commitments;
using RideBound.Domain.Common;
using RideBound.Domain.Routes;

namespace RideBound.Application.Tests.Promises;

public sealed class PromiseDeltaCalculatorTests
{
    private static readonly RequestId Rider = new("r-1");

    [Fact]
    public void Calculates_eta_and_switch_deltas_against_each_projection()
    {
        var previous = Publish(Project("v-1", "pickup", "drop", 1_000, 2_000));
        var exogenous = Project("v-1", "pickup", "drop", 1_150, 2_100);
        var proposed = Project("v-2", "new-pickup", "new-drop", 1_100, 2_400);

        var deltas = new PromiseDeltaCalculator().Calculate(previous, exogenous, proposed);

        Assert.Equal(new CommitmentVector(150, 100, 0, 0, 0), deltas.Exogenous);
        Assert.Equal(new CommitmentVector(50, 300, 1, 1, 1), deltas.DecisionInduced);
        Assert.Equal(new CommitmentVector(100, 400, 1, 1, 1), deltas.Visible);
    }

    [Fact]
    public void Adding_a_stop_before_pickup_does_not_charge_the_rider()
    {
        var projection = Project("v-1", "pickup", "drop", 1_000, 2_000);
        var addedStop = new PromiseServiceToken(new StopId("extra"), new RequestId("r-2"), RouteStopKind.Pickup);
        var proposed = Project("v-1", "pickup", "drop", 1_000, 2_000, addedStop);

        var deltas = new PromiseDeltaCalculator().Calculate(Publish(projection), projection, proposed);

        Assert.Equal(CommitmentVector.Zero, deltas.DecisionInduced);
        Assert.Equal(CommitmentVector.Zero, deltas.Visible);
    }

    private static PublishedPromise Publish(PromiseProjection projection) =>
        new(new PromiseVersion(1), 1, new SimTime(0), projection);

    private static PromiseProjection Project(
        string vehicle, string pickup, string drop, long pickupEta, long dropEta,
        params PromiseServiceToken[] prefix)
    {
        var pickupStop = new StopId(pickup);
        var dropStop = new StopId(drop);
        return new PromiseProjection(
            Rider, new VehicleId(vehicle), pickupStop, new NodeId("node-pickup"),
            dropStop, new NodeId("node-drop"), new SimTime(pickupEta), new SimTime(dropEta),
            [
                .. prefix,
                new PromiseServiceToken(pickupStop, Rider, RouteStopKind.Pickup),
                new PromiseServiceToken(dropStop, Rider, RouteStopKind.DropOff),
            ]);
    }
}
