namespace TypeWhisper.Linux.Services;

internal sealed record HttpApiResponse(int StatusCode, string Body, string ContentType = "application/json")
{
    /// <summary>Zero-based indexes of segments left in the source language, comma separated.</summary>
    public string? UntranslatedSegments { get; init; }

    /// <summary>How long the provider asked callers to wait.</summary>
    public TimeSpan? RetryAfter { get; init; }

    public static implicit operator HttpApiResponse((int StatusCode, string Body) value) =>
        new(value.StatusCode, value.Body);
}
