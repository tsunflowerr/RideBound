namespace RideBound.Domain.Commitments;

/// <summary>
/// Shadow class fixed at the first promise (Elmi et al., 2026). Guaranteed riders receive zero drop-off slack.
/// Allowed riders receive their remaining slack.
/// </summary>
public enum ShadowAllocationClass
{
    Guaranteed = 0,
    Allowed = 1,
}

/// <summary>Stores the Shadow class and its score as a round-trip decimal string.</summary>
public sealed record ShadowAllocation(ShadowAllocationClass Class, string Score)
{
    public ShadowAllocationClass Class { get; } = Enum.IsDefined(Class)
        ? Class
        : throw new ArgumentOutOfRangeException(nameof(Class));

    public string Score { get; } = !string.IsNullOrWhiteSpace(Score)
        ? Score
        : throw new ArgumentException("A shadow allocation records its score.", nameof(Score));

    public static ShadowAllocation From(double score, double threshold)
    {
        if (!double.IsFinite(score))
        {
            throw new ArgumentOutOfRangeException(nameof(score), "A shareability score is finite.");
        }

        // classOf of the comparison emulator: sS <= theta -> guaranteed.
        return new ShadowAllocation(
            score <= threshold ? ShadowAllocationClass.Guaranteed : ShadowAllocationClass.Allowed,
            score.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
    }
}
