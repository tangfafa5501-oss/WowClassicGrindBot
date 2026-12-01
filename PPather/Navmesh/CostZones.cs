#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;

using PPather.Graph;
using PPather.Triangles;

using WowTriangles;

using Wmo;

namespace PPather.Navmesh;

/// <summary>
/// Authored routing preferences rasterized onto the 33.33yd MCNK grid so the
/// Detour query filter can price a polygon with a single hash lookup.
///
/// Roads pull routes in (cost multiplier below 1), danger zones push them away
/// (multiplier above 1) or forbid them outright. This is a query-time concern
/// on purpose: editing a zone takes effect on the next path with no rebake and
/// no navmesh cache invalidation.
/// </summary>
public sealed class CostZones
{
    /// <summary>Empty set - no roads, no danger zones, every lookup neutral.</summary>
    public static readonly CostZones Empty = new(
        FrozenDictionary<long, float>.Empty,
        FrozenDictionary<long, float>.Empty,
        FrozenSet<long>.Empty,
        1f);

    /// <summary>Fine 8-yard grid for wilderness road centerlines so routes stay on paved roads and off grass/forest.</summary>
    private const float RoadCellSize = 8f;

    private readonly FrozenDictionary<long, float> roadCostByCell;
    private readonly FrozenDictionary<long, float> dangerCostByChunk;
    private readonly FrozenSet<long> blockedChunks;

    /// <summary>Cost for a wilderness cell off all authored roads. See <see cref="OffRoadFactor"/>.</summary>
    private readonly float defaultFactor;

    public bool IsEmpty => roadCostByCell.Count == 0 && dangerCostByChunk.Count == 0 && blockedChunks.Count == 0;
    public int CostChunkCount => roadCostByCell.Count + dangerCostByChunk.Count;
    public int BlockedChunkCount => blockedChunks.Count;

    private CostZones(
        FrozenDictionary<long, float> roadCostByCell,
        FrozenDictionary<long, float> dangerCostByChunk,
        FrozenSet<long> blockedChunks,
        float defaultFactor)
    {
        this.roadCostByCell = roadCostByCell;
        this.dangerCostByChunk = dangerCostByChunk;
        this.blockedChunks = blockedChunks;
        this.defaultFactor = defaultFactor;
    }

    /// <summary>Packs MCNK coordinates into a single lookup key.</summary>
    public static long ChunkKey(float worldX, float worldY)
    {
        MCNKHelper.GetMCNKCoord(worldX, worldY, out int adtX, out int adtY, out int mcnkX, out int mcnkY);
        return ((long)adtX << 24) | ((long)adtY << 16) | ((long)mcnkX << 8) | (uint)mcnkY;
    }

    /// <summary>Packs fine 8-yard road grid cell coordinates into a single lookup key.</summary>
    private static long RoadCellKey(float worldX, float worldY)
    {
        int cx = (int)MathF.Floor(worldX / RoadCellSize) + 100000;
        int cy = (int)MathF.Floor(worldY / RoadCellSize) + 100000;
        return ((long)cx << 24) | (uint)cy;
    }

    /// <summary>Major paved capital cities keep uniform street cost (1.0) so city pathfinding stays fast and unrestricted.</summary>
    private static bool IsMajorCapitalCity(float wx, float wy)
    {
        // Stormwind City (incl. Stormwind Harbor), Darnassus, Ironforge, Orgrimmar, Undercity, Thunder Bluff
        return (wx is >= -9130f and <= -8010f && wy is >= -20f and <= 1740f)
            || (wx is >= 9520f and <= 10240f && wy is >= 1880f and <= 2950f)
            || (wx is >= -5110f and <= -4560f && wy is >= -1510f and <= -700f)
            || (wx is >= 1330f and <= 2280f && wy is >= -5090f and <= -3670f)
            || (wx is >= 1230f and <= 1890f && wy is >= -90f and <= 880f)
            || (wx is >= -1550f and <= -840f && wy is >= -530f and <= 520f);
    }

    public bool IsBlocked(float worldX, float worldY)
    {
        return blockedChunks.Count != 0 && blockedChunks.Contains(ChunkKey(worldX, worldY));
    }

    /// <summary>Cost multiplier for a position; 1 on paved road or inside capital cities, off-road penalty in wilderness.</summary>
    public float CostFactor(float worldX, float worldY)
    {
        if (dangerCostByChunk.Count != 0 && dangerCostByChunk.TryGetValue(ChunkKey(worldX, worldY), out float danger))
        {
            return danger;
        }

        if (roadCostByCell.Count == 0 || IsMajorCapitalCity(worldX, worldY))
        {
            return 1f;
        }

        return roadCostByCell.TryGetValue(RoadCellKey(worldX, worldY), out float road) ? road : defaultFactor;
    }

