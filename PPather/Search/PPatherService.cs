using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using PPather.Data;
using PPather.Graph;
using PPather.Navmesh;

using SharedLib;
using SharedLib.Data;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static System.Diagnostics.Stopwatch;
using System.Numerics;

using WowTriangles;

namespace PPather;

public sealed class PPatherService : IDisposable
{
    private readonly ILogger<PPatherService> logger;
    private readonly DataConfig dataConfig;
    private readonly WorldMapAreaDB worldMapAreaDB;
    private readonly NavmeshBakeOptions bakeOptions;
    private readonly NavmeshQueryOptions queryOptions;

    public event Action SearchBegin;
    public event Action<Path> OnPathCreated;
    public event Action<ChunkEventArgs> OnChunkAdded;

    /// <summary>Baked navmesh tile landed in the mesh. May fire on a baker thread.</summary>
    public event Action<int, int, DotRecast.Detour.DtMeshData> OnNavmeshTileAdded;

    /// <summary>Navmesh tile evicted (LRU).</summary>
    public event Action<int, int> OnNavmeshTileRemoved;

    public Action<LinesEventArgs> OnLinesAdded;
    public Action<SphereEventArgs> OnSphereAdded;

    /// <summary>
    /// Geometry-backed search (MPQ triangle world + PathGraph). Null in a
    /// disk-only run: see <see cref="geometryUnavailable"/>.
    /// </summary>
    private Search? search { get; set; }

    private NavmeshPathfinder navmeshPathfinder;
    private float navmeshMapId = -1;
    private bool? lastStartIndoors;

    /// <summary>
    /// Continent of the active query, tracked here rather than read off
    /// <see cref="search"/> so a disk-only run still knows where it is.
    /// </summary>
    private float activeMapId = -1;

    private Vector4 activeFrom;
    private Vector4 activeTarget;

    /// <summary>
    /// Continents whose geometry could not be opened - no client archives
    /// installed, or archives that do not carry this continent (a wrath client
    /// has no Pandaria). The navmesh answers from baked tiles alone, so this is
    /// a normal operating mode, not a failure: post-Cata clients are tens of GB
    /// and there is no reason to keep one installed just to path over tiles that
    /// are already baked. Remembered per continent so a missing client costs one
    /// archive-open attempt instead of one per query.
    /// </summary>
    private readonly HashSet<float> geometryUnavailable = [];

    /// <summary>True when this continent is pathing off baked tiles with no game files.</summary>
    public bool DiskOnly => search == null && activeMapId >= 0;

    private readonly Lock areaGridLock = new();
    private readonly Dictionary<string, AreaGrid?> areaGrids = new();
    private readonly Dictionary<string, NavmeshPathfinder?> queryNavmesh = new();

    /// <summary>
    /// Selects the in-process engine. Runtime-settable so the benchmark can
    /// A/B both engines without a server restart.
    /// </summary>
    public PathingEngine Engine { get; set; } = PathingEngine.Navmesh;

    public NavmeshPathfinder NavmeshPathfinder => navmeshPathfinder;

    /// <summary>
    /// Displaces interior waypoints by up to this many yards so repeated trips
    /// over the same route do not retrace an identical line. 0 disables it.
    /// Applied to the next navmesh query.
    /// </summary>
    public float PathJitterYards { get; set; }

    /// <summary>Seed for <see cref="PathJitterYards"/>; null is non-deterministic.</summary>
    public int? PathJitterSeed { get; set; }

    /// <summary>
    /// Per-request edge-margin override in yards. Null uses the engine default
    /// (PPATHER_PATH_EDGE_MARGIN); 0 disables the push for the request.
    /// Applied to the next navmesh query.
    /// </summary>
    /// <summary>
    /// When true, the next navmesh query ignores authored road/danger CostZones (uniform 1.0 terrain cost),
    /// producing the true shortest straight-line 3D path (e.g. for ghosts who cannot aggro mobs).
    /// </summary>
    public bool IgnoreCostZones { get; set; }

    public float? PathEdgeMarginYards { get; set; }

    /// <summary>
    /// Re-reads the authored road / danger zone files for the active continent.
    /// Takes effect on the next query - the navmesh itself is untouched, so
    /// there is no rebake and no cache invalidation.
    /// </summary>
    public bool ReloadCostZones()
    {
        if (navmeshPathfinder == null || activeMapId < 0)
        {
            return false;
        }

        string continent = ContinentDB.IdToName[activeMapId];

        // All or nothing. These files are hand-editable and the watcher can fire
        // mid-write, so a partial read is expected rather than exceptional -
        // applying it would quietly delete the user's authored zones. Keeping
        // the working set and complaining is the safe failure.
        if (!CostZoneLoader.TryLoad(logger, dataConfig.Road, continent, out CostZones loaded,
            roadFactor: queryOptions.RoadFactor,
            roadCoreHalfWidth: queryOptions.RoadCore))
        {
            logger.LogWarning(
                "Cost zones for {Continent} were not reloaded: at least one file is unreadable or invalid. Previous zones stay in effect.",
                continent);
            return false;
        }

        navmeshPathfinder.Zones = loaded;
        return true;
    }

    /// <summary>A continent is active and queries can be answered - with or without geometry.</summary>
    public bool Initialised => activeMapId >= 0;

    public bool IsSearching { get; set; }

    public Vector4 SearchFrom => activeFrom;
    public Vector4 SearchTo => activeTarget;
    public Vector3 ClosestLocation => search?.PathGraph?.ClosestSpot?.Loc ?? Vector3.Zero;
    public Vector3 PeekLocation => search?.PathGraph?.PeekSpot?.Loc ?? Vector3.Zero;

    public HashSet<Vector4> TestPoints => search?.PathGraph?.TestPoints ?? [];

    public HashSet<Vector3> BlockedPoints => search?.PathGraph?.BlockedPoints ?? [];

    public PPatherService(ILogger<PPatherService> logger, DataConfig dataConfig, WorldMapAreaDB worldMapAreaDB,
        IOptions<NavmeshBakeOptions> bakeOptions, IOptions<NavmeshQueryOptions> queryOptions)
    {
        this.dataConfig = dataConfig;
        this.logger = logger;
        this.worldMapAreaDB = worldMapAreaDB;
        this.bakeOptions = bakeOptions.Value;
        this.queryOptions = queryOptions.Value;
        ContinentDB.Init(worldMapAreaDB.Values);

        MPQSelfTest();
        StartZoneWatcher();
    }

    // --- Authored cost zone hot reload ----------------------------------

    /// <summary>
    /// Coalescing window for zone file edits. One save from the map UI writes a
    /// road file and a danger file, and most editors emit several events per
    /// write, so reloading per event would reload four or five times for one
    /// logical edit.
    /// </summary>
    private const int ZoneReloadDebounceMs = 500;

    private System.IO.FileSystemWatcher? zoneWatcher;
    private Timer? zoneReloadDebounce;

