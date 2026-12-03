namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Title observation count and byte budgets.</summary>
/// <param name="Entries">Total entry capacity.</param>
/// <param name="SupplementalEntries">Supplemental entry capacity.</param>
/// <param name="FileBytes">Restart-readable file capacity.</param>
/// <param name="EntryBytes">Individual observation capacity.</param>
public sealed record MetadataTitleCacheLimits(int Entries, int SupplementalEntries, int FileBytes, int EntryBytes);
