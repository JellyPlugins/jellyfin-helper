using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

/// <summary>Assessment only; rejecting it leaves the incumbent selection and its files untouched.</summary>
internal sealed record AdmissionDecision(bool Accepted, string Reason, AdmissionMixture Candidate, AdmissionEvidence Evidence, AdmissionUtility Utility)
{
    private readonly IReadOnlyList<Guid> _examinedObservationIds = Array.Empty<Guid>();

    /// <summary>Gets the separate calibration-only serving trace; it cannot turn a failed admission into independent approval.</summary>
    public ProvisionalServingAssessment? ProvisionalServing { get; init; }

    /// <summary>Gets the actual uniform evaluation cohort, never inferred from v6 dimensions or outcome labels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int FeatureDerivationVersion { get; init; }

    /// <summary>Gets all observed acceptance identities inspected for ranking or source loss safety after reservation.</summary>
    public IReadOnlyList<Guid> ExaminedObservationIds
    {
        get
        {
            return _examinedObservationIds;
        }

        init
        {
            if (value is null || value.Count > EnsembleAdmissionEvaluator.MaximumEvaluationTitles)
            {
                throw new JsonException("Examined observations must be a non-null bounded evaluation receipt.");
            }

            var ids = value.ToArray();
            if (ids.Length > EnsembleAdmissionEvaluator.MaximumEvaluationTitles || ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Length)
            {
                throw new JsonException("Examined observations must contain unique nonempty identities.");
            }

            Array.Sort(ids);
            _examinedObservationIds = Array.AsReadOnly(ids);
        }
    }

    /// <summary>Compares complete diagnostic traces and the canonical examined-identity set by value.</summary>
    /// <param name="other">The independently captured or deserialized decision.</param>
    /// <returns>Whether every decision field and examined observation is identical.</returns>
    public bool Equals(AdmissionDecision? other)
        => other is not null && Accepted == other.Accepted && string.Equals(Reason, other.Reason, StringComparison.Ordinal)
            && Candidate == other.Candidate && Evidence == other.Evidence && Utility == other.Utility
            && ProvisionalServing == other.ProvisionalServing && FeatureDerivationVersion == other.FeatureDerivationVersion
            && _examinedObservationIds.SequenceEqual(other._examinedObservationIds);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        HashCode hash = default;
        hash.Add(Accepted);
        hash.Add(Reason, StringComparer.Ordinal);
        hash.Add(Candidate);
        hash.Add(Evidence);
        hash.Add(Utility);
        hash.Add(ProvisionalServing);
        hash.Add(FeatureDerivationVersion);
        foreach (var id in _examinedObservationIds)
        {
            hash.Add(id);
        }

        return hash.ToHashCode();
    }

    /// <summary>Creates a non-admission without inventing zero loss or positive quality.</summary>
    /// <param name="reason">The evidence limitation.</param>
    /// <param name="calibrationTitles">Available unique calibration titles.</param>
    /// <param name="acceptanceTitles">Available unique acceptance titles.</param>
    /// <returns>A diagnostic unknown result.</returns>
    internal static AdmissionDecision Unknown(string reason, int calibrationTitles, int acceptanceTitles)
        => new(false, reason, default, new AdmissionEvidence(calibrationTitles, acceptanceTitles, 0, 0), new AdmissionUtility(null, null, null, null, null));
}