    /// <summary>
    /// Reloads authored zones whenever their files change on disk, whoever
    /// wrote them. The map UI already calls the reload endpoint after saving,
    /// but hand edits, scripts and the DangerZoneGenerator utility do not -
    /// without this they take effect only after a restart.
    ///
    /// Zones are query-time only, so this is a pointer swap: no rebake, no
    /// navmesh invalidation.
    /// </summary>
    private void StartZoneWatcher()
    {
        string root = dataConfig.Road;
        if (!System.IO.Directory.Exists(root))
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Cost zone watcher not started: {Root} does not exist.", root);
            }
            return;
        }

        try
        {
            zoneReloadDebounce = new Timer(_ => ReloadZonesFromDisk(), null, Timeout.Infinite, Timeout.Infinite);

            zoneWatcher = new System.IO.FileSystemWatcher(root, "*.json")
            {
                IncludeSubdirectories = true, // dangerzone/ lives under road/
                NotifyFilter = System.IO.NotifyFilters.LastWrite | System.IO.NotifyFilters.FileName | System.IO.NotifyFilters.Size,
            };

            zoneWatcher.Changed += OnZoneFileChanged;
            zoneWatcher.Created += OnZoneFileChanged;
            zoneWatcher.Deleted += OnZoneFileChanged;
            zoneWatcher.Renamed += OnZoneFileChanged;
            zoneWatcher.Error += (_, e) =>
                logger.LogWarning(e.GetException(), "Cost zone watcher error; edits may need a manual reload.");

            zoneWatcher.EnableRaisingEvents = true;
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Cost zone watcher live on {Root}.", root);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not start the cost zone watcher; use the reload endpoint instead.");
            zoneWatcher?.Dispose();
            zoneWatcher = null;
        }
    }

    private void OnZoneFileChanged(object sender, System.IO.FileSystemEventArgs e) =>
        zoneReloadDebounce?.Change(ZoneReloadDebounceMs, Timeout.Infinite);

    /// <summary>
    /// Timer callback. Must never throw: an escaping exception on a timer
    /// thread takes the process down.
    /// </summary>
    private void ReloadZonesFromDisk()
    {
        try
        {
            if (ReloadCostZones())
            {
                logger.LogInformation("Cost zones reloaded from disk.");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Reloading cost zones from disk failed; the previous zones stay in effect.");
        }
    }

    public void Dispose()
    {
        if (zoneWatcher != null)
        {
            zoneWatcher.EnableRaisingEvents = false;
            zoneWatcher.Dispose();
            zoneWatcher = null;
        }

        zoneReloadDebounce?.Dispose();
        zoneReloadDebounce = null;

        lock (areaGridLock)
        {
            foreach (NavmeshPathfinder? nav in queryNavmesh.Values)
            {
                nav?.Dispose();
            }
            queryNavmesh.Clear();
        }
    }

    public void Reset()
    {
        // A bulk bake holds the tile cache and the geometry world for as long as
        // it runs - tearing them down underneath it cancels the job. The Leaflet
        // page calls Reset on every load, so without this a browser refresh
        // silently kills a multi-hour bake.
        if (bakeStatus.Running)
        {
            logger.LogInformation("Reset skipped: a navmesh bake is running.");
            return;
        }

        navmeshPathfinder?.Dispose();
        navmeshPathfinder = null;
        navmeshMapId = -1;
        activeMapId = -1;

        if (search == null)
            return;

        search.Clear();
        search = null;
    }

    public void Initialise(float mapId)
    {
        if (activeMapId == mapId && (search != null || geometryUnavailable.Contains(mapId)))
        {
            return;
        }

        if (activeMapId >= 0 && activeMapId != mapId)
        {
            Reset();
        }

        activeMapId = mapId;

        if (geometryUnavailable.Contains(mapId))
        {
            return;
        }

        try
        {
            search = new Search(mapId, logger, dataConfig);
            search.PathGraph.triangleWorld.NotifyChunkAdded = ChunkAdded;
        }
        catch (Exception e) when (Engine == PathingEngine.Navmesh)
        {
            // Disk-only fallback. The navmesh engine reads baked tiles straight
            // off disk and never needs the client, so a missing or wrong-era
            // archive set is recoverable here - but only for Navmesh: SpotAStar
            // walks the triangle world itself and has nothing to fall back to,
            // hence the `when` filter rethrowing for it.
            geometryUnavailable.Add(mapId);
            search = null;

            logger.LogWarning(
                "No usable geometry for {Continent} ({Message}). Pathing disk-only over baked navmesh tiles; " +
                "baking and SpotAStar are unavailable for this continent.",
                ContinentDB.IdToName.TryGetValue(mapId, out string? name) ? name : mapId.ToString(),
                e.Message);
        }
    }

    public bool MPQSelfTest()
    {
        string[] mpqFiles = MPQTriangleSupplier.GetArchiveNames(dataConfig);
        if (mpqFiles.Length == 0)
        {
            logger.LogInformation("No MPQ files found, refer to the Readme to download them!");
            return false;
        }

        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("MPQ files exist. {MpqFiles}", string.Join(' ', mpqFiles));

        return true;
    }

    /// <summary>Baked navmesh tiles on disk for one continent of the active era.</summary>
    public readonly record struct NavmeshCoverage(string Continent, string Hash, string CacheDir, int Tiles);

    /// <summary>
    /// What <see cref="SelfTest"/> found. <see cref="Ok"/> is the single yes/no; the rest
    /// is there so a failure says which era and which directory were looked at, instead of
    /// a bare false.
    /// </summary>
    public sealed record SelfTestReport(
        bool Ok, string Engine, string Exp, string Era, string Detail,
        bool MpqPresent, int TotalTiles, NavmeshCoverage[] Continents);

    /// <summary>
    /// Per-continent baked tile counts for the active era. Counts files only - never loads
    /// a mesh - so it is cheap enough for a health endpoint.
    /// </summary>
    public NavmeshCoverage[] GetNavmeshCoverage()
    {
        List<string> continents = KnownWorldContinents();
        NavmeshCoverage[] result = new NavmeshCoverage[continents.Count];

        for (int i = 0; i < continents.Count; i++)
        {
            string dir = NavmeshCacheDir(continents[i]);
            int tiles = System.IO.Directory.Exists(dir)
                ? System.IO.Directory.EnumerateFiles(dir, "*.dnm").Count()
                : 0;

            result[i] = new(continents[i], System.IO.Path.GetFileName(dir), dir, tiles);
        }

        return result;
    }

    /// <summary>
    /// Can this install actually path? The answer depends on the engine, which is why it
    /// is not <see cref="MPQSelfTest"/> any more: the navmesh engine reads baked tiles and
    /// treats game archives as optional, so on a tiles-only install (or any CASC client)
    /// the MPQ check reports a failure that does not exist. SpotAStar has no tile cache to
    /// fall back on, so for it the archives really are the answer.
    /// </summary>
    public SelfTestReport SelfTest()
    {
        string era = DataConfig.ClientEra(dataConfig.Exp);
        bool mpq = MPQTriangleSupplier.GetArchiveNames(dataConfig).Length > 0;

        if (Engine != PathingEngine.Navmesh)
        {
            return new(mpq, Engine.ToString(), dataConfig.Exp, era,
                mpq
                    ? "SpotAStar: game archives present."
                    : $"SpotAStar needs game archives in {dataConfig.MPQ}; none found.",
                mpq, 0, []);
        }

        NavmeshCoverage[] coverage = GetNavmeshCoverage();
        int total = 0;
        for (int i = 0; i < coverage.Length; i++)
        {
            total += coverage[i].Tiles;
        }

        if (total == 0)
        {
            string detail =
                $"No baked navmesh tiles for era '{era}' under {dataConfig.Navmesh}. " +
                $"Download them (scripts/download-navmesh.ps1 -Era {era}) or bake with --bake=all.";

            logger.LogWarning("Navmesh self-test FAILED: {Detail}", detail);
            return new(false, Engine.ToString(), dataConfig.Exp, era, detail, mpq, 0, coverage);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            foreach (NavmeshCoverage c in coverage)
            {
                logger.LogInformation("Navmesh {Era}/{Continent}/{Hash}: {Tiles} tiles",
                    era, c.Continent, c.Hash, c.Tiles);
            }
        }

        int missing = 0;
        for (int i = 0; i < coverage.Length; i++)
        {
            if (coverage[i].Tiles == 0)
                missing++;
        }

        return new(true, Engine.ToString(), dataConfig.Exp, era,
            missing == 0
                ? $"{total} tiles across {coverage.Length} continent(s)."
                : $"{total} tiles; {missing} of {coverage.Length} continent(s) have none baked.",
            mpq, total, coverage);
    }

    public TriangleCollection GetChunkAt(int grid_x, int grid_y)
    {
        return RequireGeometry().PathGraph.triangleWorld.GetChunkAt(grid_x, grid_y);
    }

    /// <summary>Triangle world of the active continent; null in a disk-only run.</summary>
    public ChunkedTriangleCollection? TriangleWorld => search?.PathGraph.triangleWorld;

    public IEnumerable<Spot> GetSpots()
    {
        return search == null ? [] : search.PathGraph.SpotManager.AllSpots();
    }

    /// <summary>
    /// The geometry-backed search, or a clear failure. For the operations that
    /// genuinely cannot work off baked tiles alone - baking, SpotAStar, spot
    /// graph authoring - so they report the missing client instead of throwing
    /// NullReferenceException somewhere deeper.
    /// </summary>
    private Search RequireGeometry() =>
        search ?? throw new InvalidOperationException(
            $"This operation needs the game archives for " +
            $"{(ContinentDB.IdToName.TryGetValue(activeMapId, out string? n) ? n : activeMapId.ToString())}, " +
            $"which are not available in {dataConfig.MPQ}. Baked navmesh tiles alone " +
            $"support path and height queries, not baking or SpotAStar.");

    public void ChunkAdded(ChunkEventArgs e)
    {
        OnChunkAdded?.Invoke(e);
    }

    public Vector4[] CreateLocations(LineArgs lines)
    {
        Vector4[] result = new Vector4[lines.Spots.Length];
        Span<Vector4> span = result.AsSpan();

        for (int i = 0; i < span.Length; i++)
        {
            Vector3 spot = lines.Spots[i];
            span[i] = ToWorld(lines.MapId, spot.X, spot.Y, spot.Z);
        }

        return result;
    }

    public Vector4 ToWorld(int uiMap, float mapX, float mapY, float z = 0)
    {
        if (!worldMapAreaDB.TryGet(uiMap, out WorldMapArea wma))
            return Vector4.Zero;

        float worldX = wma.ToWorldX(mapY);
        float worldY = wma.ToWorldY(mapX);

        Initialise(wma.MapID);

        return search?.CreateWorldLocation(worldX, worldY, z, wma.MapID, null)
            ?? NavmeshWorldLocation(worldX, worldY, z, wma.MapID);
    }

    public Vector4 ToWorldZ(int uiMap, float x, float y, float z, bool? startIndoors = null)
    {
        if (!worldMapAreaDB.TryGet(uiMap, out WorldMapArea wma))
            return Vector4.Zero;

        Initialise(wma.MapID);

        if (startIndoors.HasValue)
            lastStartIndoors = startIndoors;

        return search?.CreateWorldLocation(x, y, z, wma.MapID, startIndoors)
            ?? NavmeshWorldLocation(x, y, z, wma.MapID);
    }

    /// <summary>
    /// Surface height from the baked navmesh, for when there is no triangle world
    /// to run <see cref="Search.CreateWorldLocation"/> against. Coarser than the
    /// geometry path - it cannot apply the canopy/indoor heuristics, only the
    /// walkable surface the navmesh already encodes - which is the right trade
    /// when the alternative is no answer at all. A non-zero caller z is kept as
    /// given, matching the geometry path's treatment of an explicit height.
    /// </summary>
    private Vector4 NavmeshWorldLocation(float worldX, float worldY, float z, float mapId)
    {
        if (z != 0)
        {
            return new(worldX, worldY, z, mapId);
        }

        string continent = ContinentDB.IdToName[mapId];
        NavmeshPathfinder? nav = GetQueryNavmesh(continent, mapId);

        return nav != null && nav.TryGetHeight(worldX, worldY, out float found)
            ? new(worldX, worldY, found, mapId)
            : new(worldX, worldY, 0, mapId);
    }

    public int GetMapId(int uiMap)
    {
        return worldMapAreaDB.GetMapId(uiMap);
    }

    public Vector3 ToLocal(Vector3 world, float mapId, int uiMapId)
    {
        WorldMapArea wma = worldMapAreaDB.GetWorldMapArea(world.X, world.Y, (int)mapId, uiMapId);
        return new Vector3(wma.ToMapY(world.Y), wma.ToMapX(world.X), world.Z);
    }

    public Path DoSearch(SearchStrategy searchType)
    {
        SearchBegin?.Invoke();
        IsSearching = true;

        Path path = Engine == PathingEngine.Navmesh
            ? NavmeshSearch()
            : RequireGeometry().DoSearch(searchType);

        IsSearching = false;
        OnPathCreated?.Invoke(path);
        return path;
    }

    private readonly object navSearchLock = new();

    private Path NavmeshSearch()
    {
        lock (navSearchLock)
        {
            EnsureNavmeshPathfinder();
            if (navmeshPathfinder == null)
            {
                return null!;
            }

            navmeshPathfinder.JitterYards = PathJitterYards;
            navmeshPathfinder.JitterSeed = PathJitterSeed;
            navmeshPathfinder.EdgeMarginYards = PathEdgeMarginYards ?? queryOptions.EdgeMargin;

            Vector3 from = activeFrom.AsVector3();
            Vector3 to = activeTarget.AsVector3();

            // Let NavmeshEndpointResolver.TryResolveColumn pick the right floor when
            // z == 0 (respecting startIndoors and vertical headroom) instead of letting
            // legacy Search.CreateWorldLocation snap indoor points onto mountain roofs.
            CostZones savedZones = navmeshPathfinder.Zones;
            if (IgnoreCostZones)
                navmeshPathfinder.Zones = CostZones.Empty;
            try
            {
                return FindPathWithStairBridges(navmeshPathfinder, from, to, lastStartIndoors);
            }
            finally
            {
                navmeshPathfinder.Zones = savedZones;
            }
        }
    }

    public bool TryScanObstacleFan3D(
        int uiMap,
        bool startIndoors,
        Vector3 worldPos,
        float facingRad,
        float rangeYd,
        out float frontClearYd,
        out float leftClearYd,
        out float rightClearYd)
    {
        frontClearYd = rangeYd;
        leftClearYd = rangeYd;
        rightClearYd = rangeYd;

        if (Engine != PathingEngine.Navmesh)
            return false;

        if (!System.Threading.Monitor.TryEnter(navSearchLock, 0))
            return false;

        try
        {
            NavmeshPathfinder? nav = navmeshPathfinder;
            if (nav == null)
                return false;

            return nav.TryScanObstacleFan3D(
                worldPos, facingRad, startIndoors, rangeYd,
                out frontClearYd, out leftClearYd, out rightClearYd);
        }
        finally
        {
            System.Threading.Monitor.Exit(navSearchLock);
        }
    }

    private static float DistXY(Vector3 a, Vector3 b) =>
        MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>
    /// Universal 3D navmesh pathfinder wrapper that automatically bridges narrow spiral staircases,
    /// doorway archways, or multi-floor thresholds where Recast erosion splits adjacent walkable
    /// polygons by a few yards (e.g. 4-story underground taverns, towers, keeps) without per-map
    /// hardcoding or rebaking tiles. Zero overhead when direct Detour FindPath already reaches goal.
    /// </summary>
    private Path? FindPathWithStairBridges(NavmeshPathfinder nav, Vector3 from, Vector3 to, bool? startIndoors)
    {
        Path? direct = nav.FindPath(from, to, startIndoors);
        bool startOk = direct != null && direct.locations.Count >= 2 &&
            (from.Z == 0f || MathF.Abs(direct.locations[0].Z - from.Z) <= 5.0f);
        if (startOk && direct != null)
        {
            Vector3 endPt = direct.locations[^1];
            bool xyOk = DistXY(endPt, to) <= 6.5f;
            bool zOk = to.Z == 0f || MathF.Abs(endPt.Z - to.Z) <= 3.5f;
            if (xyOk && zOk)
                return direct;
        }

        // Case A: approaching/entering a multi-floor building near destination (<= 65yd XY)
        // Case B: trapped inside a disconnected multi-floor building (e.g. spiral basement) trying to exit to a far goal
        Vector3 anchor = (startOk && direct != null) ? direct.locations[^1] : from;
        bool enteringBuilding = DistXY(anchor, to) <= 65f;
        bool exitingBuilding = !enteringBuilding && startIndoors == true && DistXY(from, anchor) <= 55f;
        if (!enteringBuilding && !exitingBuilding)
            return direct;

        // Extract local 3D navmesh triangles around the building pinch zone
        float midX = enteringBuilding ? (anchor.X + to.X) * 0.5f : from.X;
        float midY = enteringBuilding ? (anchor.Y + to.Y) * 0.5f : from.Y;
        float radiusYd = enteringBuilding
            ? Math.Clamp(DistXY(anchor, to) * 0.65f + 28f, 36f, 64f)
            : 56f;

        List<Vector3> triVerts = new(1024);
        List<Vector3> centers = new(512);
        nav.Tiles.Lock.EnterReadLock();
        try
        {
            DotRecast.Detour.DtNavMesh dtMesh = nav.Tiles.NavMesh;
            float r2 = radiusYd * radiusYd;
            int maxTiles = dtMesh.GetMaxTiles();
            for (int i = 0; i < maxTiles; i++)
            {
                DotRecast.Detour.DtMeshTile? tile = dtMesh.GetTile(i);
                if (tile?.data?.header == null || tile.data.polys == null || tile.data.verts == null)
                    continue;
                float[] tverts = tile.data.verts;
                int polyCount = tile.data.header.polyCount;
                for (int p = 0; p < polyCount; p++)
                {
                    DotRecast.Detour.DtPoly poly = tile.data.polys[p];
                    if (poly == null || poly.vertCount < 3 || poly.GetPolyType() != 0)
                        continue;
                    float cx = 0f, cy = 0f, cz = 0f;
                    for (int k = 0; k < poly.vertCount; k++)
                    {
                        int vi = poly.verts[k] * 3;
                        cy += tverts[vi + 0];
                        cz += tverts[vi + 1];
                        cx += tverts[vi + 2];
                    }
                    float inv = 1f / poly.vertCount;
                    cx *= inv; cy *= inv; cz *= inv;
                    float dx = cx - midX, dy = cy - midY;
                    if (dx * dx + dy * dy > r2)
                        continue;

                    int v0 = poly.verts[0] * 3;
                    Vector3 p0 = new(tverts[v0 + 2], tverts[v0 + 0], tverts[v0 + 1]);
                    for (int k = 1; k + 1 < poly.vertCount; k++)
                    {
                        int v1 = poly.verts[k] * 3;
                        int v2 = poly.verts[k + 1] * 3;
                        Vector3 p1 = new(tverts[v1 + 2], tverts[v1 + 0], tverts[v1 + 1]);
                        Vector3 p2 = new(tverts[v2 + 2], tverts[v2 + 0], tverts[v2 + 1]);
                        triVerts.Add(p0); triVerts.Add(p1); triVerts.Add(p2);
                        centers.Add((p0 + p1 + p2) * (1f / 3f));
                    }
                }
            }
        }
        finally
        {
            nav.Tiles.Lock.ExitReadLock();
        }

        int triCount = centers.Count;
        if (triCount < 2 || triCount > 4500)
            return direct;

        static (int, int, int) Quantize(Vector3 p) =>
            ((int)MathF.Round(p.X * 20f), (int)MathF.Round(p.Y * 20f), (int)MathF.Round(p.Z * 20f));

        Dictionary<(int, int, int), List<int>> vmap = new(triCount * 2);
        for (int t = 0; t < triCount; t++)
        {
            for (int k = 0; k < 3; k++)
            {
                var q = Quantize(triVerts[t * 3 + k]);
                if (!vmap.TryGetValue(q, out var list))
                {
                    list = new List<int>(4);
                    vmap[q] = list;
                }
                list.Add(t);
            }
        }

        HashSet<int>[] triAdj = new HashSet<int>[triCount];
        for (int t = 0; t < triCount; t++) triAdj[t] = new HashSet<int>();
        foreach (var list in vmap.Values)
        {
            for (int i = 0; i < list.Count; i++)
            {
                for (int j = i + 1; j < list.Count; j++)
                {
                    triAdj[list[i]].Add(list[j]);
                    triAdj[list[j]].Add(list[i]);
                }
            }
        }

        int[] compOf = new int[triCount];
        Array.Fill(compOf, -1);
        List<List<int>> comps = new();
        List<List<(Vector3 pos, int tri)>> compVerts = new();
        Queue<int> bfs = new();

        for (int i = 0; i < triCount; i++)
        {
            if (compOf[i] >= 0) continue;
            int cid = comps.Count;
            List<int> comp = new();
            Dictionary<(int, int, int), (Vector3 pos, int tri)> uniq = new();
            compOf[i] = cid;
            bfs.Enqueue(i);
            while (bfs.Count > 0)
            {
                int u = bfs.Dequeue();
                comp.Add(u);
                for (int k = 0; k < 3; k++)
                {
                    Vector3 vp = triVerts[u * 3 + k];
                    uniq.TryAdd(Quantize(vp), (vp, u));
                }
                foreach (int nb in triAdj[u])
                {
                    if (compOf[nb] < 0)
                    {
                        compOf[nb] = cid;
                        bfs.Enqueue(nb);
                    }
                }
            }
            comps.Add(comp);
            compVerts.Add(new List<(Vector3, int)>(uniq.Values));
        }

        int FindNearestTri(Vector3 targetPt, bool useZ)
        {
            int bestTri = -1;
            float bestScore = 14f * 14f;
            for (int t = 0; t < triCount; t++)
            {
                Vector3 c = centers[t];
                float dx = c.X - targetPt.X;
                float dy = c.Y - targetPt.Y;
                float dz = useZ ? (c.Z - targetPt.Z) * 3.0f : 0f;
                float s = dx * dx + dy * dy + dz * dz;
                if (s < bestScore)
                {
                    bestScore = s;
                    bestTri = t;
                }
            }
            return bestTri;
        }

        int anchorTri = FindNearestTri(enteringBuilding ? anchor : from, (enteringBuilding ? anchor.Z : from.Z) != 0f);
        if (anchorTri < 0)
            return direct;

        int startComp = compOf[anchorTri];
        int goalTri = enteringBuilding ? FindNearestTri(to, to.Z != 0f) : -1;
        int goalComp = (goalTri >= 0) ? compOf[goalTri] : -1;
        if (enteringBuilding && (goalComp < 0 || startComp == goalComp))
            return direct;

        // Connect adjacent components across real narrow doorway/stair gaps (dxy <= 5.6yd, |dz| <= 2.6yd)
        int numComps = comps.Count;
        List<(int toComp, float cost, Vector3 ptA, int triA, Vector3 ptB, int triB)>[] cAdj =
            new List<(int, float, Vector3, int, Vector3, int)>[numComps];
        for (int c = 0; c < numComps; c++) cAdj[c] = new();

        for (int a = 0; a < numComps; a++)
        {
            var vaList = compVerts[a];
            for (int b = a + 1; b < numComps; b++)
            {
                var vbList = compVerts[b];
                float bestD = float.MaxValue;
                Vector3 bestPa = default, bestPb = default;
                int bestTa = -1, bestTb = -1;
                for (int i = 0; i < vaList.Count; i++)
                {
                    Vector3 pa = vaList[i].pos;
                    for (int j = 0; j < vbList.Count; j++)
                    {
                        Vector3 pb = vbList[j].pos;
                        float dz = MathF.Abs(pa.Z - pb.Z);
                        if (dz > 2.6f) continue;
                        float dxy = DistXY(pa, pb);
                        if (dxy > 5.6f) continue;
                        float d3 = MathF.Sqrt(dxy * dxy + dz * dz);
                        if (d3 < bestD)
                        {
                            bestD = d3;
                            bestPa = pa; bestTa = vaList[i].tri;
                            bestPb = pb; bestTb = vbList[j].tri;
                        }
                    }
                }
                if (bestTa >= 0)
                {
                    cAdj[a].Add((b, bestD + 0.5f, bestPa, bestTa, bestPb, bestTb));
                    cAdj[b].Add((a, bestD + 0.5f, bestPb, bestTb, bestPa, bestTa));
                }
            }
        }

        // Dijkstra shortest component bridge chain
        float[] dist = new float[numComps];
        int[] prevC = new int[numComps];
        (Vector3 ptA, int triA, Vector3 ptB, int triB)[] prevEdge = new (Vector3, int, Vector3, int)[numComps];
        Array.Fill(dist, float.MaxValue);
        Array.Fill(prevC, -1);
        dist[startComp] = 0f;
        PriorityQueue<int, float> pq = new();
        pq.Enqueue(startComp, 0f);

        while (pq.Count > 0)
        {
            int u = pq.Dequeue();
            if (enteringBuilding && u == goalComp) break;
            foreach (var edge in cAdj[u])
            {
                float nd = dist[u] + edge.cost;
                if (nd < dist[edge.toComp])
                {
                    dist[edge.toComp] = nd;
                    prevC[edge.toComp] = u;
                    prevEdge[edge.toComp] = (edge.ptA, edge.triA, edge.ptB, edge.triB);
                    pq.Enqueue(edge.toComp, nd);
                }
            }
        }

        // If exiting a disconnected indoor building, pick the closest bridge-reachable exterior/street
        // component that has a real Detour path all the way to the far destination!
        Path? exitOuterLeg = null;
        if (exitingBuilding)
        {
            List<(int cid, float d)> reachComps = new();
            for (int c = 0; c < numComps; c++)
            {
                if (c != startComp && prevC[c] >= 0 && comps[c].Count >= 8)
                    reachComps.Add((c, dist[c]));
            }
            reachComps.Sort((a, b) => a.d.CompareTo(b.d));
            foreach (var (cid, _) in reachComps)
            {
                Vector3 rep = prevEdge[cid].ptB;
                Path? outer = nav.FindPath(rep, to, false);
                if (outer != null && outer.locations.Count >= 2 &&
                    MathF.Abs(outer.locations[0].Z - rep.Z) <= 5.0f &&
                    DistXY(outer.locations[^1], to) <= 8.0f &&
                    (to.Z == 0f || MathF.Abs(outer.locations[^1].Z - to.Z) <= 4.0f))
                {
                    goalComp = cid;
                    goalTri = prevEdge[cid].triB;
                    exitOuterLeg = outer;
                    break;
                }
            }
        }

        if (goalComp < 0 || prevC[goalComp] < 0)
        {
            Path? wmoPath = TryFindWmoStairPath(nav, from, to, exitingBuilding);
            return wmoPath ?? direct;
        }

        List<(int toComp, Vector3 ptA, int triA, Vector3 ptB, int triB)> chain = new();
        for (int cur = goalComp; cur != startComp; cur = prevC[cur])
        {
            var e = prevEdge[cur];
            chain.Add((cur, e.ptA, e.triA, e.ptB, e.triB));
            if (chain.Count > 10) return direct;
        }
        chain.Reverse();

        List<Vector3> stitched = new(128);
        static void AppendDedupe(List<Vector3> dst, Vector3 p)
        {
            if (dst.Count == 0 || Vector3.Distance(dst[^1], p) > 0.35f)
                dst.Add(p);
        }

        void AppendTriRoute(int startTri, int endTri)
        {
            if (startTri == endTri)
            {
                AppendDedupe(stitched, centers[endTri]);
                return;
            }
            Dictionary<int, int> parent = new() { [startTri] = -1 };
            Queue<int> q = new();
            q.Enqueue(startTri);
            bool found = false;
            while (q.Count > 0)
            {
                int u = q.Dequeue();
                if (u == endTri) { found = true; break; }
                foreach (int nb in triAdj[u])
                {
                    if (!parent.ContainsKey(nb))
                    {
                        parent[nb] = u;
                        q.Enqueue(nb);
                    }
                }
            }
            if (!found) return;
            List<int> seq = new();
            for (int cur = endTri; cur >= 0; cur = parent[cur]) seq.Add(cur);
            seq.Reverse();
            for (int i = 0; i < seq.Count; i++)
                AppendDedupe(stitched, centers[seq[i]]);
        }

        // First leg: from -> interior centroid of first bridge triangle (avoids hugging doorway wall vertices)
        Vector3 firstGate = centers[chain[0].triA];
        Path? firstLeg = nav.FindPath(from, firstGate, startIndoors);
        bool firstLegOk = firstLeg != null && firstLeg.locations.Count >= 2 &&
            (from.Z == 0f || MathF.Abs(firstLeg.locations[0].Z - from.Z) <= 5.0f) &&
            DistXY(firstLeg.locations[^1], firstGate) <= 7.0f &&
            MathF.Abs(firstLeg.locations[^1].Z - firstGate.Z) <= 3.5f;
        if (firstLegOk && firstLeg != null)
        {
            foreach (Vector3 p in firstLeg.locations) AppendDedupe(stitched, p);
        }
        else
        {
            if (startOk && direct != null)
            {
                foreach (Vector3 p in direct.locations) AppendDedupe(stitched, p);
            }
            AppendTriRoute(anchorTri, chain[0].triA);
        }

        // Stitch each bridge hop using INTERIOR triangle centroids (never wall-edge boundary vertices!)
        // so the character threads dead-center through narrow spiral archways without bouncing on jambs.
        for (int h = 0; h < chain.Count; h++)
        {
            var hop = chain[h];
            Vector3 cA = centers[hop.triA];
            Vector3 cB = centers[hop.triB];
            AppendDedupe(stitched, cA);
            AppendDedupe(stitched, (cA + cB) * 0.5f);
            AppendDedupe(stitched, cB);

            if (h + 1 == chain.Count && exitOuterLeg != null)
            {
                foreach (Vector3 p in exitOuterLeg.locations) AppendDedupe(stitched, p);
                break;
            }

            Vector3 nextPt = (h + 1 < chain.Count) ? centers[chain[h + 1].triA] : to;
            int nextTri = (h + 1 < chain.Count) ? chain[h + 1].triA : goalTri;

            Path? sub = nav.FindPath(cB, nextPt, true);
            bool subOk = sub != null && sub.locations.Count >= 2 &&
                MathF.Abs(sub.locations[0].Z - cB.Z) <= 3.0f &&
                DistXY(sub.locations[^1], nextPt) <= 6.0f &&
                (nextPt.Z == 0f || MathF.Abs(sub.locations[^1].Z - nextPt.Z) <= 3.5f);
            if (subOk && sub != null)
            {
                foreach (Vector3 p in sub.locations) AppendDedupe(stitched, p);
            }
            else
            {
                AppendTriRoute(hop.triB, nextTri);
            }
        }

        if (exitOuterLeg == null)
            AppendDedupe(stitched, to);
        if (stitched.Count < 2)
            return direct;

        logger.LogInformation(
            "Navmesh stair-bridge stitched {Hops} hops ({Pts} pts) from ({FX:F1},{FY:F1},{FZ:F1}) to ({TX:F1},{TY:F1},{TZ:F1})",
            chain.Count, stitched.Count, from.X, from.Y, from.Z, to.X, to.Y, to.Z);
        return new Path(stitched);
    }

    /// <summary>
    /// Universal wall-free 3D stair pathfinder using 1:1 CASC WMO geometry for narrow spiral
    /// staircases/towers (both ascending into a tower and descending out to a far destination).
    /// </summary>
    private Path? TryFindWmoStairPath(NavmeshPathfinder nav, Vector3 from, Vector3 to, bool exitingBuilding)
    {
        if (!exitingBuilding)
        {
            if (to.Z == 0f || DistXY(from, to) > 55f)
                return null;
            if (from.Z != 0f && MathF.Abs(from.Z - to.Z) < 3.0f)
                return null;
        }

        ChunkedTriangleCollection? tw = null;
        try { tw = RequireGeometry().PathGraph.triangleWorld; }
        catch { return null; }
        if (tw == null)
            return null;

        float midX = exitingBuilding ? from.X : (from.X + to.X) * 0.5f;
        float midY = exitingBuilding ? from.Y : (from.Y + to.Y) * 0.5f;
        float radius = exitingBuilding ? 34f : Math.Clamp(DistXY(from, to) * 0.6f + 22f, 26f, 45f);
        float r2 = radius * radius;

        List<Vector3> walk = new(2048);
        List<(Vector3 p0, Vector3 p1, Vector3 p2, float minX, float maxX, float minY, float maxY, float minZ, float maxZ)> walls = new(2048);
        HashSet<TriangleCollection> seen = new();
        float step = 18f;
        for (float sx = midX - radius; sx <= midX + radius + step * 0.5f; sx += step)
        {
            for (float sy = midY - radius; sy <= midY + radius + step * 0.5f; sy += step)
            {
                TriangleCollection tc = tw.GetVisualChunkAt(sx, sy);
                if (tc == null || !seen.Add(tc))
                    continue;
                var tSpan = tc.TrianglesSpan;
                var vSpan = tc.VerteciesSpan;
                int triCount = tc.TriangleCount;
                for (int i = 0; i < triCount; i++)
                {
                    TriangleCollection.GetTriangleVertices(tSpan, vSpan, i, out Vector3 v0, out Vector3 v1, out Vector3 v2, out TriangleType tType);
                    if ((tType & TriangleType.Object) == 0)
                        continue;
                    float cx = (v0.X + v1.X + v2.X) * (1f / 3f);
                    float cy = (v0.Y + v1.Y + v2.Y) * (1f / 3f);
                    float dx = cx - midX, dy = cy - midY;
                    if (dx * dx + dy * dy > r2)
                        continue;

                    Vector3 n = Vector3.Cross(v1 - v0, v2 - v0);
                    float nl = n.Length();
                    if (nl < 0.16f)
                        continue;
                    float anz = MathF.Abs(n.Z) / nl;
                    if (anz >= 0.45f)
                    {
                        float cz = (v0.Z + v1.Z + v2.Z) * (1f / 3f);
                        walk.Add(new Vector3(cx, cy, cz));
                    }
                    else if (anz < 0.35f && nl > 0.2f)
                    {
                        walls.Add((v0, v1, v2,
                            MathF.Min(v0.X, MathF.Min(v1.X, v2.X)), MathF.Max(v0.X, MathF.Max(v1.X, v2.X)),
                            MathF.Min(v0.Y, MathF.Min(v1.Y, v2.Y)), MathF.Max(v0.Y, MathF.Max(v1.Y, v2.Y)),
                            MathF.Min(v0.Z, MathF.Min(v1.Z, v2.Z)), MathF.Max(v0.Z, MathF.Max(v1.Z, v2.Z))));
                    }
                }
            }
        }

        int count = walk.Count;
        if (count < 4 || count > 24000)
            return null;

        int FindNearest(Vector3 target)
        {
            int best = -1;
            float bestD = float.MaxValue;
            for (int i = 0; i < count; i++)
            {
                Vector3 p = walk[i];
                float d = DistXY(p, target) + (target.Z != 0f ? MathF.Abs(p.Z - target.Z) * 2.0f : 0f);
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }

        bool useExit = exitingBuilding;
        int startIdx = FindNearest(from);
        if (startIdx < 0)
            return null;
        int goalIdx = useExit ? -1 : FindNearest(to);
        if (!useExit)
        {
            if (goalIdx < 0 || startIdx == goalIdx ||
                DistXY(walk[goalIdx], to) > 6.0f ||
                (to.Z != 0f && MathF.Abs(walk[goalIdx].Z - to.Z) > 3.0f))
            {
                // Destination is outside the WMO (e.g. courtyard vendor 40yd away): switch to exit-tower mode!
                useExit = true;
                goalIdx = -1;
            }
        }

        // Spatial hash (2 yd cells)
        Dictionary<(int, int), List<int>> grid = new(count / 2);
        for (int i = 0; i < count; i++)
        {
            var key = ((int)MathF.Floor(walk[i].X * 0.5f), (int)MathF.Floor(walk[i].Y * 0.5f));
            if (!grid.TryGetValue(key, out var list))
            {
                list = new List<int>(8);
                grid[key] = list;
            }
            list.Add(i);
        }

        bool SegHitsWall(Vector3 a, Vector3 b)
        {
            Vector3 oa = new(a.X, a.Y, a.Z + 0.9f);
            Vector3 ob = new(b.X, b.Y, b.Z + 0.9f);
            Vector3 d = ob - oa;
            float minX = MathF.Min(oa.X, ob.X), maxX = MathF.Max(oa.X, ob.X);
            float minY = MathF.Min(oa.Y, ob.Y), maxY = MathF.Max(oa.Y, ob.Y);
            float minZ = MathF.Min(oa.Z, ob.Z), maxZ = MathF.Max(oa.Z, ob.Z);
            for (int wi = 0; wi < walls.Count; wi++)
            {
                var w = walls[wi];
                if (maxX < w.minX || minX > w.maxX || maxY < w.minY || minY > w.maxY || maxZ < w.minZ || minZ > w.maxZ)
                    continue;
                Vector3 e1 = w.p1 - w.p0;
                Vector3 e2 = w.p2 - w.p0;
                Vector3 h = Vector3.Cross(d, e2);
                float det = Vector3.Dot(e1, h);
                if (MathF.Abs(det) < 1e-6f) continue;
                float invD = 1f / det;
                Vector3 s = oa - w.p0;
                float u = invD * Vector3.Dot(s, h);
                if (u < 0f || u > 1f) continue;
                Vector3 q = Vector3.Cross(s, e1);
                float v = invD * Vector3.Dot(d, q);
                if (v < 0f || u + v > 1f) continue;
                float t = invD * Vector3.Dot(e2, q);
                if (t > 0.02f && t < 0.98f)
                    return true;
            }
            return false;
        }

        float[] dist = new float[count];
        int[] prev = new int[count];
        Array.Fill(dist, float.MaxValue);
        Array.Fill(prev, -1);
        dist[startIdx] = 0f;
        PriorityQueue<int, float> pq = new();
        pq.Enqueue(startIdx, 0f);

        while (pq.Count > 0)
        {
            int u = pq.Dequeue();
            float du = dist[u];
            if (!useExit && u == goalIdx)
                break;
            Vector3 pu = walk[u];
            int gx = (int)MathF.Floor(pu.X * 0.5f);
            int gy = (int)MathF.Floor(pu.Y * 0.5f);
            for (int dgx = -1; dgx <= 1; dgx++)
            {
                for (int dgy = -1; dgy <= 1; dgy++)
                {
                    if (!grid.TryGetValue((gx + dgx, gy + dgy), out var bucket))
                        continue;
                    for (int bi = 0; bi < bucket.Count; bi++)
                    {
                        int v = bucket[bi];
                        if (v == u) continue;
                        Vector3 pv = walk[v];
                        float dz = MathF.Abs(pv.Z - pu.Z);
                        if (dz > 0.85f) continue;
                        float dxy = DistXY(pu, pv);
                        if (dxy > 2.4f) continue;
                        float nd = du + MathF.Sqrt(dxy * dxy + dz * dz);
                        if (nd >= dist[v]) continue;
                        if (SegHitsWall(pu, pv)) continue;
                        dist[v] = nd;
                        prev[v] = u;
                        pq.Enqueue(v, nd);
                    }
                }
            }
        }

        Path? outerExitLeg = null;
        if (useExit)
        {
            // Find the lowest reachable WMO ground-floor point (at least 4 yd below start) that connects to `to` via NavMesh!
            float minZ = float.MaxValue;
            for (int i = 0; i < count; i++)
            {
                if (dist[i] < float.MaxValue && walk[i].Z < minZ)
                    minZ = walk[i].Z;
            }
            if (minZ >= from.Z - 3.5f)
                return null;

            List<(int idx, float score)> cands = new();
            for (int i = 0; i < count; i++)
            {
                if (dist[i] < float.MaxValue && walk[i].Z <= minZ + 2.5f)
                {
                    cands.Add((i, DistXY(walk[i], to) + dist[i] * 0.25f));
                }
            }
            cands.Sort((a, b) => a.score.CompareTo(b.score));
            HashSet<(int, int)> tried = new();
            foreach (var (idx, _) in cands)
            {
                Vector3 exitPt = walk[idx];
                var cell = ((int)MathF.Floor(exitPt.X * 0.25f), (int)MathF.Floor(exitPt.Y * 0.25f));
                if (!tried.Add(cell)) continue;
                if (tried.Count > 12) break;
                Path? outer = nav.FindPath(exitPt, to, false);
                if (outer != null && outer.locations.Count >= 2 &&
                    MathF.Abs(outer.locations[0].Z - exitPt.Z) <= 5.0f &&
                    DistXY(outer.locations[^1], to) <= 12.0f)
                {
                    goalIdx = idx;
                    outerExitLeg = outer;
                    break;
                }
            }
            if (goalIdx < 0)
                return null;
        }

        if (goalIdx < 0 || prev[goalIdx] < 0)
            return null;

        List<Vector3> raw = new(128);
        for (int cur = goalIdx; cur >= 0; cur = prev[cur])
            raw.Add(walk[cur]);
        raw.Reverse();

        List<Vector3> waypoints = new(64) { raw[0] };
        for (int i = 1; i < raw.Count; i++)
        {
            Vector3 p = raw[i];
            Vector3 last = waypoints[^1];
            if (DistXY(p, last) >= 1.8f || MathF.Abs(p.Z - last.Z) >= 1.4f)
                waypoints.Add(p);
        }
        if (outerExitLeg != null)
        {
            foreach (Vector3 op in outerExitLeg.locations)
            {
                if (Vector3.Distance(waypoints[^1], op) > 0.5f)
                    waypoints.Add(op);
            }
        }
        else if (DistXY(waypoints[^1], to) > 0.5f)
        {
            waypoints.Add(to);
        }

        logger.LogInformation(
            "WMO 1:1 spiral-stair path solved ({Mode}, {Pts} pts, {Dist:F1}yd) from ({FX:F1},{FY:F1},{FZ:F1}) to ({TX:F1},{TY:F1},{TZ:F1})",
            useExit ? "exit" : "enter", waypoints.Count, dist[goalIdx], from.X, from.Y, from.Z, to.X, to.Y, to.Z);
        return new Path(waypoints);
    }

    /// <summary>
    /// Progress of a bulk navmesh bake. Bakes run on a background thread because
    /// a whole continent is tens of thousands of tiles and takes far longer than
    /// any request should.
    /// </summary>
    public sealed class NavmeshBakeStatus
    {
        public bool Running { get; set; }
        public string Scope { get; set; } = string.Empty;
        public string Continent { get; set; } = string.Empty;
        public int AdtTotal { get; set; }
        public int AdtDone { get; set; }
        public int TilesTotal { get; set; }
        public int TilesDone { get; set; }
        public int TilesAlreadyOnDisk { get; set; }
        public double ElapsedSeconds { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    private readonly NavmeshBakeStatus bakeStatus = new();
    private readonly object bakeLock = new();
    private CancellationTokenSource? bakeCts;
    private Task? bakeTask;

    public NavmeshBakeStatus BakeStatus
    {
        get
        {
            lock (bakeLock)
            {
                return new NavmeshBakeStatus
                {
                    Running = bakeStatus.Running,
                    Scope = bakeStatus.Scope,
                    Continent = bakeStatus.Continent,
                    AdtTotal = bakeStatus.AdtTotal,
                    AdtDone = bakeStatus.AdtDone,
                    TilesTotal = bakeStatus.TilesTotal,
                    TilesDone = bakeStatus.TilesDone,
                    TilesAlreadyOnDisk = bakeStatus.TilesAlreadyOnDisk,
                    ElapsedSeconds = bakeStatus.ElapsedSeconds,
                    Message = bakeStatus.Message
                };
            }
        }
    }

    /// <summary>
    /// Starts a background bake. <paramref name="adt"/> null bakes every ADT the
    /// continent actually has terrain for; the WDT's own grid mask is used, so
    /// the open ocean that makes up most of the 64x64 grid is skipped entirely.
    /// A null continent bakes them all in turn.
    /// </summary>
    public bool StartBake(string? continent, (int x, int y)? adt)
    {
        lock (bakeLock)
        {
            if (bakeStatus.Running)
            {
                return false;
            }

            bakeStatus.Running = true;
            bakeStatus.Scope = adt.HasValue ? $"adt {adt.Value.x},{adt.Value.y}"
                : continent is null ? "all continents" : "continent";
            bakeStatus.Continent = continent ?? string.Empty;
            bakeStatus.AdtTotal = bakeStatus.AdtDone = 0;
            bakeStatus.TilesTotal = bakeStatus.TilesDone = bakeStatus.TilesAlreadyOnDisk = 0;
            bakeStatus.ElapsedSeconds = 0;
            bakeStatus.Message = "starting";
        }

        bakeCts = new CancellationTokenSource();
        CancellationToken token = bakeCts.Token;

        bakeTask = Task.Run(() => BakeWorker(continent, adt, token), token);
        return true;
    }

    public bool CancelBake()
    {
        if (bakeCts is null || !bakeStatus.Running)
        {
            return false;
        }

        bakeCts.Cancel();
        return true;
    }

    private void BakeWorker(string? continent, (int x, int y)? adt, CancellationToken token)
    {
        long start = GetTimestamp();

        try
        {
            List<string> continents = continent is null
                ? KnownWorldContinents()
                : [continent];

            foreach (string name in continents)
            {
                token.ThrowIfCancellationRequested();
                BakeContinent(name, adt, token, start);
            }

            SetBakeMessage("done", start);
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Navmesh bake finished: {Scope} - {TilesDone} tiles baked, {OnDisk} already present, {Elapsed:F0}s",
                    bakeStatus.Continent.Length == 0 ? "all continents" : bakeStatus.Continent,
                    bakeStatus.TilesDone, bakeStatus.TilesAlreadyOnDisk, GetElapsedTime(start).TotalSeconds);
            }
        }
        catch (OperationCanceledException)
        {
            SetBakeMessage("cancelled", start);
            logger.LogWarning("Navmesh bake cancelled after {Elapsed:F0}s ({TilesDone} tiles baked)",
                GetElapsedTime(start).TotalSeconds, bakeStatus.TilesDone);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Navmesh bake failed");
            SetBakeMessage("failed: " + ex.Message, start);
        }
        finally
        {
            lock (bakeLock)
            {
                bakeStatus.Running = false;
                bakeStatus.ElapsedSeconds = GetElapsedTime(start).TotalSeconds;
            }
        }
    }

    private void BakeContinent(string name, (int x, int y)? adt, CancellationToken token, long start)
    {
        float mapId = ContinentDB.IdToName.First(kvp => kvp.Value == name).Key;

        Initialise(mapId);

        // Baking reads ADT geometry, so unlike querying it cannot run off the
        // tile cache. Fail here with the reason rather than inside the loop.
        _ = RequireGeometry();

        EnsureNavmeshPathfinder();

        NavmeshTileCache tiles = navmeshPathfinder!.Tiles;

        List<(int x, int y)> adts = adt.HasValue
            ? [adt.Value]
            : TriangleWorld!.ExistingAdts();

        lock (bakeLock)
        {
            bakeStatus.Continent = name;
            bakeStatus.AdtTotal = adts.Count;
            bakeStatus.AdtDone = 0;
        }

        foreach ((int ax, int ay) in adts)
        {
            token.ThrowIfCancellationRequested();

            List<(int tx, int tz)> batch = AdtNavmeshTiles(ax, ay);

            int onDisk = 0;
            foreach ((int tx, int tz) in batch)
            {
                if (tiles.IsTileOnDisk(tx, tz))
                {
                    onDisk++;
                }
            }

            int bakedBefore = tiles.TilesBakedThisSession;

            tiles.BakeBatch(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(batch), token);

            lock (bakeLock)
            {
                bakeStatus.AdtDone++;
                bakeStatus.TilesTotal += batch.Count;

                // Count what actually baked, not what was asked for - tiles
                // already on disk or known empty return immediately.
                bakeStatus.TilesDone += tiles.TilesBakedThisSession - bakedBefore;
                bakeStatus.TilesAlreadyOnDisk += onDisk;
                bakeStatus.ElapsedSeconds = GetElapsedTime(start).TotalSeconds;
                bakeStatus.Message = $"{name} adt {ax},{ay}";
            }
        }

        // A full-continent bake loads every ADT's triangle soup on demand and
        // the geometry cache would otherwise keep it all resident (gigabytes).
        // The tiles are on disk now; drop the geometry so it is not left held.
        tiles.EvictGeometry();
    }

    /// <summary>
    /// Navmesh tiles covering one ADT. Derived from the ADT's world bounds
    /// rather than by scaling indices, because the ADT grid counts down from the
    /// origin while the navmesh grid counts up.
    /// </summary>
    private static List<(int tx, int tz)> AdtNavmeshTiles(int adtX, int adtY)
    {
        ChunkedTriangleCollection.GetAdtWorldBounds(adtX, adtY,
            out float minX, out float minY, out float maxX, out float maxY);

        // Nudge inside the edges so a boundary does not pull in the next ADT.
        const float Inset = 0.5f;
        NavmeshCoords.GetTileIndex(minX + Inset, minY + Inset, out int tx0, out int tz0);
        NavmeshCoords.GetTileIndex(maxX - Inset, maxY - Inset, out int tx1, out int tz1);

        List<(int tx, int tz)> result = [];

        for (int tx = Math.Min(tx0, tx1); tx <= Math.Max(tx0, tx1); tx++)
        {
            for (int tz = Math.Min(tz0, tz1); tz <= Math.Max(tz0, tz1); tz++)
            {
                result.Add((tx, tz));
            }
        }

        return result;
    }

    private void SetBakeMessage(string message, long start)
    {
        lock (bakeLock)
        {
            bakeStatus.Message = message;
            bakeStatus.ElapsedSeconds = GetElapsedTime(start).TotalSeconds;
        }
    }

    /// <summary>
    /// Deletes every cached navmesh tile for a continent, including stale
    /// settings-hash directories from earlier bake parameters. A null continent
    /// clears the lot. Returns bytes freed.
    /// </summary>
    public long ClearNavmeshCache(string? continent)
    {
        if (bakeStatus.Running)
        {
            throw new InvalidOperationException("A bake is running; cancel it first.");
        }

        string root = dataConfig.Navmesh;
        if (!System.IO.Directory.Exists(root))
        {
            return 0;
        }

        // Drop the live mesh first so queries cannot serve tiles that are about
        // to disappear from disk.
        navmeshPathfinder?.Dispose();
        navmeshPathfinder = null;
        navmeshMapId = -1;

        long freed = 0;

        IEnumerable<string> dirs = continent is null
            ? System.IO.Directory.EnumerateDirectories(root)
            : [System.IO.Path.Join(root, continent)];

        foreach (string dir in dirs)
        {
            if (!System.IO.Directory.Exists(dir))
            {
                continue;
            }

            foreach (string file in System.IO.Directory.EnumerateFiles(dir, "*", System.IO.SearchOption.AllDirectories))
            {
                freed += new System.IO.FileInfo(file).Length;
            }

            System.IO.Directory.Delete(dir, recursive: true);
        }

        return freed;
    }

    /// <summary>One baked navmesh tile, with its world footprint.</summary>
    public readonly record struct NavmeshTileInfo(
        int X, int Z, float MinX, float MinY, float MaxX, float MaxY, bool Resident);

    private string NavmeshCacheDir(string continent)
    {
        // The era, not the client name: som, tbc and wrath share one bake.
        string hash = NavmeshSettings.ComputeSettingsHash(
            NavmeshSettings.MeshEra(dataConfig.Exp),
            typeof(NavmeshPathfinder).Assembly.GetName().Version?.ToString() ?? "0",
            bakeOptions.AgentRadius, bakeOptions.AgentMaxClimb, bakeOptions.WalkableSlope,
            bakeOptions.ResolveMinWorldZ(continent));

        return System.IO.Path.Join(dataConfig.Navmesh, continent, hash);
    }

    /// <summary>
    /// Every tile baked to disk for a continent, so the map can show which
    /// ground actually has a navmesh. Reads the cache directly, so it answers
    /// even before the engine has run a query; tiles also stitched into the
    /// live mesh right now are flagged Resident.
    /// </summary>
    public NavmeshTileInfo[] GetNavmeshTiles(string continent)
    {
        string dir = NavmeshCacheDir(continent);
        if (!System.IO.Directory.Exists(dir))
        {
            return [];
        }

        HashSet<(int x, int z)> live = [];
        if (navmeshPathfinder != null)
        {
            foreach ((int x, int z) in navmeshPathfinder.Tiles.ResidentTiles)
            {
                live.Add((x, z));
            }
        }

        List<NavmeshTileInfo> result = [];

        foreach (string file in System.IO.Directory.EnumerateFiles(dir, "tile_*.dnm"))
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(file);

            // tile_{x}_{z}
            string[] parts = name.Split('_');
            if (parts.Length != 3 ||
                !int.TryParse(parts[1], out int tx) ||
                !int.TryParse(parts[2], out int tz))
            {
                continue;
            }

            NavmeshCoords.GetTileWowBounds(tx, tz,
                out float minX, out float minY, out float maxX, out float maxY);

            result.Add(new NavmeshTileInfo(tx, tz, minX, minY, maxX, maxY, live.Contains((tx, tz))));
        }

        return [.. result];
    }

    private void EnsureNavmeshPathfinder()
    {
        if (navmeshPathfinder != null && navmeshMapId == activeMapId)
        {
            return;
        }

        navmeshPathfinder?.Dispose();

        if (!ContinentDB.IdToName.TryGetValue(activeMapId, out string? continent))
        {
            navmeshPathfinder = null;
            navmeshMapId = -1;
            logger.LogWarning("Navmesh skipped: unknown continent id {MapId} (transient resize/loading frame)", activeMapId);
            return;
        }
        string cacheDir = NavmeshCacheDir(continent);

        navmeshPathfinder = new NavmeshPathfinder(logger, TriangleWorld, cacheDir, bakeOptions, queryOptions,
            bakeOptions.ResolveMinWorldZ(continent));
        navmeshPathfinder.Zones = CostZoneLoader.Load(logger, dataConfig.Road, continent,
            roadFactor: queryOptions.RoadFactor,
            roadCoreHalfWidth: queryOptions.RoadCore);
        navmeshPathfinder.Tiles.NotifyTileAdded =
            (x, z, data) => OnNavmeshTileAdded?.Invoke(x, z, data);
        navmeshPathfinder.Tiles.NotifyTileRemoved =
            (x, z) => OnNavmeshTileRemoved?.Invoke(x, z);
        navmeshMapId = activeMapId;

        int bakedTiles = CountBakedTiles(cacheDir);

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Navmesh engine ready for {Continent} ({Mode}) - {Tiles} baked tiles in {CacheDir}",
                continent, search == null ? "disk-only, no game files" : "geometry available", bakedTiles, cacheDir);
        }

        // An empty cache directory with no geometry behind it cannot answer a
        // single query, and every failure downstream reads as "the character is
        // stuck". Said here, once per continent, it is the first line the user
        // sees - and it names the directory that is actually being read, which
        // is the half of the problem a bare tile count would miss.
        if (bakedTiles == 0 && search == null)
        {
            logger.LogError(
                "No baked navmesh tiles for {Continent} in {CacheDir} - pathing on this continent will " +
                "fail every request. Download them (scripts/download-navmesh.ps1 -Era {Era}) or install " +
                "the client archives so tiles can be baked on demand.{OtherHashes}",
                continent, cacheDir, DataConfig.ClientEra(dataConfig.Exp), OtherHashDirs(cacheDir));
        }
    }

    private static int CountBakedTiles(string cacheDir)
    {
        return System.IO.Directory.Exists(cacheDir)
            ? System.IO.Directory.EnumerateFiles(cacheDir, "*.dnm").Count()
            : 0;
    }

    /// <summary>
    /// Sibling settings-hash directories that do hold tiles. Tiles baked under a
    /// different agent config are not wrong, they are invisible (see
    /// PPather/CLAUDE.md), and that failure is indistinguishable from having
    /// never downloaded anything unless the other directory is named.
    /// </summary>
    private static string OtherHashDirs(string cacheDir)
    {
        string? parent = System.IO.Path.GetDirectoryName(cacheDir);
        if (parent == null || !System.IO.Directory.Exists(parent))
        {
            return string.Empty;
        }

        List<string> found = [];
        foreach (string dir in System.IO.Directory.EnumerateDirectories(parent))
        {
            if (!dir.Equals(cacheDir, StringComparison.OrdinalIgnoreCase) &&
                CountBakedTiles(dir) > 0)
            {
                found.Add(System.IO.Path.GetFileName(dir));
            }
        }

        return found.Count == 0
            ? string.Empty
            : $" Tiles exist under a different settings hash ({string.Join(", ", found)}) - " +
              "those were baked with another agent config and cannot be used.";
    }

    public void Save()
    {
        // Nothing to persist without a PathGraph - the navmesh tile cache is
        // already on disk.
        if (search == null)
        {
            return;
        }

        long timestamp = GetTimestamp();

        search.PathGraph.Save();

        if (logger.IsEnabled(LogLevel.Trace))
            logger.LogTrace("Saved GraphChunks {ElapsedMs} ms", GetElapsedTime(timestamp).TotalMilliseconds);
    }

    public void SetLocations(Vector4 from, Vector4 to, bool? startIndoors)
    {
        lastStartIndoors = startIndoors;
        SetLocations(from, to);
    }

    public void SetLocations(Vector4 from, Vector4 to)
    {
        Initialise(from.W);

        activeFrom = from;
        activeTarget = to;

        if (search != null)
        {
            search.From = from;
            search.Target = to;
        }
    }

    public List<Vector3> GetCurrentSearchPath()
    {
        return search == null || search.PathGraph == null
            ? []
            : search.PathGraph.CurrentSearchPath();
    }

    public float TransformMapToWorld(int uiMapId, Vector3[] path)
    {
        float mapId = -1;

        Span<Vector3> span = path;
        for (int i = 0; i < span.Length; i++)
        {
            Vector3 p = span[i];
            if (p.Z != 0)
            {
                mapId = GetMapId(uiMapId);
                break;
            }

            Vector4 world = ToWorld(uiMapId, p.X, p.Y, p.Z);

            span[i] = world.AsVector3();
            mapId = world.W;
        }

        return mapId;
    }

    public void DrawPath(float mapId, ReadOnlySpan<Vector3> path)
    {
        Vector4 from = new(path[0], mapId);
        Vector4 to = new(path[^1], mapId);

        SetLocations(from, to);

        Search geometry = RequireGeometry();

        if (geometry.PathGraph == null)
        {
            geometry.CreatePathGraph(mapId);
        }

        List<Spot> spots = new(path.Length);
        for (int i = 0; i < path.Length; i++)
        {
            Spot spot = new(path[i]);
            spots.Add(spot);
            geometry.PathGraph.CreateSpotsAroundSpot(spot, false, spot);
        }

        OnPathCreated?.Invoke(new(spots));
    }

    /// <summary>
    /// Area id + walkable z at a world (x, y) without touching the game files:
    /// the area id comes from the pre-baked <see cref="AreaGrid"/> and z from the
    /// navmesh when a tile is baked for the point. Opens no MPQ archives, so it
    /// serves a runtime that ships only the navmesh + area-grid artifacts. z is
    /// best-effort - 0 when no navmesh covers the point.
    /// </summary>
    public (int areaId, float z) GetAreaIdAndZ(float mapId, float worldX, float worldY)
    {
        if (!ContinentDB.IdToName.TryGetValue(mapId, out string continent))
        {
            return (0, 0f);
        }

        int areaId = GetAreaGrid(continent)?.GetAreaId(worldX, worldY) ?? 0;

        float z = 0f;
        NavmeshPathfinder? nav = GetQueryNavmesh(continent, mapId);
        if (nav != null && nav.TryGetHeight(worldX, worldY, out float found))
        {
            z = found;
        }

        return (areaId, z);
    }

    /// <summary>
    /// Area id at a world (x, y) from the pre-baked grid alone. The cheap half of
    /// <see cref="GetAreaIdAndZ"/> - route generation tests thousands of points for zone
    /// membership and has no use for the height query that goes with it.
    /// </summary>
    public int GetAreaId(float mapId, float worldX, float worldY)
    {
        return ContinentDB.IdToName.TryGetValue(mapId, out string continent)
            ? GetAreaGrid(continent)?.GetAreaId(worldX, worldY) ?? 0
            : 0;
    }

    /// <summary>
    /// The disk-only navmesh for a map, for callers that want to sample or query it
    /// directly (route generation). Null when nothing is baked for the continent.
    ///
    /// <para>Deliberately the query mesh rather than <see cref="NavmeshPathfinder"/>: it
    /// never bakes and never touches the live search state, so a generator can run without
    /// disturbing - or being disturbed by - the follower's own requests.</para>
    /// </summary>
    public NavmeshPathfinder? GetQueryNavmeshForMap(float mapId)
    {
        return ContinentDB.IdToName.TryGetValue(mapId, out string continent)
            ? GetQueryNavmesh(continent, mapId)
            : null;
    }

    /// <summary>
    /// Connected components of the navmesh polygons covering a world-space AABB, so a
    /// caller can answer "is this point reachable from that one" with an array read instead
    /// of a pathfinding query. See <see cref="NavmeshConnectivity"/>.
    ///
    /// <para>Loads the covering tiles first - a tile that is not resident contributes no
    /// polygons, and its absence would read as "unreachable" rather than as missing data.</para>
    /// </summary>
    public NavmeshConnectivity? BuildConnectivity(float mapId,
        float minWorldX, float minWorldY, float maxWorldX, float maxWorldY)
    {
        NavmeshPathfinder? nav = GetQueryNavmeshForMap(mapId);
        if (nav == null)
            return null;

        NavmeshCoords.GetTileIndex(minWorldX, minWorldY, out int tx0, out int tz0);
        NavmeshCoords.GetTileIndex(maxWorldX, maxWorldY, out int tx1, out int tz1);

        // World x/y descend as detour tile indices ascend, so the corners can arrive in
        // either order; normalise rather than assume. One tile of skirt keeps a component
        // that only connects through the fringe from looking severed.
        int minTileX = System.Math.Min(tx0, tx1) - 1;
        int maxTileX = System.Math.Max(tx0, tx1) + 1;
        int minTileZ = System.Math.Min(tz0, tz1) - 1;
        int maxTileZ = System.Math.Max(tz0, tz1) + 1;

        // When client geometry (e.g. local wowf CASC) is available, bake any missing
        // tiles covering this zone's AABB in parallel so brand-new zones work immediately
        // without requiring a manual full-continent pre-bake.
        if (TriangleWorld != null)
        {
            List<(int tx, int tz)> toBake = [];
            for (int tx = minTileX; tx <= maxTileX; tx++)
            {
                for (int tz = minTileZ; tz <= maxTileZ; tz++)
                {
                    if (NavmeshCoords.IsValidTile(tx, tz) && !nav.Tiles.IsTileOnDisk(tx, tz))
                    {
                        toBake.Add((tx, tz));
                    }
                }
            }

            if (toBake.Count > 0)
            {
                logger.LogInformation("BuildConnectivity: baking {Count} missing tile(s) for map {MapId} from local client...",
                    toBake.Count, mapId);
                nav.Tiles.BakeBatch(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(toBake), CancellationToken.None);
            }
        }

        for (int tx = minTileX; tx <= maxTileX; tx++)
        {
            for (int tz = minTileZ; tz <= maxTileZ; tz++)
            {
                if (!NavmeshCoords.IsValidTile(tx, tz) || !nav.Tiles.IsTileOnDisk(tx, tz))
                    continue;

                NavmeshCoords.GetTileWowBounds(tx, tz,
                    out float bMinX, out float bMinY, out float bMaxX, out float bMaxY);

                Vector3 centre = new((bMinX + bMaxX) / 2f, (bMinY + bMaxY) / 2f, 0f);
                nav.Tiles.EnsureTilesForSegment(centre, centre);
            }
        }

        return NavmeshConnectivity.Build(logger, nav.Tiles,
            minTileX, minTileZ, maxTileX, maxTileZ);
    }

    /// <summary>
    /// Disk-only navmesh for a continent, used purely to answer height queries
    /// without the game files. Reuses the live pathfinding mesh when it already
    /// covers the continent; otherwise builds a world-less (never-baking) one
    /// over the baked tile cache. Null when nothing is baked for the continent.
    /// </summary>
    private NavmeshPathfinder? GetQueryNavmesh(string continent, float mapId)
    {
        if (navmeshPathfinder != null && navmeshMapId == mapId)
        {
            return navmeshPathfinder;
        }

        // When client geometry (e.g. local wowf CASC) is available, use the live
        // geometry-backed NavmeshPathfinder so missing tiles for new zones/continents
        // bake on demand directly from the user's actual client instead of returning null.
        if (MPQTriangleSupplier.GetArchiveNames(dataConfig).Length > 0)
        {
            Initialise(mapId);
            EnsureNavmeshPathfinder();
            if (navmeshPathfinder != null && navmeshMapId == mapId)
            {
                return navmeshPathfinder;
            }
        }

        lock (areaGridLock)
        {
            if (queryNavmesh.TryGetValue(continent, out NavmeshPathfinder? nav))
            {
                return nav;
            }

            string cacheDir = NavmeshCacheDir(continent);
            if (!System.IO.Directory.Exists(cacheDir))
            {
                queryNavmesh[continent] = null;
                logger.LogWarning(
                    "No baked navmesh for {Continent} ({CacheDir}); z unavailable. Bake it with --bake={Continent}.",
                    continent, cacheDir, continent);
                return null;
            }

            nav = new NavmeshPathfinder(logger, null, cacheDir, bakeOptions, queryOptions,
                bakeOptions.ResolveMinWorldZ(continent));
            nav.Zones = CostZoneLoader.Load(logger, dataConfig.Road, continent,
                roadFactor: queryOptions.RoadFactor,
                roadCoreHalfWidth: queryOptions.RoadCore);
            queryNavmesh[continent] = nav;
            return nav;
        }
    }

    private AreaGrid? GetAreaGrid(string continent)
    {
        lock (areaGridLock)
        {
            if (areaGrids.TryGetValue(continent, out AreaGrid? grid))
            {
                return grid;
            }

            string path = System.IO.Path.Combine(dataConfig.AreaGrid, continent + ".grid");
            grid = AreaGrid.Load(path);
            areaGrids[continent] = grid;

            if (grid == null)
            {
                logger.LogWarning(
                    "Area grid missing for {Continent} ({Path}) - area ids unavailable. Bake it with --bake-area={Continent}.",
                    continent, path, continent);
            }

            return grid;
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions subZoneJsonOptions = new()
    {
        Converters = { new SharedLib.Converters.Vector3Converter(true) }
    };

    /// <summary>
    /// The world continents an "all" bake covers (skips instances). Superset
    /// across every supported client - HawaiiMainLand is Pandaria, which only a
    /// Mists client has - so it is filtered per client by
    /// <see cref="KnownWorldContinents"/> rather than used directly.
    /// </summary>
    private static readonly string[] WorldContinents =
    [
        "Azeroth", "Kalimdor", "Expansion01", "Northrend",
        "HawaiiMainLand",    // 870 Pandaria                    - Mists
        "Deephome",          // 646 Deepholm                    - Cataclysm
        "LostIsles",         // 648 The Lost Isles + Kezan      - Cataclysm (goblin start)
        "Gilneas2",          // 654 Gilneas                     - Cataclysm (worgen start)
        "MaelstromZone",     // 730 The Maelstrom               - Cataclysm
        "NewRaceStartZone",  // 860 The Wandering Isle          - Mists (pandaren start)
    ];

    /// <summary>
    /// The subset of <see cref="WorldContinents"/> the loaded client actually
    /// has. Without this an "all" bake throws on the first continent the client
    /// does not know - Pandaria on anything pre-Mists, and equally Northrend on a
    /// vanilla client.
    /// </summary>
    private static List<string> KnownWorldContinents()
    {
        List<string> known = new(WorldContinents.Length);

        foreach (string name in WorldContinents)
        {
            if (ContinentDB.NameToId.ContainsKey(name))
                known.Add(name);
        }

        return known;
    }

    /// <summary>
    /// Bakes, per continent, from the game files: the standalone area-id grid
    /// (<see cref="DataConfig.AreaGrid"/>) queried at runtime without the client,
    /// and the per-area world bounds (<see cref="DataConfig.Subzones"/>, keyed by
    /// map id) consumed by the WorldMapArea generator to disambiguate overlapping
    /// zones. A null continent bakes all.
    /// </summary>
    public bool BuildAreaGrid(string? continent)
    {
        List<string> continents = continent is null
            ? KnownWorldContinents()
            : [continent];

        foreach (string name in continents)
        {
            if (!ContinentDB.NameToId.TryGetValue(name, out float mapId))
            {
                logger.LogWarning("Area data bake: unknown continent {Continent}", name);
                continue;
            }

            Initialise(mapId);

            if (search == null)
            {
                // Area data comes from ADT area ids, not from the navmesh, so
                // there is nothing to extract without the client archives.
                logger.LogWarning(
                    "Area data bake skipped for {Continent}: no game archives in {MPQ}.",
                    name, dataConfig.MPQ);
                continue;
            }

            (AreaGrid grid, SubZoneArea[] subZones) = search.BuildAreaData();

            string gridPath = System.IO.Path.Combine(dataConfig.AreaGrid, name + ".grid");
            grid.Save(gridPath);

            lock (areaGridLock)
            {
                areaGrids[name] = grid;
            }

            System.IO.Directory.CreateDirectory(dataConfig.Subzones);
            string subZonePath = System.IO.Path.Combine(dataConfig.Subzones, $"{(int)mapId}.json");
            System.IO.File.WriteAllText(subZonePath,
                System.Text.Json.JsonSerializer.Serialize(subZones, subZoneJsonOptions));

            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Area data baked for {Continent}: grid {Width}x{Height}, {SubZones} areas -> {GridPath}",
                    name, grid.Width, grid.Height, subZones.Length, gridPath);
            }
        }

        return true;
    }

    public sealed record LocalNavMeshData(
        float[] Center,
        float Radius,
        int TriCount,
        float[] Verts,
        int[] Flags,
        string Continent,
        int ResidentTiles);

    /// <summary>
    /// Extracts walkable 3D triangles from the live local wowf Detour navmesh around a WoW world position.
    /// Automatically bakes any missing tiles around the player on demand so switching to any map works immediately.
    /// </summary>
    public LocalNavMeshData? GetLocalMesh(int uiMapId, float worldX, float worldY, float radiusYd = 52f)
    {
        if (!worldMapAreaDB.TryGet(uiMapId, out WorldMapArea wma))
            return null;

        if (!ContinentDB.IdToName.TryGetValue(wma.MapID, out string? continent))
            return null;

        NavmeshPathfinder? nav = GetQueryNavmesh(continent, wma.MapID);
        if (nav == null)
            return null;

        radiusYd = Math.Clamp(radiusYd, 12f, 180f);

        // Ensure tiles covering [worldX +- radiusYd, worldY +- radiusYd] are baked & loaded.
        NavmeshCoords.GetTileIndex(worldX - radiusYd, worldY - radiusYd, out int tx0, out int tz0);
        NavmeshCoords.GetTileIndex(worldX + radiusYd, worldY + radiusYd, out int tx1, out int tz1);
        int minTx = Math.Min(tx0, tx1);
        int maxTx = Math.Max(tx0, tx1);
        int minTz = Math.Min(tz0, tz1);
        int maxTz = Math.Max(tz0, tz1);

        List<(int tx, int tz)> needed = new();
        for (int tx = minTx; tx <= maxTx; tx++)
        {
            for (int tz = minTz; tz <= maxTz; tz++)
            {
                if (NavmeshCoords.IsValidTile(tx, tz))
                    needed.Add((tx, tz));
            }
        }

        if (needed.Count > 0)
        {
            nav.Tiles.BakeBatch(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(needed), CancellationToken.None);
        }

        DotRecast.Detour.DtNavMesh dtMesh = nav.Tiles.NavMesh;
        float r2 = radiusYd * radiusYd;
        List<float> vertsOut = new(4096);
        List<int> flagsOut = new(512);
        float bestCenterDist2 = float.MaxValue;
        float centerZ = 0f;
        int maxTiles = dtMesh.GetMaxTiles();
        int residentTiles = 0;

        for (int i = 0; i < maxTiles; i++)
        {
            DotRecast.Detour.DtMeshTile? tile = dtMesh.GetTile(i);
            if (tile?.data?.header == null || tile.data.polys == null || tile.data.verts == null)
                continue;
            residentTiles++;

            int ttx = tile.data.header.x;
            int ttz = tile.data.header.y;
            if (ttx < minTx - 1 || ttx > maxTx + 1 || ttz < minTz - 1 || ttz > maxTz + 1)
                continue;

            float[] tverts = tile.data.verts;
            int polyCount = tile.data.header.polyCount;
            for (int p = 0; p < polyCount; p++)
            {
                DotRecast.Detour.DtPoly poly = tile.data.polys[p];
                if (poly == null || poly.vertCount < 3 || poly.GetPolyType() != 0)
                    continue;

                // Quick centroid range check in WoW XY (rc.Z = wow.X, rc.X = wow.Y, rc.Y = wow.Z)
                float cx = 0f, cy = 0f, cz = 0f;
                for (int k = 0; k < poly.vertCount; k++)
                {
                    int vi = poly.verts[k] * 3;
                    cy += tverts[vi + 0];
                    cz += tverts[vi + 1];
                    cx += tverts[vi + 2];
                }
                float inv = 1f / poly.vertCount;
                cx *= inv; cy *= inv; cz *= inv;
                float dx = cx - worldX;
                float dy = cy - worldY;
                float d2 = dx * dx + dy * dy;
                if (d2 > r2)
                    continue;

                if (d2 < bestCenterDist2)
                {
                    bestCenterDist2 = d2;
                    centerZ = cz;
                }

                int v0 = poly.verts[0] * 3;
                float x0 = tverts[v0 + 2], y0 = tverts[v0 + 0], z0 = tverts[v0 + 1];
                int polyFlags = poly.flags;

                for (int k = 1; k + 1 < poly.vertCount; k++)
                {
                    int v1 = poly.verts[k] * 3;
                    int v2 = poly.verts[k + 1] * 3;
                    vertsOut.Add(x0); vertsOut.Add(y0); vertsOut.Add(z0);
                    vertsOut.Add(tverts[v1 + 2]); vertsOut.Add(tverts[v1 + 0]); vertsOut.Add(tverts[v1 + 1]);
                    vertsOut.Add(tverts[v2 + 2]); vertsOut.Add(tverts[v2 + 0]); vertsOut.Add(tverts[v2 + 1]);
                    flagsOut.Add(polyFlags);
                }
            }
        }

        return new LocalNavMeshData(
            [worldX, worldY, centerZ],
            radiusYd,
            flagsOut.Count,
            vertsOut.ToArray(),
            flagsOut.ToArray(),
            continent,
            residentTiles);
    }

    /// <summary>
    /// Extracts the true 1:1 raw WoW CASC geometry (ADT terrain + WMO buildings/walls/stairs + M2 trees/fences/props)
    /// strictly inside a circular radius (default 30 yd) around (worldX, worldY) for fine 1:1 white-model rendering.
    /// </summary>
    public LocalNavMeshData? GetLocalRawGeometry(int uiMapId, float worldX, float worldY, float radiusYd = 30f, float playerZ = 0f)
    {
        if (!worldMapAreaDB.TryGet(uiMapId, out WorldMapArea wma))
            return null;

        if (!ContinentDB.IdToName.TryGetValue(wma.MapID, out string? continent))
            return null;

        if (MPQTriangleSupplier.GetArchiveNames(dataConfig).Length == 0)
            return GetLocalMesh(uiMapId, worldX, worldY, radiusYd);

        Initialise(wma.MapID);
        ChunkedTriangleCollection? tw = RequireGeometry().PathGraph.triangleWorld;
        if (tw == null)
            return GetLocalMesh(uiMapId, worldX, worldY, radiusYd);

        radiusYd = Math.Clamp(radiusYd, 8f, 60f);
        float r2 = radiusYd * radiusYd;

        const int maxTris = 65000;
        List<float> vertsOut = new(32768);
        List<int> flagsOut = new(8192);
        HashSet<TriangleCollection> seenChunks = new();

        float bestCenterDist2 = float.MaxValue;
        float centerZ = playerZ;

        // Sample ADT chunks with 15 yd step so every chunk intersecting the 30 yd circle is loaded
        float step = 15f;
        for (float sx = worldX - radiusYd; sx <= worldX + radiusYd + step * 0.5f; sx += step)
        {
            for (float sy = worldY - radiusYd; sy <= worldY + radiusYd + step * 0.5f; sy += step)
            {
                TriangleCollection tc = tw.GetVisualChunkAt(sx, sy);
                if (tc == null || !seenChunks.Add(tc))
                    continue;

                var tSpan = tc.TrianglesSpan;
                var vSpan = tc.VerteciesSpan;
                int triCount = tc.TriangleCount;

                for (int i = 0; i < triCount; i++)
                {
                    if (flagsOut.Count >= maxTris)
                        break;

                    TriangleCollection.GetTriangleVertices(tSpan, vSpan, i, out Vector3 v0, out Vector3 v1, out Vector3 v2, out TriangleType tType);

                    float cx = (v0.X + v1.X + v2.X) * (1f / 3f);
                    float cy = (v0.Y + v1.Y + v2.Y) * (1f / 3f);
                    float dx = cx - worldX;
                    float dy = cy - worldY;
                    float d2 = dx * dx + dy * dy;
                    if (d2 > r2)
                        continue;

                    if (playerZ == 0f && d2 < bestCenterDist2 && (tType & (TriangleType.Terrain | TriangleType.Model)) != 0)
                    {
                        bestCenterDist2 = d2;
                        centerZ = (v0.Z + v1.Z + v2.Z) * (1f / 3f);
                    }

                    vertsOut.Add(v0.X); vertsOut.Add(v0.Y); vertsOut.Add(v0.Z);
                    vertsOut.Add(v1.X); vertsOut.Add(v1.Y); vertsOut.Add(v1.Z);
                    vertsOut.Add(v2.X); vertsOut.Add(v2.Y); vertsOut.Add(v2.Z);
                    flagsOut.Add((int)tType);
                }

                if (flagsOut.Count >= maxTris)
                    break;
            }
            if (flagsOut.Count >= maxTris)
                break;
        }

        return new LocalNavMeshData(
            [worldX, worldY, centerZ],
            radiusYd,
            flagsOut.Count,
            vertsOut.ToArray(),
            flagsOut.ToArray(),
            continent,
            seenChunks.Count);
    }

    public sealed record ReachablePeak(
        float WorldX,
        float WorldY,
        float WorldZ,
        float DistXY,
        float DeltaZ,
        int PathSteps,
        float PathLength,
        int PolyFlags);

    /// <summary>
    /// Self-discovers reachable high-elevation walkable 3D floors around the player directly from
    /// the live local wowf Detour navmesh, verifying each candidate via actual 3D FindPath.
    /// </summary>
    public List<ReachablePeak> FindReachableHighPoints(
        int uiMapId, Vector3 startWorld, float radiusYd = 90f, bool startIndoors = false, int maxResults = 12, bool multiFloorOnly = false)
    {
        List<ReachablePeak> results = new();
        if (!worldMapAreaDB.TryGet(uiMapId, out WorldMapArea wma))
            return results;
        if (!ContinentDB.IdToName.TryGetValue(wma.MapID, out string? continent))
            return results;

        LocalNavMeshData? mesh = GetLocalMesh(uiMapId, startWorld.X, startWorld.Y, radiusYd);
        NavmeshPathfinder? nav = GetQueryNavmesh(continent, wma.MapID);
        if (mesh == null || nav == null || mesh.TriCount == 0)
            return results;

        // Collect triangle centroids sorted by Z descending
        List<(float z, float x, float y, int flags)> tris = new(mesh.TriCount);
        float[] v = mesh.Verts;
        int[] fl = mesh.Flags;
        for (int i = 0; i < mesh.TriCount; i++)
        {
            int o = i * 9;
            float x = (v[o] + v[o + 3] + v[o + 6]) / 3f;
            float y = (v[o + 1] + v[o + 4] + v[o + 7]) / 3f;
            float z = (v[o + 2] + v[o + 5] + v[o + 8]) / 3f;
            tris.Add((z, x, y, fl[i]));
        }
        tris.Sort((a, b) => b.z.CompareTo(a.z));

        // Deduplicate spatial peaks (3.0yd XY / 1.5yd Z).
        // When multiFloorOnly is true, keep only upper-story surfaces that have another
        // walkable floor >= 3.5yd directly underneath within 6yd XY (buildings/towers/churches).
        List<(float z, float x, float y, int flags)> candidates = new();
        foreach (var t in tris)
        {
            if (multiFloorOnly)
            {
                bool hasLowerFloor = false;
                for (int k = tris.Count - 1; k >= 0; k--)
                {
                    var lo = tris[k];
                    if (t.z - lo.z < 3.5f) break;
                    float dx = t.x - lo.x, dy = t.y - lo.y;
                    if (dx * dx + dy * dy <= 4.0f)
                    {
                        hasLowerFloor = true;
                        break;
                    }
                }
                if (!hasLowerFloor) continue;
            }

            bool dup = false;
            for (int j = 0; j < candidates.Count; j++)
            {
                var c = candidates[j];
                float dx = t.x - c.x, dy = t.y - c.y;
                if (dx * dx + dy * dy < 3.0f * 3.0f && MathF.Abs(t.z - c.z) < 1.5f)
                {
                    dup = true;
                    break;
                }
            }
            if (!dup)
            {
                candidates.Add(t);
                if (candidates.Count >= 220)
                    break;
            }
        }

        Vector3 from = new(startWorld.X, startWorld.Y, startWorld.Z != 0 ? startWorld.Z : mesh.Center[2]);
        foreach (var c in candidates)
        {
            Vector3 to = new(c.x, c.y, c.z);
            Path? path = nav.FindPath(from, to, startIndoors);
            if (path == null || path.locations.Count < 2)
                continue;

            Vector3 end = path.locations[^1];
            float endErrXY = MathF.Sqrt((end.X - c.x) * (end.X - c.x) + (end.Y - c.y) * (end.Y - c.y));
            float endErrZ = MathF.Abs(end.Z - c.z);
            if (endErrXY > 5.0f || endErrZ > 3.0f)
                continue;

            float len = 0f;
            for (int k = 1; k < path.locations.Count; k++)
            {
                len += Vector3.Distance(path.locations[k - 1], path.locations[k]);
            }

            float dxy = MathF.Sqrt((c.x - from.X) * (c.x - from.X) + (c.y - from.Y) * (c.y - from.Y));
            results.Add(new ReachablePeak(
                c.x, c.y, c.z, dxy, c.z - from.Z, path.locations.Count, len, c.flags));
            if (results.Count >= maxResults)
                break;
        }

        return results;
    }

    public sealed record FloorResolveResult(
        bool Ok,
        float WorldX,
        float WorldY,
        float WorldZ,
        int PathSteps,
        float PathLength,
        float[] AvailableFloors,
        string Mode,
        string Detail,
        float StartZ = 0f);

    /// <summary>
    /// Resolves a 2D target (wx, wy) on any map to a reachable 3D floor (X, Y, Z) using the live
    /// Detour NavMesh. Supports "lowest"/"basement" (underground cellars/basements), "highest"/"upstairs"
    /// (upper stories/towers), and "auto" (closest reachable floor).
    /// </summary>
    public FloorResolveResult ResolveFloorTarget(
        int uiMapId,
        Vector3 startWorld,
        float targetWx,
        float targetWy,
        string floorMode = "auto",
        float searchRadius = 14f,
        bool startIndoors = false)
    {
        string mode = string.IsNullOrWhiteSpace(floorMode) ? "auto" : floorMode.Trim().ToLowerInvariant();
        if (!worldMapAreaDB.TryGet(uiMapId, out WorldMapArea wma) ||
            !ContinentDB.IdToName.TryGetValue(wma.MapID, out string? continent))
        {
            return new(false, targetWx, targetWy, 0f, 0, 0f, [], mode, "map_not_found");
        }

        // Bake/load local mesh around BOTH player and target (plus corridor between them when moderate distance)
        LocalNavMeshData? startMesh = GetLocalMesh(uiMapId, startWorld.X, startWorld.Y, 24f);
        LocalNavMeshData? tgtMesh = GetLocalMesh(uiMapId, targetWx, targetWy, Math.Clamp(searchRadius, 8f, 36f));
        NavmeshPathfinder? nav = GetQueryNavmesh(continent, wma.MapID);
        if (tgtMesh == null || nav == null || tgtMesh.TriCount == 0)
        {
            return new(false, targetWx, targetWy, 0f, 0, 0f, [], mode, "target_mesh_empty");
        }

        // Ensure intermediate tiles along the corridor ray are baked so long cross-city paths
        // (including multi-floor interiors & basements up to 900yd away) succeed on first try
        float spanDist = MathF.Sqrt((targetWx - startWorld.X) * (targetWx - startWorld.X) + (targetWy - startWorld.Y) * (targetWy - startWorld.Y));
        if (spanDist > 40f && spanDist <= 950f)
        {
            HashSet<(int tx, int tz)> corridorSet = new();
            int samples = Math.Clamp((int)MathF.Ceiling(spanDist / 45f), 2, 24);
            for (int s = 0; s <= samples; s++)
            {
                float t = s / (float)samples;
                float sx = startWorld.X + (targetWx - startWorld.X) * t;
                float sy = startWorld.Y + (targetWy - startWorld.Y) * t;
                NavmeshCoords.GetTileIndex(sx, sy, out int ctx, out int ctz);
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int ntx = ctx + dx;
                        int ntz = ctz + dz;
                        if (NavmeshCoords.IsValidTile(ntx, ntz))
                            corridorSet.Add((ntx, ntz));
                    }
                }
            }
            if (corridorSet.Count > 0 && corridorSet.Count <= 96)
            {
                List<(int tx, int tz)> corridor = new(corridorSet);
                nav.Tiles.BakeBatch(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(corridor), CancellationToken.None);
            }
        }

        // Group distinct Z floor bands near (targetWx, targetWy), keeping closest centroid per Z band
        List<(float z, float x, float y, float dxy)> floorBands = new();
        float[] v = tgtMesh.Verts;
        for (int i = 0; i < tgtMesh.TriCount; i++)
        {
            int o = i * 9;
            float cx = (v[o] + v[o + 3] + v[o + 6]) / 3f;
            float cy = (v[o + 1] + v[o + 4] + v[o + 7]) / 3f;
            float cz = (v[o + 2] + v[o + 5] + v[o + 8]) / 3f;
            float dxy = MathF.Sqrt((cx - targetWx) * (cx - targetWx) + (cy - targetWy) * (cy - targetWy));
            if (dxy > searchRadius) continue;

            int matchIdx = -1;
            for (int b = 0; b < floorBands.Count; b++)
            {
                if (MathF.Abs(floorBands[b].z - cz) < 2.2f)
                {
                    matchIdx = b;
                    break;
                }
            }
            if (matchIdx < 0)
            {
                floorBands.Add((cz, cx, cy, dxy));
            }
            else if (dxy < floorBands[matchIdx].dxy)
            {
                floorBands[matchIdx] = (cz, cx, cy, dxy);
            }
        }

        if (floorBands.Count == 0)
        {
            return new(false, targetWx, targetWy, 0f, 0, 0f, [], mode, "no_floor_bands");
        }

        if (mode is "lowest" or "basement" or "downstairs" or "bottom")
            floorBands.Sort((a, b) => a.z.CompareTo(b.z));
        else if (mode is "highest" or "upstairs" or "top")
            floorBands.Sort((a, b) => b.z.CompareTo(a.z));
        else
            floorBands.Sort((a, b) => a.dxy.CompareTo(b.dxy));

        float[] allFloors = new float[floorBands.Count];
        for (int i = 0; i < floorBands.Count; i++) allFloors[i] = MathF.Round(floorBands[i].z, 2);

        // Build candidate start Z values when startWorld.Z == 0 (e.g. bridge vs chasm below)
        List<float> startZCands = new();
        if (startWorld.Z != 0)
        {
            startZCands.Add(startWorld.Z);
        }
        else if (startMesh != null && startMesh.TriCount > 0)
        {
            List<(float z, float dxy)> sBands = new();
            float[] sv = startMesh.Verts;
            for (int i = 0; i < startMesh.TriCount; i++)
            {
                int o = i * 9;
                float cx = (sv[o] + sv[o + 3] + sv[o + 6]) / 3f;
                float cy = (sv[o + 1] + sv[o + 4] + sv[o + 7]) / 3f;
                float cz = (sv[o + 2] + sv[o + 5] + sv[o + 8]) / 3f;
                float dxy = MathF.Sqrt((cx - startWorld.X) * (cx - startWorld.X) + (cy - startWorld.Y) * (cy - startWorld.Y));
                if (dxy > 6.5f) continue;
                int mi = -1;
                for (int b = 0; b < sBands.Count; b++)
                {
                    if (MathF.Abs(sBands[b].z - cz) < 2.2f) { mi = b; break; }
                }
                if (mi < 0) sBands.Add((cz, dxy));
                else if (dxy < sBands[mi].dxy) sBands[mi] = (cz, dxy);
            }
            if (startIndoors && sBands.Count > 1)
            {
                // Drop subterranean terrain voids (>25yd below real WMO indoor floor, e.g. under Stormwind Keep Z=59.5 vs Library Z=122.4)
                float maxCloseZ = float.MinValue;
                foreach (var sb in sBands)
                {
                    if (sb.z > maxCloseZ) maxCloseZ = sb.z;
                }
                sBands.RemoveAll(sb => maxCloseZ - sb.z > 25f);
            }
            sBands.Sort((a, b) => a.dxy.CompareTo(b.dxy));
            for (int i = 0; i < Math.Min(3, sBands.Count); i++) startZCands.Add(sBands[i].z);
            if (startZCands.Count == 0) startZCands.Add(startMesh.Center[2]);
        }
        else
        {
            startZCands.Add(0f);
        }

        // For explicit lowest/highest modes, pick first reachable matching band (preferring bands within 11yd XY).
        // For "auto" mode, evaluate all reachable bands and pick the shortest 3D path (+ mild XY closeness weight),
        // avoiding sub-city canal/cavern detours (e.g. 1600yd instead of 300yd main floor).
        FloorResolveResult? bestAuto = null;
        float bestAutoScore = float.MaxValue;
        bool explicitOrder = mode is "lowest" or "basement" or "downstairs" or "bottom" or "highest" or "upstairs" or "top";

        foreach (var cand in floorBands)
        {
            // For explicit basement/upstairs, avoid stray exterior cliff triangles >12yd away when closer floors exist
            if (explicitOrder && cand.dxy > 12.0f && floorBands.Exists(b => b.dxy <= 10.0f))
                continue;

            Vector3 to = new(cand.x, cand.y, cand.z);
            foreach (float sz in startZCands)
            {
                Vector3 from = new(startWorld.X, startWorld.Y, sz);
                Path? path = FindPathWithStairBridges(nav, from, to, startIndoors);
                if (path == null || path.locations.Count < 2)
                    continue;

                // Reject fake paths where start was retargeted through a floor/ceiling (e.g. under-city terrain void)
                Vector3 startPt = path.locations[0];
                if (MathF.Abs(startPt.Z - sz) > 5.0f)
                    continue;

                Vector3 end = path.locations[^1];
                float endErrXY = MathF.Sqrt((end.X - cand.x) * (end.X - cand.x) + (end.Y - cand.y) * (end.Y - cand.y));
                float endErrZ = MathF.Abs(end.Z - cand.z);
                if (endErrXY > 8.0f || endErrZ > 4.0f)
                    continue;

                float len = 0f;
                for (int k = 1; k < path.locations.Count; k++)
                    len += Vector3.Distance(path.locations[k - 1], path.locations[k]);

                var candidateRes = new FloorResolveResult(
                    true, cand.x, cand.y, cand.z, path.locations.Count, MathF.Round(len, 1), allFloors, mode, "reachable", sz);

                if (explicitOrder)
                {
                    return candidateRes;
                }

                float score = len + cand.dxy * 6.0f;
                if (score < bestAutoScore)
                {
                    bestAutoScore = score;
                    bestAuto = candidateRes;
                }
            }
        }

        if (bestAuto != null)
        {
            return bestAuto;
        }

        // Fallback: return preferred floor band even if partial
        var fb = floorBands[0];
        return new(true, fb.x, fb.y, fb.z, 0, 0f, allFloors, mode, "fallback_unverified");
    }
}