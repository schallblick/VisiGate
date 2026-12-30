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
}
