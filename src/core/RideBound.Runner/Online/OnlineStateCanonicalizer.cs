using System.Buffers.Binary;
using System.Security.Cryptography;
using RideBound.Application.State;
using RideBound.Application.Travel;
using RideBound.Domain.Commitments;
using RideBound.Domain.Common;
using RideBound.Domain.Incidents;
using RideBound.Domain.Requests;
using RideBound.Domain.Routes;
using RideBound.Domain.Validation;
using RideBound.Domain.Vehicles;
using RideBound.Runner.StateAudit;
using Sha256Hex = RideBound.Contracts.Protocol.Sha256Hex;

namespace RideBound.Runner.Online;

/// <summary>Writes the online state in canonical JSON for B1 hashing and checkpoints.</summary>
public static class OnlineStateCanonicalizer
{
    private static readonly byte[] DomainPrefix =
        "RideBound.OnlineStateHash.v1\0"u8.ToArray();

    private static readonly byte[] FrameTag = "canonicalOnlineState"u8.ToArray();
    private const int ArrayChunkSize = 128;

    public static byte[] Canonicalize(OnlineState state) => CanonicalizeSegments(state).ToArray();

    internal static CanonicalSegments CanonicalizeSegments(
        OnlineState state, OnlineStateCanonicalCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var builder = new CanonicalSegmentBuilder();
        var root = new CanonicalObject(builder.Glue);
        root.Member("appliedEpoch"u8).Integer(state.Run.AppliedEpoch);

        if (state.Commitments.Histories.Count != 0)
        {
            root.Member("commitmentLedger"u8);
            WriteCommitmentLedger(builder, state.Commitments, cache);
        }

        if (state.Incidents.Breaches.Count != 0
            || state.Incidents.LatePickups.Count != 0)
        {
            root.Member("incidentLedger"u8);
            WriteIncidentLedger(builder, state.Incidents, cache);
        }

        root.Member("nextEventSeq"u8).Integer(state.NextEventSequence);
        root.Member("requests"u8);
        WriteEntityArray(builder, state.Run.Requests.Values.OrderBy(
            request => request.Id.Value, StringComparer.Ordinal), WriteRequest, cache);
        root.Member("runId"u8).String(state.Run.Id.Value);
        root.Member("scenarioId"u8).String(state.Run.ScenarioId.Value);

        if (state.Commitments.ShadowAllocations.Count != 0)
        {
            root.Member("shadowAllocations"u8);
            WriteChunkedArray(builder, state.Commitments.ShadowAllocations.OrderBy(
                pair => pair.Key.Value, StringComparer.Ordinal), WriteShadowAllocation);
        }

        root.Member("simulationTimeMs"u8).Integer(state.Run.SimulationTime.Milliseconds);

        if (state.TravelTimes is { } travel)
        {
            root.Member("travelTimes"u8);
            var canonical = cache?.Travel(travel) ?? CanonicalizeTravelTimes(travel);
            foreach (var part in canonical.Parts)
            {
                builder.Fragment(part);
            }
        }

        root.Member("vehicles"u8);
        WriteEntityArray(builder, state.Run.Vehicles.Values.OrderBy(
            vehicle => vehicle.Id.Value, StringComparer.Ordinal), WriteVehicle, cache);
        root.End();
        return builder.Build();
    }

