using System.Collections.Frozen;
using RideBound.Domain.Common;

namespace RideBound.Domain.Commitments;

[Flags]
public enum CommitmentPhase
{
    None = 0,
    Accepted = 1,
    WaitingPickup = 2,
    Onboard = 4,
    AllActive = Accepted | WaitingPickup | Onboard,
}

[Flags]
public enum PromiseLock
{
    None = 0,
    Vehicle = 1,
    PickupStop = 2,
    PickupEta = 8,
}

public sealed record CommitmentDimensionLimit
{
    public CommitmentDimensionLimit(
        CommitmentDimension dimension,
        long? hardLimit,
        CommitmentPhase applicablePhases)
    {
        if (!Enum.IsDefined(dimension))
        {
            throw new ArgumentOutOfRangeException(nameof(dimension));
        }

        if (hardLimit is < 0 or > DomainLimits.MaxCanonicalInteger)
        {
            throw new ArgumentOutOfRangeException(nameof(hardLimit));
        }

        if (applicablePhases == CommitmentPhase.None
            || (applicablePhases & ~CommitmentPhase.AllActive) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(applicablePhases));
        }

        Dimension = dimension;
        HardLimit = hardLimit;
        ApplicablePhases = applicablePhases;
    }

    public CommitmentDimension Dimension { get; }

    public long? HardLimit { get; }

    public CommitmentPhase ApplicablePhases { get; }
}

public sealed record MaterialRevisionRule
{
    public MaterialRevisionRule(
        long? rawEtaThresholdMs,
        long? displayBucketWidthMs)
    {
        if (rawEtaThresholdMs is < 1 or > DomainLimits.MaxCanonicalInteger)
        {
            throw new ArgumentOutOfRangeException(nameof(rawEtaThresholdMs));
        }

        if (displayBucketWidthMs is < 1 or > DomainLimits.MaxCanonicalInteger)
        {
            throw new ArgumentOutOfRangeException(nameof(displayBucketWidthMs));
        }

        if (rawEtaThresholdMs is null && displayBucketWidthMs is null)
        {
            throw new ArgumentException(
                "A material revision rule requires a raw threshold or display bucket.");
        }

        RawEtaThresholdMs = rawEtaThresholdMs;
        DisplayBucketWidthMs = displayBucketWidthMs;
    }

    public long? RawEtaThresholdMs { get; }

    public long? DisplayBucketWidthMs { get; }

    public bool IsMaterial(
        SimTime oldPickup,
        SimTime newPickup,
        SimTime oldDrop,
        SimTime newDrop)
    {
        var pickupDelta = AbsoluteDifference(oldPickup, newPickup);
        var dropDelta = AbsoluteDifference(oldDrop, newDrop);
        var thresholdChanged = RawEtaThresholdMs is long threshold
            && (pickupDelta >= threshold || dropDelta >= threshold);
        var bucketChanged = DisplayBucketWidthMs is long bucket
            && (oldPickup.Milliseconds / bucket
                    != newPickup.Milliseconds / bucket
                || oldDrop.Milliseconds / bucket
                    != newDrop.Milliseconds / bucket);

        return thresholdChanged || bucketChanged;
    }

    private static long AbsoluteDifference(SimTime left, SimTime right) =>
        left.Milliseconds >= right.Milliseconds
            ? left.Milliseconds - right.Milliseconds
            : right.Milliseconds - left.Milliseconds;
}

public sealed class CommitmentPolicy
{
    private readonly FrozenDictionary<
        CommitmentDimension,
        CommitmentDimensionLimit> _limits;

    public CommitmentPolicy(
        string policyId,
        IEnumerable<CommitmentDimensionLimit> limits,
        MaterialRevisionRule materialRevisionRule,
        PromiseLock finalConfirmationLocks = PromiseLock.None,
        PromiseLock ratchetLocks = PromiseLock.None,
        int? dropEtaBudgetSlackPermille = null,
        int? dropEtaDeadlineSlackPermille = null,
        bool waitingRiderRelocation = false,
        bool dropEtaShadowAllocation = false)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(materialRevisionRule);
        PolicyId = DomainIdentifier.Require(policyId, nameof(policyId));
        var materialized = limits.ToArray();
        const PromiseLock allLocks =
            PromiseLock.Vehicle
            | PromiseLock.PickupStop
            | PromiseLock.PickupEta;

