using VisiGate.Models;

namespace VisiGate.Services;

/// <summary>
/// Pure helper that converts map marker positions to world coordinates and orders a zone's
/// Aetherytes by distance to a target.
/// </summary>
public static class AetheryteLocator
{
    /// <summary>
    /// Converts a <c>MapMarker</c> texture coordinate (0-2048) to a world coordinate on the same axis.
    /// </summary>
    public static float MarkerToWorld(short marker, ushort sizeFactor, short offset)
    {
        var scale = sizeFactor > 0 ? sizeFactor / 100.0f : 1.0f;
        return (marker - 1024.0f) / scale - offset;
    }

    /// <summary>
    /// Orders Aetherytes by straight-line distance on the ground plane. Aetherytes without a known
    /// position come last, in their original order.
    /// </summary>
    public static IReadOnlyList<AetherytePoint> OrderByDistance(IReadOnlyList<AetherytePoint> aetherytes, float worldX, float worldZ)
    {
        if (aetherytes.Count < 2)
            return aetherytes;

        return aetherytes
            .OrderBy(a => a.WorldX is { } x && a.WorldZ is { } z
                ? (x - worldX) * (x - worldX) + (z - worldZ) * (z - worldZ)
                : float.PositiveInfinity)
            .ToList();
    }

    /// <summary>
    /// Aetherytes for a target, best first: those in its own zone by distance or, when the zone has
    /// none, the one the game assigns to it followed by the others in that Aetheryte's zone.
    /// </summary>
    public static (IReadOnlyList<AetherytePoint> Aetherytes, bool OutsideZone) FindForTarget(
        IReadOnlyDictionary<uint, List<AetherytePoint>> aetherytesByTerritory,
        uint territoryId,
        float worldX,
        float worldZ,
        uint assignedAetheryteId,
        uint assignedTerritoryId)
    {
        if (aetherytesByTerritory.TryGetValue(territoryId, out var inZone))
            return (OrderByDistance(inZone, worldX, worldZ), false);

        if (!aetherytesByTerritory.TryGetValue(assignedTerritoryId, out var nearby) ||
            nearby.Find(a => a.Id == assignedAetheryteId) is not { } assigned)
        {
            return ([], false);
        }

        var others = nearby.Where(a => a.Id != assignedAetheryteId).ToList();
        return assigned is { WorldX: { } x, WorldZ: { } z }
            ? ([assigned, .. OrderByDistance(others, x, z)], true)
            : ([assigned, .. others], true);
    }
}