    internal static Sha256Hex HashV1(CanonicalSegments canonical)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(DomainPrefix);
        Span<byte> frame = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)FrameTag.Length);
        hash.AppendData(frame[..sizeof(ushort)]);
        hash.AppendData(FrameTag);
        BinaryPrimitives.WriteUInt64BigEndian(frame, (ulong)canonical.Length);
        hash.AppendData(frame);
        foreach (var part in canonical.Parts)
        {
            hash.AppendData(part.Span);
        }

        Sha256Hex.TryCreate(Convert.ToHexStringLower(hash.GetHashAndReset()), out var result);
        return result!;
    }

    private static void WriteArray<T>(
        CanonicalBuffer buffer, IEnumerable<T> values, Action<CanonicalBuffer, T> write)
    {
        buffer.Byte((byte)'[');
        var first = true;
        foreach (var value in values)
        {
            WriteSeparator(buffer, ref first);
            write(buffer, value);
        }

        buffer.Byte((byte)']');
    }

    // Keep large arrays in bounded fragments without serializing and parsing them again.
    private static void WriteChunkedArray<T>(
        CanonicalSegmentBuilder builder, IEnumerable<T> values, Action<CanonicalBuffer, T> write)
    {
        builder.Glue.Byte((byte)'[');
        var firstChunk = true;
        foreach (var chunk in values.Chunk(ArrayChunkSize))
        {
            WriteSeparator(builder.Glue, ref firstChunk);
            var buffer = new CanonicalBuffer();
            var firstValue = true;
            foreach (var value in chunk)
            {
                WriteSeparator(buffer, ref firstValue);
                write(buffer, value);
            }

            builder.Fragment(buffer.WrittenMemory.ToArray());
        }

        builder.Glue.Byte((byte)']');
    }

    private static void WriteSeparator(CanonicalBuffer buffer, ref bool first)
    {
        if (!first)
        {
            buffer.Byte((byte)',');
        }

        first = false;
    }

    private static void WriteEntityArray<T>(
        CanonicalSegmentBuilder builder,
        IEnumerable<T> values,
        Action<CanonicalBuffer, T> write,
        OnlineStateCanonicalCache? cache)
        where T : class
    {
        var glue = builder.Glue;
        if (cache is null)
        {
            WriteArray(glue, values, write);
            return;
        }

        glue.Byte((byte)'[');
        var first = true;
        foreach (var value in values)
        {
            WriteSeparator(glue, ref first);
            builder.Fragment(cache.Entity(value, write));
        }

        glue.Byte((byte)']');
    }

    private static void WriteCommitmentLedger(
        CanonicalSegmentBuilder builder, CommitmentLedger ledger, OnlineStateCanonicalCache? cache)
    {
        var glue = builder.Glue;
        glue.Byte((byte)'[');
        var first = true;
        foreach (var history in ledger.Histories.Values.OrderBy(
                     value => value.RequestId.Value, StringComparer.Ordinal))
        {
            WriteSeparator(glue, ref first);
            var item = new CanonicalObject(glue);
            item.Member("entries"u8);
            WriteEntityArray(builder, history.Entries, WriteLedgerEntry, cache);
            item.Member("requestId"u8).String(history.RequestId.Value);
            item.End();
        }

        glue.Byte((byte)']');
    }

    private static void WriteIncidentLedger(
        CanonicalSegmentBuilder builder, OperationalIncidentLedger ledger, OnlineStateCanonicalCache? cache)
    {
        var item = new CanonicalObject(builder.Glue);
        item.Member("breaches"u8);
        WriteEntityArray(builder, ledger.Breaches, WriteBreach, cache);
        // Keep the empty array in canonical v1 frames.
        item.Member("incidents"u8).Raw("[]"u8);

        if (ledger.LatePickups.Count != 0)
        {
            item.Member("latePickups"u8);
            WriteChunkedArray(builder, ledger.LatePickups, WriteLatePickup);
        }

        item.End();
    }

    internal static CanonicalSegments CanonicalizeTravelTimes(TravelTimeSnapshot travel)
    {
        var builder = new CanonicalSegmentBuilder();
        var item = new CanonicalObject(builder.Glue);
        item.Member("arcs"u8);
        var arcs = travel.TravelTimes
            .OrderBy(arc => arc.Key.FromNodeId.Value, StringComparer.Ordinal)
            .ThenBy(arc => arc.Key.ToNodeId.Value, StringComparer.Ordinal);
        WriteChunkedArray(builder, arcs, WriteArc);
        item.Member("snapshotHash"u8).String(travel.SnapshotHash);
        item.Member("version"u8).Integer(travel.Version);
        item.End();
        return builder.Build();
    }

    private static void WriteArc(CanonicalBuffer buffer, KeyValuePair<TravelArc, Duration> arc)
    {
        var item = new CanonicalObject(buffer);
        item.Member("fromNodeId"u8).String(arc.Key.FromNodeId.Value);
        item.Member("toNodeId"u8).String(arc.Key.ToNodeId.Value);
        item.Member("travelTimeMs"u8).Integer(arc.Value.Milliseconds);
        item.End();
    }

    private static void WriteShadowAllocation(
        CanonicalBuffer buffer, KeyValuePair<RequestId, ShadowAllocation> pair)
    {
        var item = new CanonicalObject(buffer);
        item.Member("class"u8).String(pair.Value.Class switch
        {
            ShadowAllocationClass.Guaranteed => "guaranteed",
            ShadowAllocationClass.Allowed => "allowed",
            _ => throw new InvalidOperationException("Unknown commitment allocation class."),
        });
        item.Member("requestId"u8).String(pair.Key.Value);
        item.Member("score"u8).String(pair.Value.Score);
        item.End();
    }

    private static void WriteVehicle(CanonicalBuffer buffer, VehicleState vehicle)
    {
        var item = new CanonicalObject(buffer);
        WriteRequestSet(item.Member("acceptedRequestIds"u8), vehicle.AcceptedRequestIds);
        item.Member("capacity"u8).Integer(vehicle.Capacity);
        item.Member("lastObservedEpoch"u8).Integer(vehicle.LastObservedEpoch);
        item.Member("occupiedSeats"u8).Integer(vehicle.OccupiedSeats);
        WriteRequestSet(item.Member("onboardRequestIds"u8), vehicle.OnboardRequestIds);
        WritePosition(item.Member("position"u8), vehicle.Position);
        WriteRoute(item.Member("route"u8), vehicle.Route);
        item.Member("vehicleId"u8).String(vehicle.Id.Value);
        item.End();
    }

    private static void WriteRequest(CanonicalBuffer buffer, RideRequest request)
    {
        var item = new CanonicalObject(buffer);

        if (request.ActualPickupTime is SimTime pickupTime)
        {
            item.Member("actualPickupTimeMs"u8).Integer(pickupTime.Milliseconds);
        }

        item.Member("arrivalTimeMs"u8).Integer(request.ArrivalTime.Milliseconds);

        if (request.AssignedVehicleId is VehicleId vehicleId)
        {
            item.Member("assignedVehicleId"u8).String(vehicleId.Value);
        }

        item.Member("commitmentPolicyId"u8).String(request.CommitmentPolicyId);
        item.Member("destinationNodeId"u8).String(request.DestinationNodeId.Value);
        item.Member("earliestPickupMs"u8).Integer(request.EarliestPickup.Milliseconds);
        item.Member("latestPickupMs"u8).Integer(request.LatestPickup.Milliseconds);
        item.Member("lifecycle"u8).String(ToProtocolValue(request.Lifecycle));
        item.Member("maxRideTimeMs"u8).Integer(request.MaxRideTime.Milliseconds);
        item.Member("originNodeId"u8).String(request.OriginNodeId.Value);
        item.Member("partySize"u8).Integer(request.PartySize);
        item.Member("requestId"u8).String(request.Id.Value);
        item.Member("serviceClass"u8).String(request.ServiceClass);
        item.End();
    }

    private static void WritePosition(CanonicalBuffer buffer, VehiclePosition position)
    {
        var item = new CanonicalObject(buffer);

        switch (position)
        {
            case NodePosition node:
                item.Member("kind"u8).String("node");
                item.Member("nodeId"u8).String(node.NodeId.Value);
                break;
            case EdgeProgressPosition edge:
                item.Member("edgeId"u8).String(edge.EdgeId);
                item.Member("fromNodeId"u8).String(edge.FromNodeId.Value);
                item.Member("kind"u8).String("edgeProgress");
                item.Member("progressPermille"u8).Integer(edge.ProgressPermille);
                item.Member("toNodeId"u8).String(edge.ToNodeId.Value);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(position));
        }

        item.End();
    }

    private static void WriteRoute(CanonicalBuffer buffer, RoutePlan route)
    {
        var item = new CanonicalObject(buffer);
        item.Member("executedStopCount"u8).Integer(route.ExecutedStopCount);
        WriteArray(item.Member("frozenPrefix"u8), route.FrozenPrefix, WriteStop);
        WriteArray(item.Member("mutableSuffix"u8), route.MutableSuffix, WriteStop);
        item.Member("planVersion"u8).Integer(route.Version.Value);
        item.End();
    }

    private static void WriteStop(CanonicalBuffer buffer, RouteStop stop)
    {
        var item = new CanonicalObject(buffer);
        item.Member("kind"u8).String(StopKind(stop.Kind));
        item.Member("nodeId"u8).String(stop.NodeId.Value);
        if (stop.RequestId is RequestId requestId)
        {
            item.Member("requestId"u8).String(requestId.Value);
        }

        item.Member("serviceDurationMs"u8).Integer(stop.ServiceDuration.Milliseconds);
        item.Member("stopId"u8).String(stop.StopId.Value);
        item.End();
    }

    private static void WriteRequestSet(CanonicalBuffer buffer, IEnumerable<RequestId> values) =>
        WriteArray(buffer, values.Select(value => value.Value).Order(StringComparer.Ordinal), WriteIdentifier);

    private static void WriteIdentifier(CanonicalBuffer buffer, string value) => buffer.String(value);

    private static void WriteLedgerEntry(CanonicalBuffer buffer, CommitmentLedgerEntry entry)
    {
        var item = new CanonicalObject(buffer);
        WriteVector(item.Member("budgetAfter"u8), entry.BudgetAfter);
        WriteVector(item.Member("budgetBefore"u8), entry.BudgetBefore);
        WriteVector(item.Member("decisionDelta"u8), entry.Deltas.DecisionInduced);
        WriteVector(item.Member("exogenousDelta"u8), entry.Deltas.Exogenous);
        WritePromiseProjection(item.Member("exogenousProjection"u8), entry.ExogenousProjection);
        item.Member("kind"u8).String(entry.Kind == CommitmentLedgerEntryKind.InitialPromise
            ? "initialPromise"
            : "revision");
        if (entry.PreviousPromise is { } previous)
        {
            WritePublishedPromise(item.Member("previousPromise"u8), previous);
        }

        item.Member("publicationId"u8).String(entry.PublicationId);
        WritePublishedPromise(item.Member("publishedPromise"u8), entry.PublishedPromise);
        item.Member("reasonCode"u8).String(entry.ReasonCode);
        item.Member("sourceEventSeq"u8).Integer(entry.SourceEventSequence);
        WriteVector(item.Member("visibleDelta"u8), entry.Deltas.Visible);
        item.End();
    }

    private static void WriteLatePickup(CanonicalBuffer buffer, ObservedLatePickup late)
    {
        var item = new CanonicalObject(buffer);
        item.Member("actualPickupMs"u8).Integer(late.ActualPickup.Milliseconds);
        item.Member("latestPickupMs"u8).Integer(late.LatestPickup.Milliseconds);
        item.Member("recordedEpoch"u8).Integer(late.RecordedEpoch);
        item.Member("requestId"u8).String(late.RequestId.Value);
        item.Member("sourceEventSeq"u8).Integer(late.SourceEventSequence);
        item.Member("vehicleId"u8).String(late.VehicleId.Value);
        item.End();
    }

    private static void WriteBreach(CanonicalBuffer buffer, CommitmentBreachRecord breach)
    {
        var item = new CanonicalObject(buffer);
        WriteVector(item.Member("attemptedBudgetAfter"u8), breach.AttemptedBudgetAfter);
        item.Member("breachId"u8).String(breach.BreachId);
        WriteVector(item.Member("budgetBefore"u8), breach.BudgetBefore);
        WriteDeltas(item.Member("deltas"u8), breach.Deltas);
        WritePromiseProjection(item.Member("exogenousProjection"u8), breach.ExogenousProjection);

        item.Member("kind"u8).String("exogenousServiceQuality");

        item.Member("normalOperation"u8).Boolean(breach.NormalOperation);
        WritePublishedPromise(item.Member("previousPromise"u8), breach.PreviousPromise);
        item.Member("recordedAtMs"u8).Integer(breach.RecordedAt.Milliseconds);
        item.Member("recordedEpoch"u8).Integer(breach.RecordedEpoch);
        item.Member("requestId"u8).String(breach.RequestId.Value);
        WritePromiseProjection(item.Member("safetyProjection"u8), breach.SafetyProjection);

        WriteArray(item.Member("serviceQualityWitnesses"u8), breach.ServiceQualityWitnesses, WriteServiceQualityWitness);
        item.Member("sourceEventSeq"u8).Integer(breach.SourceEventSequence);
        WriteArray(item.Member("witnessCodes"u8), breach.WitnessCodes.Order(StringComparer.Ordinal), WriteIdentifier);
        item.End();
    }

    private static void WriteServiceQualityWitness(CanonicalBuffer buffer, ServiceQualityBreach witness)
    {
        var item = new CanonicalObject(buffer);
        item.Member("code"u8).String(witness.Code);
        item.Member("contractualMilliseconds"u8).Integer(witness.ContractualMilliseconds);
        item.Member("dimension"u8).String(witness.Dimension);
        item.Member("exogenousMilliseconds"u8).Integer(witness.ExogenousMilliseconds);
        item.Member("requestId"u8).String(witness.RequestId.Value);
        item.End();
    }

    private static void WriteDeltas(CanonicalBuffer buffer, ThreeWayPromiseDelta deltas)
    {
        var item = new CanonicalObject(buffer);
        WriteVector(item.Member("decisionInduced"u8), deltas.DecisionInduced);
        WriteVector(item.Member("exogenous"u8), deltas.Exogenous);
        WriteVector(item.Member("visible"u8), deltas.Visible);
        item.End();
    }

    private static void WritePublishedPromise(CanonicalBuffer buffer, PublishedPromise promise)
    {
        var item = new CanonicalObject(buffer);
        WritePromiseProjection(item.Member("projection"u8), promise.Projection);
        item.Member("publishedAtMs"u8).Integer(promise.PublishedAt.Milliseconds);
        item.Member("publishedEpoch"u8).Integer(promise.PublishedEpoch);
        item.Member("version"u8).Integer(promise.Version.Value);
        item.End();
    }

    private static void WritePromiseProjection(CanonicalBuffer buffer, PromiseProjection promise)
    {
        var item = new CanonicalObject(buffer);
        item.Member("dropEtaMs"u8).Integer(promise.DropEta.Milliseconds);
        item.Member("dropNodeId"u8).String(promise.DropNodeId.Value);
        item.Member("dropStopId"u8).String(promise.DropStopId.Value);
        item.Member("pickupEtaMs"u8).Integer(promise.PickupEta.Milliseconds);
        item.Member("pickupNodeId"u8).String(promise.PickupNodeId.Value);
        item.Member("pickupStopId"u8).String(promise.PickupStopId.Value);
        item.Member("requestId"u8).String(promise.RequestId.Value);
        WriteArray(item.Member("serviceOrder"u8), promise.ServiceOrder, WriteServiceToken);
        item.Member("vehicleId"u8).String(promise.VehicleId.Value);
        item.End();
    }

    private static void WriteServiceToken(CanonicalBuffer buffer, PromiseServiceToken token)
    {
        var item = new CanonicalObject(buffer);
        item.Member("kind"u8).String(StopKind(token.Kind));
        if (token.RequestId is RequestId requestId)
        {
            item.Member("requestId"u8).String(requestId.Value);
        }

        item.Member("stopId"u8).String(token.StopId.Value);
        item.End();
    }

    private static void WriteVector(CanonicalBuffer buffer, CommitmentVector value)
    {
        var item = new CanonicalObject(buffer);
        item.Member("dropEtaTotalMs"u8).Integer(value.DropEtaTotalMs);
        item.Member("dropStopSwitchCount"u8).Integer(value.DropStopSwitchCount);
        item.Member("pickupEtaTotalMs"u8).Integer(value.PickupEtaTotalMs);
        item.Member("pickupStopSwitchCount"u8).Integer(value.PickupStopSwitchCount);
        item.Member("vehicleSwitchCount"u8).Integer(value.VehicleSwitchCount);
        item.End();
    }

    private static string StopKind(RouteStopKind kind) => kind switch
    {
        RouteStopKind.Waypoint => "waypoint",
        RouteStopKind.Pickup => "pickup",
        RouteStopKind.DropOff => "dropOff",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string ToProtocolValue(RequestLifecycle lifecycle) =>
        lifecycle switch
        {
            RequestLifecycle.Pending => "pending",
            RequestLifecycle.Accepted => "accepted",
            RequestLifecycle.WaitingPickup => "waitingPickup",
            RequestLifecycle.Onboard => "onboard",
            RequestLifecycle.Completed => "completed",
            RequestLifecycle.Rejected => "rejected",
            RequestLifecycle.CancelledBeforeAcceptance =>
                "cancelledBeforeAcceptance",
            RequestLifecycle.CancelledAfterAcceptance =>
                "cancelledAfterAcceptance",
            _ => throw new ArgumentOutOfRangeException(nameof(lifecycle)),
        };
}
