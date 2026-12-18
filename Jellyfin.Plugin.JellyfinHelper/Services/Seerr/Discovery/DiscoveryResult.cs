using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>
///     Discovery results for a single user.
/// </summary>
public sealed class DiscoveryResult
{
    private double? _targetSeriesShare;

    /// <summary>
    ///     Gets or sets the Jellyfin user ID.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    ///     Gets or sets the user's display name. Excluded from JSON serialization to avoid persisting PII in cache payloads.
    /// </summary>
    [JsonIgnore]
    public string UserName { get; set; } = string.Empty;

    /// <summary>Gets or sets the actual Seerr image-acquisition transport policy; null means no transport witness.</summary>
    [JsonIgnore]
    internal bool? ActualPosterSkipCertificateValidation { get; set; }

    /// <summary>
    ///     Gets or sets the list of discovery recommendations for this user.
    /// </summary>
    [SuppressMessage("Usage", "CA1002:DoNotExposeGenericLists", Justification = "System.Text.Json round-trip")]
    public List<DiscoveryRecommendation> Recommendations { get; set; } = [];

    /// <summary>
    ///     Gets or sets the UTC timestamp when these results were generated.
    /// </summary>
    public DateTime GeneratedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Gets or sets a value indicating whether a transient deferral postponed refreshing this delivery.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RefreshDeferred { get; set; }

    /// <summary>Gets or sets the captured personal media-mix target; null preserves legacy or external source ranking.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TargetSeriesShare
    {
        get => _targetSeriesShare;
        set => _targetSeriesShare = value is >= 0 and <= 1 && double.IsFinite(value.Value) ? value : null;
    }

    /// <summary>Gets or sets the opaque identity of this API delivery, not of the cached recommendation pool.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DeliveryId { get; set; }

    /// <summary>Gets or sets when the current API delivery expires; cached clients must refresh its evidence before reuse.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? DeliveryExpiresAtUtc { get; set; }

    /// <summary>Gets or sets current own-pool typed exclusion membership, including hidden backfill titles.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? OwnPoolItemKeys { get; set; }

    /// <summary>
    ///     Returns a deep copy of this result with a new, independent Recommendations list.
    /// </summary>
    /// <returns>A fully detached deep copy of this <see cref="DiscoveryResult"/>.</returns>
    public DiscoveryResult Clone()
    {
        var cloned = new DiscoveryResult
        {
            UserId = UserId,
            UserName = UserName,
            ActualPosterSkipCertificateValidation = ActualPosterSkipCertificateValidation,
            GeneratedAt = GeneratedAt,
            RefreshDeferred = RefreshDeferred,
            TargetSeriesShare = TargetSeriesShare,
            DeliveryId = DeliveryId,
            DeliveryExpiresAtUtc = DeliveryExpiresAtUtc,
            OwnPoolItemKeys = OwnPoolItemKeys?.ToArray(),
        };
        foreach (var rec in Recommendations)
        {
            cloned.Recommendations.Add(rec.Clone());
        }

        return cloned;
    }
}
