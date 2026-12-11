namespace Wavy.Core.Models;

public sealed class ResolvedStream
{
    public required string Url { get; init; }

    public string? Container { get; init; }

    public DateTimeOffset? ExpiresAtUtc { get; init; }

    public string? DashManifest { get; init; }

    // First bytes of the file, already downloaded while checking the URL.
    public byte[]? Header { get; init; }

    public long? TotalBytes { get; init; }

    // YouTube's own loudness reading for the track, used until Wavy has measured it.
    public double? LoudnessDb { get; init; }

    public bool IsExpired(TimeSpan safetyMargin) =>
        ExpiresAtUtc is { } expiry && DateTimeOffset.UtcNow >= expiry - safetyMargin;
}