    /// <summary>
    /// Rasterizes roads (fine 8-yard grid) and danger zones (MCNK grid) for one continent.
    /// Danger wins over road where they overlap, and the strongest penalty wins where zones do.
    /// </summary>
    public static CostZones Build(IEnumerable<RoadData> roads, IEnumerable<DangerZoneData> dangerZones,
        float roadFactor = DefaultRoadFactor, float roadCoreHalfWidth = DefaultRoadCoreHalfWidth)
    {
        Dictionary<long, float> roadCost = [];
        Dictionary<long, float> dangerCost = [];
        HashSet<long> blocked = [];

        float clampedRoad = Math.Clamp(roadFactor, 0.05f, 1.0f);
        // A road is the 1.0 baseline and off-road grass/forest is dearer by 1/roadFactor,
        // so no cell is ever cheaper than Detour's heuristic.
        float offRoad = 1f / clampedRoad;

        foreach (RoadData road in roads)
        {
            foreach (RoadSegment segment in road.Roads)
            {
                RasterizeRoad(segment, offRoad, roadCost, roadCoreHalfWidth);
            }
        }

        foreach (DangerZoneData data in dangerZones)
        {
            foreach (CircleDangerZone circle in data.Circles)
            {
                RasterizeBox(circle.CenterX - circle.Radius, circle.CenterY - circle.Radius,
                    circle.CenterX + circle.Radius, circle.CenterY + circle.Radius,
                    circle.Penalty, circle.Mode, offRoad, dangerCost, blocked,
                    (x, y) => Within(x, y, circle));
            }

            foreach (RectangleDangerZone rect in data.Rectangles)
            {
                RasterizeBox(rect.MinX, rect.MinY, rect.MaxX, rect.MaxY,
                    rect.Penalty, rect.Mode, offRoad, dangerCost, blocked, static (_, _) => true);
            }
        }

        return new CostZones(
            roadCost.ToFrozenDictionary(),
            dangerCost.ToFrozenDictionary(),
            blocked.ToFrozenSet(),
            offRoad);
    }

    /// <summary>
    /// How much cheaper a road is than off-road grass/forest. 0.20 means off-road costs 5x as much as road.
    /// </summary>
    public const float DefaultRoadFactor = 0.20f;

    /// <summary>
    /// Ceiling on an authored penalty so one zone cannot swamp the search.
    /// </summary>
    public const float MaxPenaltyFactor = 25f;

    /// <summary>
    /// Cost multiplier for a chunk with nothing authored on it.
    ///
    /// Detour's A* heuristic is <c>Distance(node, goal) * H_SCALE</c> with
    /// H_SCALE = 0.999, which assumes no traversal is ever cheaper than ~1.0
    /// per unit distance. Pricing roads below 1.0 makes that heuristic
    /// overestimate the remaining cost, the search stops early and long routes
    /// come back truncated - Moonbrook to Goldshire reached 628yd of 2417yd.
    ///
    /// So the road preference is expressed the other way round: a road is the
    /// 1.0 baseline and open ground is dearer by the same ratio. The relative
    /// preference is identical, every cost stays at or above the heuristic, and
    /// long routes complete.
    /// </summary>
    public const float OffRoadFactor = 1f / DefaultRoadFactor;

    private static bool Within(float x, float y, in CircleDangerZone circle)
    {
        float dx = x - circle.CenterX;
        float dy = y - circle.CenterY;
        return (dx * dx) + (dy * dy) <= circle.Radius * circle.Radius;
    }

    /// <summary>
    /// Default distance from the centerline that still routes at full road cost -
    /// the carriageway itself. Beyond it the cost ramps back up to open ground;
    /// at or above the authored half-width it restores the old flat band.
    /// Configurable via <see cref="SharedLib.NavmeshQueryOptions.RoadCore"/>.
    /// </summary>
    public const float DefaultRoadCoreHalfWidth = 8f;

    /// <summary>
    /// Cost multiplier at distance <paramref name="d"/> from a road centerline.
    ///
    /// A flat "inside the band / outside the band" mask gives the search nothing
    /// to follow: every chunk of a 133yd-wide band costs the same, so a route
    /// wanders anywhere inside it, and off-road terrain is uniformly priced so
    /// there is no signal pointing at the road at all. Ramping the cost with
    /// distance turns the road into an attractor - the gradient both pulls a
    /// route in from open ground and holds it near the centerline once there.
    /// </summary>
    private static float RoadFactor(float d, float influence, float offRoad, float roadCoreHalfWidth)
    {
        if (d <= roadCoreHalfWidth)
        {
            return 1f;
        }

        if (d >= influence)
        {
            return offRoad;
        }

        float t = (d - roadCoreHalfWidth) / (influence - roadCoreHalfWidth);

        // Smoothstep, so joining and leaving a road has no cost cliff.
        t = t * t * (3f - (2f * t));

        return 1f + ((offRoad - 1f) * t);
    }

