namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Raw versus model-mean-dependent input counts; raw legacy values remain unclassified.</summary>
/// <param name="Index">Stable V6 coordinate index.</param>
/// <param name="Name">Coordinate name.</param>
/// <param name="Raw">Coordinates preserved rather than mean-imputed.</param>
/// <param name="Imputed">Coordinates dependent on missing-data means, including derived interactions.</param>
public sealed record MetadataFeatureCount(int Index, string Name, int Raw, int Imputed);
