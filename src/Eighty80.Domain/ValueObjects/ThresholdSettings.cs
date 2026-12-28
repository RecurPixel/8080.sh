namespace Eighty80.Domain.ValueObjects;

public readonly record struct ThresholdSettings
{
    public float Threshold { get; }
    public float ReviewFloor { get; }

    public ThresholdSettings(float threshold, float reviewFloor)
    {
        if (float.IsNaN(threshold) || threshold is < 0.05f or > 0.99f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(threshold),
                threshold,
                "Threshold must be between 0.05 and 0.99 inclusive.");
        }

        if (float.IsNaN(reviewFloor) || reviewFloor < 0f || reviewFloor >= threshold)
        {
            throw new ArgumentOutOfRangeException(
                nameof(reviewFloor),
                reviewFloor,
                "ReviewFloor must be >= 0 and strictly less than Threshold.");
        }

        Threshold = threshold;
        ReviewFloor = reviewFloor;
    }
}