        if (materialized.Length != CommitmentDimensionVocabulary.Ordered.Count
            || materialized
                .Select(value => value.Dimension)
                .Distinct()
                .Count() != CommitmentDimensionVocabulary.Ordered.Count)
        {
            throw new ArgumentException(
                "A commitment policy must define every dimension exactly once.",
                nameof(limits));
        }

        if ((finalConfirmationLocks & ~allLocks) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(finalConfirmationLocks));
        }

        // Pickup ETA is the only lock with an ordering.
        if ((ratchetLocks & ~PromiseLock.PickupEta) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ratchetLocks),
                "Only the pickup ETA lock can be relaxed to a ratchet.");
        }

        if (dropEtaBudgetSlackPermille is int budgetPermille
            && budgetPermille is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dropEtaBudgetSlackPermille),
                "A slack-proportional budget must be 1 to 1000 permille.");
        }

        if (dropEtaDeadlineSlackPermille is int deadlinePermille
            && deadlinePermille is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dropEtaDeadlineSlackPermille),
                "A slack-proportional deadline must be 1 to 1000 permille.");
        }

        // The slack-proportional budget is the drop_eta_total_ms hard limit of each rider, so a
        // fixed hard limit on the same dimension would leave two limits for one ledger value.
        if (dropEtaBudgetSlackPermille is not null
            && materialized.Single(value => value.Dimension == CommitmentDimension.DropEtaTotalMs)
                .HardLimit is not null)
        {
            throw new ArgumentException(
                "A slack-proportional budget replaces the fixed drop_eta_total_ms hard limit.",
                nameof(dropEtaBudgetSlackPermille));
        }

        // Relocation lifts the vehicle lock of a waiting rider. A final-confirmation vehicle
        // lock, or a zero switch limit while waiting, would forbid every move and leave the
        // flag silently inert, so both are rejected.
        if (waitingRiderRelocation
            && (finalConfirmationLocks & PromiseLock.Vehicle) != 0)
        {
            throw new ArgumentException(
                "Waiting-rider relocation cannot keep a vehicle lock at final confirmation.",
                nameof(waitingRiderRelocation));
        }

        if (waitingRiderRelocation
            && materialized.Single(value => value.Dimension == CommitmentDimension.VehicleSwitchCount)
                is { HardLimit: 0 } switchLimit
            && (switchLimit.ApplicablePhases & CommitmentPhase.WaitingPickup) != 0)
        {
            throw new ArgumentException(
                "Waiting-rider relocation cannot run under a zero vehicle_switch_count limit "
                + "for waiting riders.",
                nameof(waitingRiderRelocation));
        }

        if (dropEtaShadowAllocation
            && !ShadowScalesOneLimit(dropEtaBudgetSlackPermille, dropEtaDeadlineSlackPermille))
        {
            throw new ArgumentException(
                "Shadow allocation scales one 1000-permille slack-proportional budget or deadline.",
                nameof(dropEtaShadowAllocation));
        }

        _limits = materialized.ToFrozenDictionary(value => value.Dimension);
        MaterialRevisionRule = materialRevisionRule;
        FinalConfirmationLocks = finalConfirmationLocks;
        RatchetLocks = ratchetLocks;
        DropEtaBudgetSlackPermille = dropEtaBudgetSlackPermille;
        DropEtaDeadlineSlackPermille = dropEtaDeadlineSlackPermille;
        WaitingRiderRelocation = waitingRiderRelocation;
        DropEtaShadowAllocation = dropEtaShadowAllocation;
    }

    /// <summary>Shadow scales one full-slack limit, either budget or deadline.</summary>
    public static bool ShadowScalesOneLimit(int? budgetSlackPermille, int? deadlineSlackPermille) =>
        (budgetSlackPermille == 1000 && deadlineSlackPermille is null)
        || (deadlineSlackPermille == 1000 && budgetSlackPermille is null);

    /// <summary>
    /// First-promise ride-time slack scaled by permille and rounded away from zero (Elmi et al.).
    /// </summary>
    public static long SlackProportionalLimit(
        PromiseProjection initialPromise,
        Duration maximumRideTime,
        int permille)
    {
        ArgumentNullException.ThrowIfNull(initialPromise);

        if (permille is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(permille));
        }

        // Use double rounding to match the reference calculation.
        var slack = Math.Max(
            0L,
            initialPromise.PickupEta.Milliseconds
                + maximumRideTime.Milliseconds
                - initialPromise.DropEta.Milliseconds);

        return (long)Math.Round(
            permille / 1000.0 * slack,
            MidpointRounding.AwayFromZero);
    }

    /// <summary>Returns the initial promise’s deadline allowance, or null when disabled.</summary>
    public Duration? DeadlineSlackFor(
        PromiseProjection? initialPromise,
        Duration maximumRideTime,
        ShadowAllocation? shadowAllocation = null)
    {
        if (DropEtaDeadlineSlackPermille is not int permille)
        {
            return null;
        }

        if (initialPromise is null)
        {
            throw new ArgumentException(
                "A slack-proportional deadline requires the initial promise.",
                nameof(initialPromise));
        }

        return IsGuaranteed(shadowAllocation)
            ? new Duration(0)
            : new Duration(SlackProportionalLimit(initialPromise, maximumRideTime, permille));
    }

    /// <summary>Returns the rider-specific drop ETA budget, or null for a fixed limit.</summary>
    public long? DropEtaTotalLimitFor(
        PromiseProjection? initialPromise,
        Duration maximumRideTime,
        ShadowAllocation? shadowAllocation = null)
    {
        if (DropEtaBudgetSlackPermille is not int permille)
        {
            return null;
        }

        if (initialPromise is null)
        {
            throw new ArgumentException(
                "A slack-proportional budget requires the initial promise.",
                nameof(initialPromise));
        }

        return IsGuaranteed(shadowAllocation)
            ? 0
            : SlackProportionalLimit(initialPromise, maximumRideTime, permille);
    }

    /// <summary>Guaranteed riders receive zero slack. Shadow requires a recorded class.</summary>
    private bool IsGuaranteed(ShadowAllocation? shadowAllocation)
    {
        if (!DropEtaShadowAllocation)
        {
            return false;
        }

        return shadowAllocation?.Class switch
        {
            ShadowAllocationClass.Guaranteed => true,
            ShadowAllocationClass.Allowed => false,
            _ => throw new InvalidOperationException(
                "A shadow-allocated policy needs the rider's class."),
        };
    }

    /// <summary>Scale the budget or deadline using the class fixed at the first promise.</summary>
    public bool DropEtaShadowAllocation { get; }

    /// <summary>True when a rule of this policy reads the rider's initial promise.</summary>
    public bool ReadsInitialPromise =>
        DropEtaDeadlineSlackPermille is not null
        || DropEtaBudgetSlackPermille is not null;

    public string PolicyId { get; }

    public IReadOnlyDictionary<
        CommitmentDimension,
        CommitmentDimensionLimit> Limits => _limits;

    public MaterialRevisionRule MaterialRevisionRule { get; }

    public PromiseLock FinalConfirmationLocks { get; }

    /// <summary>Allows pickup earlier than the kept-route ETA while the pickup lock is active.</summary>
    public PromiseLock RatchetLocks { get; }

    /// <summary>Replaces the fixed drop ETA budget with a share of first-promise slack.</summary>
    public int? DropEtaBudgetSlackPermille { get; }

    /// <summary>Sets the drop-off deadline from the initial promise plus a share of its slack.</summary>
    public int? DropEtaDeadlineSlackPermille { get; }

    /// <summary>Allow a confirmed waiting rider to move to another vehicle.</summary>
    public bool WaitingRiderRelocation { get; }
}
