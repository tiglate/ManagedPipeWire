namespace ManagedPipeWire;

/// <summary>A ten-band graphic equalizer with a preamp; every gain is in decibels.</summary>
public sealed record EqualizerSettings
{
    /// <summary>The number of equalizer bands.</summary>
    public const int BandCount = 10;
    /// <summary>The maximum absolute gain for each band, in decibels.</summary>
    public const double MaximumGain = 12;

    /// <summary>The maximum preamp boost, in decibels.</summary>
    public const double MaximumPreamp = 8;

    /// <summary>Centre frequency of each band in hertz, lowest first.</summary>
    public static IReadOnlyList<double> BandFrequencies { get; } =
        Array.AsReadOnly<double>([31.25, 62.5, 125, 250, 500, 1000, 2000, 4000, 8000, 16000]);

    /// <summary>Gets the disabled equalizer curve with unity gain.</summary>
    public static EqualizerSettings Flat { get; } = new();

    /// <summary>Gets whether equalization is enabled.</summary>
    public bool IsEnabled { get; init; }

    /// <summary>Gets the overall gain in decibels applied before the per-band filters.</summary>
    public double Preamp { get; init; }

    /// <summary>Gets the per-band gains in decibels, ordered from low to high frequency.</summary>
    public IReadOnlyList<double> Bands { get; init; } = Array.AsReadOnly(new double[BandCount]);

    /// <summary>Produces exactly ten finite band gains in the range -12 to 12 dB and a finite preamp in the range -12 to 8 dB.</summary>
    /// <returns>A copy with missing or non-finite gains replaced by zero and extra bands omitted.</returns>
    public EqualizerSettings Normalized()
    {
        double[] bands = new double[BandCount];
        for (int index = 0; index < BandCount; index++)
            bands[index] = index < Bands?.Count ? Clamp(Bands[index]) : 0;
        return this with { Preamp = Math.Min(Clamp(Preamp), MaximumPreamp), Bands = Array.AsReadOnly(bands) };
    }

    /// <summary>Compares the enabled state, preamp, and individual band gains.</summary>
    /// <param name="other">The settings to compare.</param>
    /// <returns><see langword="true"/> if every value matches.</returns>
    public bool SameAs(EqualizerSettings? other) =>
        other is not null && IsEnabled == other.IsEnabled && Preamp == other.Preamp && Bands.SequenceEqual(other.Bands);

    private static double Clamp(double gain) => double.IsFinite(gain) ? Math.Clamp(gain, -MaximumGain, MaximumGain) : 0;
}
