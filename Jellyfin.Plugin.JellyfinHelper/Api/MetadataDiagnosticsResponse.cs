using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Read-only process health, scoped observation coverage and last-selection imputation; not historical precision data.</summary>
public sealed class MetadataDiagnosticsResponse
{
    /// <summary>Gets the diagnostics contract version.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Gets the actual diagnostics capture time.</summary>
    public DateTime CapturedAtUtc { get; init; }

    /// <summary>Gets runtime measurements and non-destructive admission limits.</summary>
    public MetadataRuntimeState Runtime { get; init; } = new(new(0, 0, 0, 0, 0), 0, 0, 0, 0);

    /// <summary>Gets HTTP attempts/cooldowns, without URLs, credentials or user bearer identities.</summary>
    public MetadataProviderState Providers { get; init; } = new(0, 0, 0, 0, []);

    /// <summary>Gets bounded title observation storage and persistence status.</summary>
    public MetadataTitleCacheState TitleCache { get; init; } = new(0, 0, 0, 0, 0, new(0, 0, null), new(0, 0, 0, 0));

    /// <summary>Gets bounded process-local Trakt results/backoff/fetch admission.</summary>
    public MetadataTraktCacheState TraktCache { get; init; } = new(0, 0, 0, 0, 0, 0);

    /// <summary>Gets raw detail cache/flight status when the default Seerr implementation is active.</summary>
    public MetadataDetailCacheState? SeerrDetails { get; init; }

    /// <summary>Gets the number of currently configured provider observations in field coverage, not distinct titles.</summary>
    public int ActiveObservations { get; init; }

    /// <summary>Gets known/explicitly-empty, stale-fallback and expired fields per configured observation.</summary>
    public IReadOnlyList<MetadataObservationField> ObservationCoverage { get; init; } = [];

    /// <summary>Gets the last successful selection's raw/model-imputed coordinates; legacy raw values are not proof of metadata availability.</summary>
    public IReadOnlyList<MetadataFeatureFrame> FeatureCoverage { get; init; } = [];

    /// <summary>Gets current provider switches/configuration, never secret values or user links.</summary>
    public IReadOnlyDictionary<string, bool> SourceConfiguration { get; init; } = new Dictionary<string, bool>();

    /// <summary>Gets explicitly consumed fields by provider; unlisted metadata is not silently promised.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> SourceCapabilities { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Gets actual plugin admission/body/work budgets, not an upstream quota guarantee.</summary>
    public IReadOnlyDictionary<string, long> Limits { get; init; } = new Dictionary<string, long>();
}