    private static void RasterizeRoad(in RoadSegment segment, float offRoad, Dictionary<long, float> cost,
        float roadCoreHalfWidth)
    {
        ReadOnlySpan<System.Numerics.Vector2> pts = segment.Points;
        if (pts.Length == 0)
        {
            return;
        }

        // The authored half-width becomes the reach of the attraction rather
        // than the width of a plateau.
        float influence = MathF.Max(segment.HalfWidthWorld, roadCoreHalfWidth + ChunkReader.CHUNKSIZE);

        if (pts.Length == 1)
        {
            MarkLeg(pts[0].X, pts[0].Y, pts[0].X, pts[0].Y, influence, offRoad, cost, roadCoreHalfWidth);
            return;
        }

        for (int i = 0; i + 1 < pts.Length; i++)
        {
            MarkLeg(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y, influence, offRoad, cost, roadCoreHalfWidth);
        }
    }

    /// <summary>
    /// Prices every chunk within reach of one road leg by its true distance to
    /// that leg, keeping the cheapest where legs or roads overlap.
    /// </summary>
    private static void MarkLeg(float ax, float ay, float bx, float by,
        float influence, float offRoad, Dictionary<long, float> cost, float roadCoreHalfWidth)
    {
        float step = RoadCellSize * 0.5f;
        float tightInfluence = MathF.Min(influence, MathF.Max(roadCoreHalfWidth + 24f, 36f));

        float minX = MathF.Min(ax, bx) - tightInfluence;
        float maxX = MathF.Max(ax, bx) + tightInfluence;
        float minY = MathF.Min(ay, by) - tightInfluence;
        float maxY = MathF.Max(ay, by) + tightInfluence;

        for (float x = minX; x <= maxX; x += step)
        {
            for (float y = minY; y <= maxY; y += step)
            {
                float d = MathF.Sqrt(PointToSegmentDistanceSq(x, y, ax, ay, bx, by));
                if (d >= tightInfluence)
                {
                    continue;
                }

                float factor = RoadFactor(d, tightInfluence, offRoad, roadCoreHalfWidth);

                long key = RoadCellKey(x, y);
                // Cheapest wins, so overlapping roads do not compound.
                if (!cost.TryGetValue(key, out float existing) || factor < existing)
                {
                    cost[key] = factor;
                }
            }
        }
    }

    private static float PointToSegmentDistanceSq(float px, float py,
        float ax, float ay, float bx, float by)
    {
        float abx = bx - ax;
        float aby = by - ay;
        float lenSq = (abx * abx) + (aby * aby);

        float t = lenSq > 0f
            ? Math.Clamp((((px - ax) * abx) + ((py - ay) * aby)) / lenSq, 0f, 1f)
            : 0f;

        float dx = px - (ax + (t * abx));
        float dy = py - (ay + (t * aby));
        return (dx * dx) + (dy * dy);
    }

    private static void RasterizeBox(float minX, float minY, float maxX, float maxY,
        float penalty, DangerZoneMode mode, float offRoad,
        Dictionary<long, float> cost, HashSet<long> blocked,
        Func<float, float, bool> contains)
    {
        float step = ChunkReader.CHUNKSIZE * 0.5f;

        // Authored penalties come from the spot-A* era where they were additive
        // costs; treat them as a multiplier over the off-road baseline and clamp
        // so a single zone cannot dominate the whole search. Staying at or above
        // that baseline keeps every cost admissible for Detour's heuristic.
        float factor = Math.Clamp(offRoad * (1f + (penalty / 100f)), offRoad, MaxPenaltyFactor);

        for (float x = minX; x <= maxX; x += step)
        {
            for (float y = minY; y <= maxY; y += step)
            {
                if (!contains(x, y))
                {
                    continue;
                }

                long key = ChunkKey(x, y);

                if (mode == DangerZoneMode.Block)
                {
                    blocked.Add(key);
                    continue;
                }

                // Danger overrides road preference, and the worst penalty wins.
                if (!cost.TryGetValue(key, out float existing) || factor > existing)
                {
                    cost[key] = factor;
                }
            }
        }
    }
}
