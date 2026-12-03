using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Last successful selection inputs, not all library titles or historical precision measurements.</summary>
/// <param name="Stage">Fixed selection stage.</param>
/// <param name="Vectors">Measured input vectors.</param>
/// <param name="LegacyVectors">Inputs with legacy availability/derivation.</param>
/// <param name="CapturedAtUtc">Actual measurement time.</param>
/// <param name="Features">All forty-one named coordinates.</param>
public sealed record MetadataFeatureFrame(string Stage, int Vectors, int LegacyVectors, DateTime CapturedAtUtc, IReadOnlyList<MetadataFeatureCount> Features);
