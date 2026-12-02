using RideBound.Domain.Common;

namespace RideBound.Domain.Validation;

/// <summary>A service-quality deadline missed by the unchanged route under the current travel snapshot.</summary>
public sealed record ServiceQualityBreach
{
    public ServiceQualityBreach(
        RequestId requestId,
        string code,
        string dimension,
        long contractualMilliseconds,
        long exogenousMilliseconds)
    {
        var isKnownPair = code == PhysicalViolationCodes.PickupWindow
                && dimension == "latestPickupMs"
            || code == PhysicalViolationCodes.MaxRideTime
                && dimension == "maxRideTimeMs";

        if (!isKnownPair
            || contractualMilliseconds is < 0 or > DomainLimits.MaxCanonicalInteger
            || exogenousMilliseconds is < 0 or > DomainLimits.MaxCanonicalInteger
            || exogenousMilliseconds <= contractualMilliseconds)
        {
            throw new ArgumentException(
                "A service-quality breach requires a known deadline dimension " +
                "and a canonical exogenous value above its contract.");
        }

        RequestId = requestId;
        Code = code;
        Dimension = dimension;
        ContractualMilliseconds = contractualMilliseconds;
        ExogenousMilliseconds = exogenousMilliseconds;
    }

    public RequestId RequestId { get; }

    public string Code { get; }

    public string Dimension { get; }

    public long ContractualMilliseconds { get; }

    public long ExogenousMilliseconds { get; }
}

/// <summary>
/// Relaxes pickup and ride-time bounds to the larger of the contract and the unchanged route’s observed value.
/// Structural checks stay strict. Candidate generation applies this relief only to the safety no-op (ADR-045/047).
/// </summary>
public sealed class ServiceQualityAllowance
{
    private static readonly IReadOnlyList<ServiceQualityBreach> NoBreaches = [];

    private readonly Dictionary<RequestId, long> _maxRideTimeMs;
    private readonly Dictionary<RequestId, long> _latestPickupMs;

    private ServiceQualityAllowance(IReadOnlyList<ServiceQualityBreach> breaches)
    {
        _maxRideTimeMs = [];
        _latestPickupMs = [];

        foreach (var breach in breaches)
        {
            var target = breach.Code == PhysicalViolationCodes.MaxRideTime
                ? _maxRideTimeMs
                : _latestPickupMs;

            // A repeated request/dimension pair keeps the tightest bound so a
            // duplicate observation can never widen the relaxation.
            target[breach.RequestId] =
                target.TryGetValue(breach.RequestId, out var existing)
                    ? Math.Min(existing, breach.ExogenousMilliseconds)
                    : breach.ExogenousMilliseconds;
        }

        Breaches = breaches;
        Digest = string.Join(
            ";",
            breaches
                .Select(
                    value => $"{value.RequestId.Value}|{value.Code}|" +
                        $"{value.ExogenousMilliseconds}")
                .Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// No relaxation: every service-quality bound is the published contractual
    /// one. This is the behaviour of every call site that does not probe.
    /// </summary>
    public static ServiceQualityAllowance Strict { get; } = new(NoBreaches);

    /// <summary>
    /// The exogenous breaches this relaxation was derived from, ordered by
    /// request then dimension. Empty for <see cref="Strict"/>.
    /// </summary>
    public IReadOnlyList<ServiceQualityBreach> Breaches { get; }

    /// <summary>
    /// Process-local identity used to keep memoized schedule artifacts from
    /// crossing two different relaxations. Not a published identity.
    /// </summary>
    public string Digest { get; }

    public static ServiceQualityAllowance FromBreaches(
        IEnumerable<ServiceQualityBreach> breaches)
    {
        ArgumentNullException.ThrowIfNull(breaches);

        var ordered = breaches
            .OrderBy(value => value.RequestId.Value, StringComparer.Ordinal)
            .ThenBy(value => value.Code, StringComparer.Ordinal)
            .ToArray();

        return ordered.Length == 0 ? Strict : new ServiceQualityAllowance(ordered);
    }

    /// <summary>Returns the greater of the contractual ride-time limit and the observed allowance, when present.</summary>
    public long MaxRideTimeBound(RequestId requestId, long contractualMilliseconds) =>
        _maxRideTimeMs.TryGetValue(requestId, out var relaxed)
            ? Math.Max(contractualMilliseconds, relaxed)
            : contractualMilliseconds;

    /// <summary>
    /// The admissible latest pickup for <paramref name="requestId"/>, under the
    /// same two-sided rule as <see cref="MaxRideTimeBound"/>.
    /// </summary>
    public long LatestPickupBound(RequestId requestId, long contractualMilliseconds) =>
        _latestPickupMs.TryGetValue(requestId, out var relaxed)
            ? Math.Max(contractualMilliseconds, relaxed)
            : contractualMilliseconds;
}

/// <summary>Reports active-route service allowances or the structural violation that prevented the probe.</summary>
public sealed record ServiceQualityProbeResult(
    PhysicalViolationWitness? Witness,
    ServiceQualityAllowance Allowance)
{
    public bool IsSuccess => Witness is null;

    public static ServiceQualityProbeResult Success(
        ServiceQualityAllowance allowance) =>
        new(null, allowance);

    public static ServiceQualityProbeResult Failure(
        PhysicalViolationWitness witness) =>
        new(witness, ServiceQualityAllowance.Strict);
}
