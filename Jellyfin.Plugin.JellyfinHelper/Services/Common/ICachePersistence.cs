namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Optional confirmed persistence without changing legacy best-effort cache contracts.</summary>
/// <typeparam name="T">The complete cache snapshot.</typeparam>
internal interface ICachePersistence<in T>
{
    /// <summary>Attempts to commit a snapshot and reports whether persistence completed.</summary>
    /// <param name="snapshot">The complete snapshot.</param>
    /// <returns>True only after a successful durable write.</returns>
    bool TrySave(T snapshot);
}
