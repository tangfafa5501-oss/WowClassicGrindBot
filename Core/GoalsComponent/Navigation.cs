using Core.Database;
using Core.GOAP;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using SharedLib;
using SharedLib.Data;
using SharedLib.Extensions;

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

using static System.MathF;

#pragma warning disable 162

namespace Core.Goals;

public sealed partial class Navigation : IDisposable
{
    private const bool debug = false;

    private const float DIFF_THRESHOLD = 1.5f;   // within 50% difference
    private const float UNIFORM_DIST_DIV = 2;    // within 50% difference

    private readonly string patherName;

    private readonly ILogger<Navigation> logger;
    private readonly PlayerDirection playerDirection;
    private readonly ConfigurableInput input;
    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly StopMoving stopMoving;
    private readonly StuckDetector stuckDetector;
    private readonly IPPather pather;
    private readonly IMountHandler mountHandler;
    private readonly AreaDB areaDB;
    private readonly VisualPerceptionState? vision;

    private const float MinDistanceMount = 10;
    private readonly float MaxDistance = 200;
    private readonly float IndoorMinDistance = 1f;
    private readonly float OutDoorMinDistance = 3f;

    private const float OUTDOOR_LOOK_AHEAD = 0.75f;    // seconds
    private const float INDOOR_LOOK_AHEAD = 0.25f;     // seconds
    private const float SIMPLIFY_LOOK_AHEAD = 0.25f;   // seconds

    private float AvgDistance;

    /// <summary>
    /// The destination has resisted every unstuck attempt for long enough that the caller
    /// should stop trying to reach it. See <see cref="StuckDetector.IsUnreachable"/>.
    /// </summary>
    public bool IsUnreachable => stuckDetector.IsUnreachable;

    /// <summary>
    /// The waypoints are hunting anchors spread over an area, not a traced path, so every
    /// leg between them must be pathfound. Set by the caller that supplies such a route -
    /// see the note in <see cref="SetWayPoints"/>.
    /// </summary>
    public bool SparseWaypoints { get; set; }
    private float lastWorldDistance = float.MaxValue;

    private const float minAngleToTurn = PI / 35f;              // 5.14 degree
    private const float minAngleToStopBeforeTurn = PI / 3f;     // 60 degree

    private readonly Stack<Vector3> wayPoints = new();
    private readonly Stack<Vector3> routeToNextWaypoint = new();

    public Vector3[] TotalRoute { private set; get; } = Array.Empty<Vector3>();

    public DateTime LastActive { get; private set; }

    public event Action? OnPathCalculated;
    public event Action? OnWayPointReached;
    public event Action? OnDestinationReached;
    public event Action? OnAnyPointReached;
    public event Action? OnNoPathFound;

    public bool SimplifyRouteToWaypoint { get; set; } = true;

    // Simplification thins the route (drops near/collinear points); it suits the
    // sparse SpotAStar output but guts the navmesh's dense funnel path, so the
    // follower cuts corners. Never simplify when the pather already returns
    // smoothed (navmesh) paths - keep them dense regardless of the flag.
    private bool ShouldSimplify => SimplifyRouteToWaypoint && !pather.PathsAreSmoothed;

    private bool active;
    private bool lastIndoors;
    private bool hasLastIndoors;
    private Vector3 playerWorldPos;

    private readonly Queue<PathRequest> pathRequests = new(1);
    private readonly Queue<PathResult> pathResults = new(1);

    private readonly CancellationToken token;
    private readonly Thread pathfinderThread;
    private readonly ManualResetEventSlim manualReset;

    private int failedAttempt;
    private Vector3 lastFailedDestination;
    private Vector3 lastPathDestination;
    private Vector3 rapidRepathOriginW;
    private long rapidRepathWindowStartMs;
    private int rapidRepathCount;

    // Closed-loop follower for dense navmesh splines. Engaged only when the
    // pather emits smoothed paths AND the master env switch is on; the legacy
    // waypoint-pop follower below is bypassed wholesale, never modified, so
    // turning the switch off restores todays behaviour exactly.
    private readonly SplineFollowerCore spline;
    private readonly SplineFollowerOptions splineSettings;
    private readonly ConsoleKey turnLeftKey;
    private readonly ConsoleKey turnRightKey;
    private TurnState appliedTurn;
    private long brakeSinceMs;

    // True while the character is toggled into walk (slow) mode for a hairpin
    // approach. ReleaseTurnKeys (every exit/stop) toggles it back to run, so the
    // bot can never be left stuck walking.
    private bool walking;

    // Logs which follower is in use once, on the first navigation tick.
    private bool splineLogged;
    private bool warnedNoWalkKey;

    /// <summary>
    /// How long a deliberate stop-and-turn may hold the character stationary
    /// before the stuck ladder is allowed to intervene. A worst-case 180 degree
    /// pivot takes ~1000ms at the client turn rate; the margin covers brake
    /// decay and tick jitter.
    /// </summary>
    private const long PivotGraceMs = 2500;

    /// <summary>Stuck duration that clears the route and dismounts, ms.</summary>
    private const double StuckClearRouteMs = 10_000;

    // Universal terrain pre-jump cooldown (curbs/rocks/porch lips/steep steps).
    private long lastProactiveJumpMs;
    private const long ProactiveJumpCooldownMs = 2200;

    // 30 Hz (every 33ms) real-time 3D Navmesh obstacle scanner & collision-free steering.
    private const long ProactiveScanIntervalMs = 33;
    private const float ScanRangeYd = 6.5f;
    private const float OutdoorSteerThresholdYd = 3.0f;
    private const float IndoorSteerThresholdYd = 2.4f;
    private const float HardBrakeThresholdYd = 1.5f;
    private const long Blocked3DRepathMs = 900;
    private long last3DScanMs;
    private long blocked3DSinceMs;
    private bool lastScanValid;
    private float lastFrontClearYd = ScanRangeYd;
    private float lastLeftClearYd = ScanRangeYd;
    private float lastRightClearYd = ScanRangeYd;

    // Layer 2 GPU 5-sector depth vision 2-phase pivot->step-around with anti-spin cap
    private long visionAvoidStartMs;
    private long visionAvoidPivotUntilMs;
    private long visionAvoidHoldUntilMs;
    private long visionAvoidCooldownUntilMs;
    private bool visionAvoidHoldLeft;
    private bool visionAvoidHoldBrake;
    private const long VisionAvoidHoldMs = 420;
    private readonly (Vector3 Pos, long ExpireMs)[] recentObstacles = new (Vector3, long)[12];
    private int recentObstacleHead;
    private long lastObstacleRecordMs;
    private const long ObstacleMemoryTtlMs = 20_000;

    private bool SplineActive =>
        splineSettings.Enabled && pather.PathsAreSmoothed && spline.HasPath;

    public Navigation(ILogger<Navigation> logger,
        CancellationTokenSource<GoapAgent> cts,
        PlayerDirection playerDirection,
        ConfigurableInput input,
        PlayerReader playerReader, AddonBits bits,
        StopMoving stopMoving,
        StuckDetector stuckDetector, IPPather pather, IMountHandler mountHandler,
        ClassConfiguration classConfiguration,
        AreaDB areaDB,
        IOptions<SplineFollowerOptions> splineOptions,
        VisualPerceptionState? vision = null)
    {
        this.logger = logger;
        this.playerDirection = playerDirection;
        this.input = input;
        this.playerReader = playerReader;
        this.bits = bits;
        this.stopMoving = stopMoving;
        this.stuckDetector = stuckDetector;
        this.pather = pather;
        this.mountHandler = mountHandler;
        this.areaDB = areaDB;
        this.vision = vision;

        splineSettings = splineOptions.Value;
        spline = new SplineFollowerCore(splineSettings);

        patherName = pather.GetType().Name;

        turnLeftKey = classConfiguration.TurnLeftKey;
        turnRightKey = classConfiguration.TurnRightKey;

        AvgDistance = OutDoorMinDistance;
        token = cts.Token;
        manualReset = new(false);
        pathfinderThread = new(PathFinderThread);
        pathfinderThread.Start();

        switch (classConfiguration.Mode)
        {
            case Mode.AutoGather:
            case Mode.AttendedGather:
                MaxDistance = OutDoorMinDistance;
                SimplifyRouteToWaypoint = false;
                break;
        }
    }

    public void Dispose()
    {
        ReleaseTurnKeys();
        manualReset.Set();
    }

    public void Update()
    {
        Update(token);
    }

    public void Update(CancellationToken token)
    {
        active = true;

        bool indoorsNow = bits.Indoors();
        // Do NOT wipe WorldPosZ = 0 when crossing a doorway (indoorsNow != lastIndoors):
        // under giant trees/arches (e.g. Aldrassil in Teldrassil), WoW flips IsIndoors()=false
        // right beneath the canopy, and wiping Z=0 snaps Detour to the roof (Z=1381) instead of 1F (Z=1323)!
        if (bits.Swimming() && playerReader.WorldPosZ > 2.0f)
        {
            playerReader.WorldPosZ = 0.2f;
        }
        lastIndoors = indoorsNow;
        hasLastIndoors = true;

        if (wayPoints.Count == 0 && routeToNextWaypoint.Count == 0)
        {
            OnDestinationReached?.Invoke();
            return;
        }

        while (pathResults.TryDequeue(out PathResult result))
        {
            result.Callback(result);
        }

        if (token.IsCancellationRequested || pathRequests.Count > 0)
        {
            return;
        }

        if (routeToNextWaypoint.Count == 0)
        {
            RefillRouteToNextWaypoint(token);
            return;
        }

        LastActive = DateTime.UtcNow;

        if (!splineLogged)
        {
            splineLogged = true;
            LogFollowerSelected(logger,
                (splineSettings.Enabled && pather.PathsAreSmoothed) ? "SPLINE (WASD)" : "LEGACY waypoint",
                splineSettings.Enabled, pather.PathsAreSmoothed, input.CanWalk);
        }

        if (SplineActive)
        {
            SplineUpdate(token);
            return;
        }

        input.StartForward(true);

        // main loop
        Vector3 playerW = playerReader.WorldPos;
        playerWorldPos = playerW;
        Vector3 targetW = routeToNextWaypoint.Peek();
        float worldDistance = playerW.WorldDistanceXYTo(targetW);

        Vector3 playerM = WorldMapAreaDB.ToMap_FlipXY(playerW, playerReader.WorldMapArea);
        Vector3 targetM = WorldMapAreaDB.ToMap_FlipXY(targetW, playerReader.WorldMapArea);
        float heading = DirectionCalculator.CalculateMapHeading(playerM, targetM);

        float targetDz = (targetW.Z != 0 && playerW.Z != 0) ? MathF.Abs(targetW.Z - playerW.Z) : 0f;
        if (worldDistance < ReachedDistance(OutDoorMinDistance) && targetDz <= 5.0f)
        {
            if (targetW.Z != 0 && targetW.Z != playerW.Z)
            {
                playerReader.WorldPosZ = targetW.Z;
            }

            if (ShouldSimplify)
                ReduceByDistance(playerW, OutDoorMinDistance);
            else
                routeToNextWaypoint.Pop();

            OnAnyPointReached?.Invoke();

            lastWorldDistance = float.MaxValue;
            UpdateTotalRoute();

            if (routeToNextWaypoint.Count == 0)
            {
                if (wayPoints.Count > 0)
                {
                    wayPoints.Pop();
                    UpdateTotalRoute();

                    if (debug)
                        LogDebug($"Reached wayPoint! Distance: {worldDistance} -- Remains: {wayPoints.Count}");

                    OnWayPointReached?.Invoke();
                }
            }
            else
            {
                if (!routeToNextWaypoint.TryPeek(out targetW))
                    return;
                stuckDetector.SetTargetLocation(targetW);

                playerM = WorldMapAreaDB.ToMap_FlipXY(playerW, playerReader.WorldMapArea);
                targetM = WorldMapAreaDB.ToMap_FlipXY(targetW, playerReader.WorldMapArea);
                heading = DirectionCalculator.CalculateMapHeading(playerM, targetM);

                AdjustHeading(heading, token);

                return;
            }
        }

        if (routeToNextWaypoint.Count > 0)
        {
            if (stuckDetector.IsGettingCloser())
            {
                bool legacyForward = true;
                TurnState legacyTurn = TurnState.None;
                if (Apply3DCollisionAvoidance(playerW, ref legacyForward, ref legacyTurn))
                {
                    ReleaseTurnKeys();
                    routeToNextWaypoint.Clear();
                    return;
                }
                if (legacyTurn != TurnState.None)
                {
                    if (!legacyForward)
                        input.StopForward(true);
                    ApplyTurn(legacyTurn);
                }
                else
                {
                    ReleaseTurnKeys();
                    AdjustHeading(heading, token);
                    TryProactiveTerrainJump(playerW, movingForward: true, token);
                }
            }
            else
            {
                if (stuckDetector.ActionDurationMs > StuckClearRouteMs)
                {
                    if (mountHandler.IsMounted())
                        mountHandler.Dismount();

                    LogClearRouteToWaypointStuck(logger, stuckDetector.ActionDurationMs);
                    if (!bits.Indoors() && playerReader.WorldPosZ == 0)
                        playerReader.WorldPosZ = 0;
                    stuckDetector.ResetActionTimerOnly();
                    routeToNextWaypoint.Clear();
                    return;
                }

                if (HasBeenActiveRecently())
                {
                    stuckDetector.Update(token);
                    // Stop/Reset can clear the route on another thread between the
                    // Count check above and here - TryPeek instead of crashing.
                    if (routeToNextWaypoint.TryPeek(out Vector3 nextW))
                        worldDistance = playerW.WorldDistanceXYTo(nextW);
                }
            }
        }

        lastWorldDistance = worldDistance;
    }

    /// <summary>
    /// Per-tick application of the spline follower. Non-blocking by
    /// construction: every input is a key STATE decided from this frame's
    /// sensors - no timed presses, no thread sleeps - so the tick rate of the
    /// addon feed is fully used. Event timing mirrors the legacy loop point
    /// for point so goals cannot tell the followers apart.
    /// </summary>
    private void SplineUpdate(CancellationToken token)
    {
        Vector3 playerW = playerReader.WorldPos;
        playerWorldPos = playerW;

        SplineSnapshot snap = new(
            playerW.AsVector2(), playerW.Z,
            playerReader.Direction, playerReader.RunSpeed,
            bits.Indoors(), bits.Falling(), bits.Moving(),
            Environment.TickCount64);

        SplineCommand cmd = spline.Tick(in snap, ReachedDistance(OutDoorMinDistance));

        if (cmd.ConsumedPoints > 0)
        {
            // Pop-sync: the route stack tracks follower progress so TotalRoute,
            // the frontend overlay and goal-side distance math see exactly what
            // the legacy popper would have shown.
            Vector3 lastConsumed = default;
            for (int i = 0; i < cmd.ConsumedPoints && routeToNextWaypoint.Count > 1; i++)
            {
                lastConsumed = routeToNextWaypoint.Pop();
            }

            if (lastConsumed.Z != 0 && lastConsumed.Z != playerW.Z &&
                (bits.Indoors() || playerW.Z == 0 || MathF.Abs(lastConsumed.Z - playerW.Z) <= 12.0f))
            {
                playerReader.WorldPosZ = lastConsumed.Z;
            }

            OnAnyPointReached?.Invoke();
            UpdateTotalRoute();
            stuckDetector.SetTargetLocation(spline.PointAt(cmd.StuckTargetIndex));

            LogSplineConsumed(logger, cmd.ConsumedPoints, routeToNextWaypoint.Count);
        }

        switch (cmd.Status)
        {
            case SplineStatus.Completed:
            {
                Vector3 finalPoint = spline.PointAt(int.MaxValue);
                if (finalPoint.Z != 0 && finalPoint.Z != playerW.Z)
                {
                    playerReader.WorldPosZ = finalPoint.Z;
                }

                spline.Clear();
                ReleaseTurnKeys();
                routeToNextWaypoint.Clear();

                if (wayPoints.Count > 0)
                {
                    wayPoints.Pop();
                    UpdateTotalRoute();
                    OnWayPointReached?.Invoke();
                }

                LogSplineCompleted(logger, wayPoints.Count);
                return;
            }
            case SplineStatus.OffPath:
            {
                LogSplineOffPath(logger, cmd.OffPathDistance);
                HandleRapidSameSpotRepath(playerW);
                // Preserve cached WorldPosZ across routine OffPath repaths so multi-floor buildings
                // and giant-tree canopies (e.g. Aldrassil) never snap onto the roof (Z=1381).
                spline.Clear();
                ReleaseTurnKeys();
                routeToNextWaypoint.Clear();
                return; // next tick: refill -> stopMoving -> fresh path request
            }
        }

        bool forward = cmd.Forward;
        TurnState turn = cmd.Turn;

        if (Apply3DCollisionAvoidance(playerW, ref forward, ref turn))
        {
            HandleRapidSameSpotRepath(playerW);
            spline.Clear();
            ReleaseTurnKeys();
            routeToNextWaypoint.Clear();
            return;
        }

        // A deliberate stop-and-turn (from either spline hairpin brake or 30Hz 3D
        // zero-collision avoidance brake) looks exactly like being stuck to the
        // detector: stationary, no XY progress, and IsGettingCloser's grace
        // requires bits.Moving(). Without this window the ladder fires within
        // a tick of the brake engaging, releases the turn keys mid-pivot, and
        // the pivot can never complete - a jump-in-place deadlock at every
        // tight corner.
        long nowMs = Environment.TickCount64;
        bool brakingNow = cmd.Braking || (cmd.Forward && !forward);
        if (brakingNow)
        {
            if (brakeSinceMs == 0)
            {
                brakeSinceMs = nowMs;
                LogSplineBrake(logger, true, cmd.OffPathDistance);
            }
        }
        else
        {
            if (brakeSinceMs != 0)
                LogSplineBrake(logger, false, cmd.OffPathDistance);
            brakeSinceMs = 0;
        }

        bool pivotGrace = brakingNow && nowMs - brakeSinceMs < PivotGraceMs;

        if (!pivotGrace && !stuckDetector.IsGettingCloser())
        {
            if (stuckDetector.ActionDurationMs > StuckClearRouteMs)
            {
                if (mountHandler.IsMounted())
                    mountHandler.Dismount();

                LogClearRouteToWaypointStuck(logger, stuckDetector.ActionDurationMs);
                stuckDetector.ResetActionTimerOnly();
                spline.Clear();
                ReleaseTurnKeys();
                routeToNextWaypoint.Clear();
                return;
            }

            if (HasBeenActiveRecently())
            {
                // The unstick ladder does blocking presses on the same keys -
                // hand them over cleanly, then KEEP FORWARD ENGAGED, exactly
                // like the legacy loop which holds forward at the top of every
                // tick. Returning without any movement input here deadlocks:
                // no motion means Moving stays false, so the ladder repeats
                // while the character pogo-jumps in place.
                ReleaseTurnKeys();
                stuckDetector.Update(token);
                input.StartForward(true);
                return;
            }
        }

        // Walk-speed hairpin approach: match the follower's Slow request. Every
        // exit path resets this via ReleaseTurnKeys, so it cannot stick on.
        bool wantWalk = cmd.Slow && input.CanWalk;
        if (wantWalk != walking)
        {
            input.ToggleWalk(token);
            walking = wantWalk;
            LogSplineWalkToggle(logger, walking);
        }
        else if (cmd.Slow && !input.CanWalk && !warnedNoWalkKey)
        {
            // Surface once: the follower asked to slow into a hairpin but there
            // is no walk key to honour it. Explains run-speed hairpin approaches.
            warnedNoWalkKey = true;
            LogSplineNoWalkKey(logger);
        }

        if (forward)
            input.StartForward(true);
        else
            input.StopForward(true);

        ApplyTurn(turn);

        if (forward && !brakingNow)
        {
            TryProactiveTerrainJump(playerW, movingForward: true, token);
        }
    }

    /// <summary>
    /// 30 Hz real-time 3D Navmesh obstacle fan scanner & zero-collision steering.
    /// Samples resident 3D Navmesh tiles every 33ms and immediately overrides turn/forward
    /// inputs to steer into the open 3D corridor BEFORE touching any wall, fence, pillar,
    /// tree, or cliff edge. Returns true when persistently blocked head-on to trigger an
    /// immediate collision-free 3D re-path.
    /// </summary>
    private bool Apply3DCollisionAvoidance(Vector3 playerW, ref bool forward, ref TurnState turn)
    {
        if (!forward || bits.Falling() || bits.Swimming())
        {
            blocked3DSinceMs = 0;
            return false;
        }

        long nowMs = Environment.TickCount64;
        if (nowMs - last3DScanMs >= ProactiveScanIntervalMs)
        {
            last3DScanMs = nowMs;
            lastScanValid = pather.TryScanObstacleFan3D(
                playerReader.UIMapId.Value,
                bits.Indoors(),
                playerW,
                playerReader.Direction,
                ScanRangeYd,
                out lastFrontClearYd,
                out lastLeftClearYd,
                out lastRightClearYd);
        }

        float steerThreshold = bits.Indoors() ? IndoorSteerThresholdYd : OutdoorSteerThresholdYd;
        if (!lastScanValid || lastFrontClearYd >= steerThreshold)
        {
            blocked3DSinceMs = 0;

            // Layer 2A: Real-time GPU 5-sector depth vision obstacle avoidance.
            // Phase 1: brake+turn in locked direction until front is ACTUALLY clear (capped at 2.2s, then 2.5s cooldown
            // so SplineFollower / StuckDetector can escape cleanly and the bot NEVER spins in place for 10+ seconds).
            // Phase 2: once front is clear, walk forward 400ms to physically clear the obstacle.
            if (nowMs < visionAvoidHoldUntilMs)
            {
                if (visionAvoidStartMs > 0 && nowMs - visionAvoidStartMs >= 2200)
                {
                    visionAvoidStartMs = 0;
                    visionAvoidPivotUntilMs = 0;
                    visionAvoidHoldUntilMs = 0;
                    visionAvoidCooldownUntilMs = nowMs + 2500;
                    return false;
                }

                bool stillBlocked = vision != null && vision.ShouldProactiveSteer(out _, out _);
                if (nowMs < visionAvoidPivotUntilMs || stillBlocked)
                {
                    // Keep turning in the SAME locked direction until the wall is no longer in front of us
                    turn = visionAvoidHoldLeft ? TurnState.Left : TurnState.Right;
                    if (visionAvoidHoldBrake || stillBlocked)
                        forward = false;
                    if (stillBlocked && nowMs >= visionAvoidPivotUntilMs)
                    {
                        visionAvoidPivotUntilMs = nowMs + 140;
                        visionAvoidHoldUntilMs = visionAvoidPivotUntilMs + 400;
                    }
                }
                else
                {
                    // Front is verified clear: walk straight forward past the obstacle
                    turn = TurnState.None;
                    forward = true;
                }
                return false;
            }

            if (nowMs >= visionAvoidCooldownUntilMs && vision != null && vision.ShouldProactiveSteer(out bool avoidLeft, out float vStrength))
            {
                visionAvoidStartMs = nowMs;
                visionAvoidHoldLeft = avoidLeft;
                visionAvoidHoldBrake = vStrength >= 0.55f;
                visionAvoidPivotUntilMs = nowMs + (visionAvoidHoldBrake ? 220 : 140);
                visionAvoidHoldUntilMs = visionAvoidPivotUntilMs + (visionAvoidHoldBrake ? 400 : 120);
                turn = avoidLeft ? TurnState.Left : TurnState.Right;
                if (visionAvoidHoldBrake)
                    forward = false;
                vision.RecordProactiveAvoid();
                return false;
            }

            return false;
        }

        // Obstacle detected directly ahead on the 3D Navmesh: steer immediately toward the open corridor.
        if (lastLeftClearYd > lastRightClearYd + 0.35f)
            turn = TurnState.Left;
        else if (lastRightClearYd > lastLeftClearYd + 0.35f)
            turn = TurnState.Right;
        else if (turn == TurnState.None)
            turn = lastLeftClearYd >= lastRightClearYd ? TurnState.Left : TurnState.Right;

        // Hard brake before physical contact so the bot pivots onto the open corridor cleanly.
        if (lastFrontClearYd < HardBrakeThresholdYd)
        {
            forward = false;
        }

        if (lastFrontClearYd < 2.2f)
        {
            if (blocked3DSinceMs == 0)
                blocked3DSinceMs = nowMs;
            else if (nowMs - blocked3DSinceMs >= Blocked3DRepathMs)
            {
                blocked3DSinceMs = 0;
                return true;
            }
        }
        else
        {
            blocked3DSinceMs = 0;
        }

        return false;
    }

    private void RecordObstacleAhead(Vector3 playerW, float headingRad, long nowMs)
    {
        if (nowMs - lastObstacleRecordMs < 800)
            return;

        // WoW world heading: 0 = North (+X), PI/2 = West (+Y)
        float fx = MathF.Cos(headingRad);
        float fy = MathF.Sin(headingRad);
        Vector3 obsPos = new(playerW.X + fx * 1.8f, playerW.Y + fy * 1.8f, playerW.Z);

        // Deduplicate against active obstacles within 1.5yd
        for (int i = 0; i < recentObstacles.Length; i++)
        {
            if (recentObstacles[i].ExpireMs > nowMs &&
                recentObstacles[i].Pos.WorldDistanceXYTo(obsPos) < 1.5f)
            {
                recentObstacles[i] = (obsPos, nowMs + ObstacleMemoryTtlMs);
                lastObstacleRecordMs = nowMs;
                return;
            }
        }

        recentObstacles[recentObstacleHead] = (obsPos, nowMs + ObstacleMemoryTtlMs);
        recentObstacleHead = (recentObstacleHead + 1) % recentObstacles.Length;
        lastObstacleRecordMs = nowMs;
    }

    private bool TryRepelFromRecentObstacles(Vector3 playerW, float headingRad, long nowMs, out bool repelLeft, out bool repelBrake)
    {
        repelLeft = false;
        repelBrake = false;
        float fx = MathF.Cos(headingRad);
        float fy = MathF.Sin(headingRad);
        float closest = 3.2f;
        bool found = false;

        for (int i = 0; i < recentObstacles.Length; i++)
        {
            if (recentObstacles[i].ExpireMs <= nowMs)
                continue;

            float dx = recentObstacles[i].Pos.X - playerW.X;
            float dy = recentObstacles[i].Pos.Y - playerW.Y;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist < 0.25f || dist >= closest)
                continue;

            float forwardDot = (dx * fx + dy * fy) / dist;
            if (forwardDot < 0.45f)
                continue;

            // Cross > 0 means obstacle is to our left (+Y in WoW facing North), so steer right;
            // Cross <= 0 means obstacle is to our right, so steer left.
            float cross = fx * dy - fy * dx;
            closest = dist;
            repelLeft = cross <= 0f;
            repelBrake = dist < 1.8f && forwardDot > 0.78f;
            found = true;
        }

        return found;
    }

    /// <summary>
    /// Universal terrain "Detour vs Pre-Jump" lookahead:
    /// Tall obstacles (>0.9yd fences/walls/trees/cliffs) are detoured by Detour Navmesh
    /// (AgentRadius=0.62, AgentMaxClimb=0.9, EdgeMargin=1.5). For climbable step-ups
    /// directly along the path (curbs, rocks, porch lips, bridge thresholds: +0.42..+1.25yd
    /// over 1.0..4.0yd with slope >= 0.30), jump proactively in stride before hitting the lip.
    /// Never pre-jump near downward drop-offs/cliffs (dz < -1.2yd).
    /// </summary>
    private void TryProactiveTerrainJump(Vector3 playerW, bool movingForward, CancellationToken token)
    {
        if (!movingForward || walking || bits.Falling() || bits.Swimming() || playerW.Z == 0f)
            return;

        long nowMs = Environment.TickCount64;
        if (nowMs - lastProactiveJumpMs < ProactiveJumpCooldownMs)
            return;

        if (!routeToNextWaypoint.TryPeek(out Vector3 nextW) || nextW.Z == 0f)
            return;

        float dxy = playerW.WorldDistanceXYTo(nextW);
        if (dxy < 1.0f || dxy > 4.0f)
            return;

        float dz = nextW.Z - playerW.Z;
        if (dz < -1.2f)
            return;

        if (dz >= 0.42f && dz <= 1.25f && (dz / dxy) >= 0.30f)
        {
            lastProactiveJumpMs = nowMs;
            input.PressJump(token);
        }
    }

    private void ApplyTurn(TurnState desired)
    {
        if (desired == appliedTurn)
        {
            return;
        }

        if (appliedTurn == TurnState.Left)
            input.SetKeyState(turnLeftKey, false, true);
        else if (appliedTurn == TurnState.Right)
            input.SetKeyState(turnRightKey, false, true);

        if (desired == TurnState.Left)
            input.SetKeyState(turnLeftKey, true, true);
        else if (desired == TurnState.Right)
            input.SetKeyState(turnRightKey, true, true);

        appliedTurn = desired;
    }

    private void ReleaseTurnKeys()
    {
        if (input.IsKeyDown(turnLeftKey))
            input.SetKeyState(turnLeftKey, false, true);

        if (input.IsKeyDown(turnRightKey))
            input.SetKeyState(turnRightKey, false, true);

        appliedTurn = TurnState.None;
        blocked3DSinceMs = 0;

        // Guaranteed walk-mode reset: every exit/stop path funnels through here,
        // so the bot is never left toggled into walk.
        if (walking)
        {
            input.ToggleWalk();
            walking = false;
        }
    }

    public void Resume()
    {
        ResetStuckParameters();

        if (!pather.PathsAreSmoothed && routeToNextWaypoint.Count > 0)
        {
            V1_AttemptToKeepRouteToWaypoint();
        }

        int removed = 0;
        while (AdjustNextWaypointPointToClosest() && removed < 5) { removed++; };
        if (removed > 0)
        {
            UpdateTotalRoute();

            if (debug)
                LogDebug($"Resume: removed {removed} waypoint!");
        }
    }

    public void Stop()
    {
        active = false;

        if (pather.PathsAreSmoothed)
            routeToNextWaypoint.Clear();

        // Every goal interrupt (combat pull, abort) lands here. The follower
        // holds turn keys as state, so without this a pull mid-turn would
        // leave the character spinning.
        spline.Clear();
        ReleaseTurnKeys();
        lastPathDestination = default;

        ResetStuckParameters();
    }

    public bool SkipCurrentWaypoint()
    {
        spline.Clear();
        ReleaseTurnKeys();
        routeToNextWaypoint.Clear();
        lastPathDestination = default;
        ResetStuckParameters();

        if (wayPoints.Count > 0)
        {
            wayPoints.Pop();
            UpdateTotalRoute();

            if (wayPoints.Count > 0)
            {
                stuckDetector.SetTargetLocation(wayPoints.Peek());
            }

            return wayPoints.Count > 0;
        }

        return false;
    }

    public void StopMovement()
    {
        input.StopForward(true);
    }

    public bool HasWaypoint()
    {
        return wayPoints.Count != 0;
    }

    public bool HasNext()
    {
        return routeToNextWaypoint.Count != 0;
    }

    public Vector3 NextMapPoint()
    {
        return WorldMapAreaDB.ToMap_FlipXY(routeToNextWaypoint.Peek(), playerReader.WorldMapArea);
    }

    public void SetWayPoints(Span<Vector3> points)
    {
        wayPoints.Clear();
        routeToNextWaypoint.Clear();
        spline.Clear();
        ReleaseTurnKeys();
        lastPathDestination = default;

        float mapDistanceXY = 0;
        WorldMapArea wma = playerReader.WorldMapArea;
        for (int i = points.Length - 1; i >= 0; i--)
        {
            Vector3 point = points[i];
            if (IsMapPoint(point))
            {
                point = WorldMapAreaDB.ToWorld_FlipXY(point, wma);
            }

            if (i != points.Length - 1)
            {
                Vector3 prev = wayPoints.Peek();
                mapDistanceXY += point.WorldDistanceXYTo(prev);
            }

            wayPoints.Push(point);
        }

        // The average-spacing heuristic in RefillRouteToNextWaypoint means "a hop about as
        // long as this route's own point spacing is not worth pathfinding for". That holds
        // for a recorded route of hundreds of points a few yards apart. It is actively wrong
        // for sparse waypoints, where the spacing IS the long hop: an 8-anchor route across
        // a subzone yields AvgDistance ~60yd, so a 100yd leg counted as trivial and the bot
        // walked blind through whatever stood in the way.
        AvgDistance = SparseWaypoints
            ? OutDoorMinDistance
            : wayPoints.Count > 1
                ? Max(mapDistanceXY / wayPoints.Count, OutDoorMinDistance)
                : OutDoorMinDistance;

        if (wayPoints.Count > 0)
        {
            stuckDetector.SetTargetLocation(wayPoints.Peek());
        }

        UpdateTotalRoute();

        static bool IsMapPoint(Vector3 p)
        {
            return
                p.X is >= 0 and <= 100 &&
                p.Y is >= 0 and <= 100;
        }
    }

    public void ResetStuckParameters()
    {
        stuckDetector.Reset();
    }

    private void RefillRouteToNextWaypoint(CancellationToken token)
    {
        routeToNextWaypoint.Clear();
        spline.Clear();
        ReleaseTurnKeys();

        Vector3 playerW = playerReader.WorldPos;
        if (!wayPoints.TryPeek(out Vector3 targetW))
        {
            return;
        }
        float distance = playerW.WorldDistanceXYTo(targetW);
        float verticalDz = (targetW.Z != 0f && playerW.Z != 0f) ? MathF.Abs(targetW.Z - playerW.Z) : 0f;
        bool need3DFloorPath = targetW.Z != 0f && (playerW.Z == 0f || verticalDz > 4.0f);

        if (distance > MaxDistance || distance > AvgDistance * 2 || need3DFloorPath)
        {
            if (debug)
                LogDebug($"Distance: {distance} vs Avg:({AvgDistance * 2},{AvgDistance}) - TAVG: {DIFF_THRESHOLD * AvgDistance} ");

            stopMoving.Stop();
            PathRequest(new PathRequest(playerReader.UIMapId.Value, bits.Indoors(), playerW, targetW, distance, PathCalculatedCallback));
        }
        else
        {
            if (debug)
                LogDebug($"non pathfinder - {distance} - {playerW} -> {targetW}");

            routeToNextWaypoint.Push(targetW);

            Vector3 playerM = WorldMapAreaDB.ToMap_FlipXY(playerW, playerReader.WorldMapArea);
            Vector3 targetM = WorldMapAreaDB.ToMap_FlipXY(targetW, playerReader.WorldMapArea);
            float heading = DirectionCalculator.CalculateMapHeading(playerM, targetM);
            AdjustHeading(heading, token);

            stuckDetector.SetTargetLocation(targetW);
            UpdateTotalRoute();
        }
    }

    private void PathRequest(PathRequest pathRequest)
    {
        pathRequests.Enqueue(pathRequest);
        manualReset.Set();
    }

    private void PathCalculatedCallback(PathResult result)
    {
        if (!active)
        {
            return;
        }

        // TODO: fix this later
        // Consider trivial proximity as a successful "no path needed"
        const float TrivialDistanceThreshold = MinDistanceMount; // adjust as per your units

        float distance = (result.EndW - result.StartW).Length(); // assuming it's a Vector3 or similar
        bool isTriviallyClose = result.Path.Length == 0 && distance < TrivialDistanceThreshold;

        LogPathfinderTrivial(logger, isTriviallyClose, result.ElapsedMs, result.StartW, result.EndW);

        if (result.Path.Length == 0 && !isTriviallyClose)
        {
            if (lastFailedDestination != result.EndW)
            {
                lastFailedDestination = result.EndW;
                LogPathfinderFailed(logger, result.StartW, result.EndW, result.ElapsedMs);
            }

            failedAttempt++;

            if (failedAttempt == 1 && !bits.Indoors() && playerReader.WorldPosZ != 0)
            {
                // Clear stale/bogus outdoor Z (e.g. swimming Z=0.08 after graveyard teleport) so Detour snaps to terrain
                playerReader.WorldPosZ = 0;
            }
            else if (failedAttempt == 1 && bits.Indoors())
            {
                // try to find closest spawn point
                (Creature creature, Vector3 worldPos) = areaDB.FindClosestCreatureByNpcFlag(NpcFlags.None, playerReader.WorldPos);
                playerReader.WorldPosZ = worldPos.Z;

                logger.LogWarning("Found closest spawn {Name}", creature.Name);
            }
            else if (failedAttempt == 2 && bits.Indoors() && playerReader.WorldPosZ != 0)
            {
                // Last-resort indoor recovery: let NavmeshEndpointResolver pick lowest interior floor (1F)
                playerReader.WorldPosZ = 0;
            }
 
            if (failedAttempt > 2)
            {
                failedAttempt = 0;
                stuckDetector.SetTargetLocation(result.EndW);
                stuckDetector.Update();

                OnNoPathFound?.Invoke();
            }
            return;
        }

        failedAttempt = 0;
        // TODO: fix this later
        //if (!isTriviallyClose)
        {
            LogPathfinderSuccess(logger, result.Distance, result.StartW, result.EndW, result.ElapsedMs);

            // When the player starts slightly off-navmesh (e.g., shallow water or ledge),
            // PPather snaps Path[0] onto the nearest walkable poly (>1.5yd away).
            // Prepending a dense linear bridge from StartW -> Path[0] prevents SplineFollower
            // from immediately firing SplineStatus.OffPath on tick 1 in an infinite repath loop.
            Vector3[] effectivePath = result.Path;
            if (effectivePath.Length > 0)
            {
                float startGap = result.StartW.WorldDistanceXYTo(effectivePath[0]);
                if (startGap > 1.5f && startGap <= 25.0f)
                {
                    int bridgeSteps = Math.Max(1, (int)MathF.Ceiling(startGap / 1.5f));
                    Vector3[] bridged = new Vector3[bridgeSteps + effectivePath.Length];
                    float bridgeZ = effectivePath[0].Z != 0 ? effectivePath[0].Z : result.StartW.Z;
                    for (int s = 0; s < bridgeSteps; s++)
                    {
                        float t = (float)s / bridgeSteps;
                        bridged[s] = new Vector3(
                            result.StartW.X + (effectivePath[0].X - result.StartW.X) * t,
                            result.StartW.Y + (effectivePath[0].Y - result.StartW.Y) * t,
                            bridgeZ);
                    }
                    Array.Copy(effectivePath, 0, bridged, bridgeSteps, effectivePath.Length);
                    effectivePath = bridged;
                }
            }

            for (int i = effectivePath.Length - 1; i >= 0; i--)
            {
                routeToNextWaypoint.Push(effectivePath[i]);
            }

            if (splineSettings.Enabled && pather.PathsAreSmoothed)
            {
                // The spline follower consumes the path raw - the density IS
                // the mechanism. Douglas-Peucker would gut it on straights and
                // leave clusters only at turns, which is exactly the shape the
                // legacy popper mishandles.
                spline.SetPath(effectivePath, playerReader.RunSpeed);
                if (playerReader.WorldPosZ == 0f && effectivePath.Length > 0 && effectivePath[0].Z != 0f)
                {
                    playerReader.WorldPosZ = effectivePath[0].Z;
                }
                LogSplineLoaded(logger, effectivePath.Length, playerReader.RunSpeed);
            }
            else if (ShouldSimplify)
            {
                SimplyfyRouteToWaypoint();
            }
        }

        if (routeToNextWaypoint.Count == 0)
        {
            if (!wayPoints.TryPeek(out Vector3 fallbackWp))
            {
                UpdateTotalRoute();
                return;
            }
            routeToNextWaypoint.Push(fallbackWp);

            if (debug)
                LogDebug($"RefillRouteToNextWaypoint -- WayPoint reached! {wayPoints.Count}");
        }

        // The spline branch seeds a short-lookahead progress target: the
        // legacy peek is the first route point, which is roughly the player's
        // own position and only works because the legacy popper immediately
        // replaces it. Preserve the 20s unreachable clock when repathing to
        // the same waypoint so stuck repaths cannot reset IsUnreachable.
        bool isNewDestination = lastPathDestination != result.EndW;
        lastPathDestination = result.EndW;
        if (isNewDestination)
        {
            rapidRepathCount = 0;
            rapidRepathWindowStartMs = 0;
        }
        if (SplineActive)
        {
            stuckDetector.SetTargetLocation(spline.PointAt(2), resetUnreachable: isNewDestination);
        }
        else if (routeToNextWaypoint.TryPeek(out Vector3 nextPt))
        {
            stuckDetector.SetTargetLocation(nextPt, resetUnreachable: isNewDestination);
        }
        UpdateTotalRoute();

        OnPathCalculated?.Invoke();
    }

    private void HandleRapidSameSpotRepath(Vector3 playerW)
    {
        long nowMs = Environment.TickCount64;
        if (rapidRepathWindowStartMs == 0 ||
            nowMs - rapidRepathWindowStartMs > 15_000 ||
            playerW.WorldDistanceXYTo(rapidRepathOriginW) >= 5.0f)
        {
            rapidRepathOriginW = playerW;
            rapidRepathWindowStartMs = nowMs;
            rapidRepathCount = 1;
            return;
        }

        rapidRepathCount++;
        if (rapidRepathCount >= 2)
        {
            logger.LogWarning(
                "Navigation: Rapid same-spot repath #{Count} within {Sec:0.1}s at ({X:0.1},{Y:0.1}) - forcing physical unstuck!",
                rapidRepathCount, (nowMs - rapidRepathWindowStartMs) / 1000.0, playerW.X, playerW.Y);
            RecordObstacleAhead(playerW, playerReader.Direction, nowMs);
            ReleaseTurnKeys();
            stuckDetector.ForceUnstuck(token);
            rapidRepathOriginW = playerReader.WorldPos;
            rapidRepathWindowStartMs = Environment.TickCount64;
        }
    }

    private void PathFinderThread()
    {
        while (!token.IsCancellationRequested)
        {
            manualReset.Reset();
            if (pathRequests.TryPeek(out PathRequest pathRequest))
            {
                try
                {
                    Vector3[] path = pather.FindWorldRoute(pathRequest.MapId, pathRequest.StartIndoors, pathRequest.StartW, pathRequest.EndW);
                    if (active)
                    {
                        pathResults.Enqueue(new PathResult(pathRequest, path, pathRequest.Callback));
                    }
                    pathRequests.Dequeue();
                }
                catch (Exception ex) when (ex is BadImageFormatException or DllNotFoundException or PlatformNotSupportedException)
                {
                    // Native StormLib (MPQ reader) failed to load - almost always a
                    // missing or architecture-mismatched MPQ\StormLib_<arch>.dll.
                    // Stop the thread instead of taking the whole process down.
                    LogNativePathingLoadFailed(logger, ex);
                    pathRequests.Dequeue();
                    break;
                }
            }
            manualReset.Wait();
        }

        LogThreadStopped(logger);
    }

    private float ReachedDistance(float minDistance)
    {
        float speed = playerReader.RunSpeed;
        if (speed <= 0f)
        {
            // Fallback: addon data unavailable
            return mountHandler.IsMounted()
                ? MinDistanceMount
                : bits.Indoors()
                    ? IndoorMinDistance
                    : minDistance;
        }

        float baseDistance = bits.Indoors() ? IndoorMinDistance : minDistance;
        float lookAhead = bits.Indoors() ? INDOOR_LOOK_AHEAD : OUTDOOR_LOOK_AHEAD;
        return Max(baseDistance, speed * lookAhead);
    }

    private void ReduceByDistance(Vector3 playerW, float minDistance)
    {
        while (routeToNextWaypoint.Count > 0 &&
            playerW.WorldDistanceXYTo(routeToNextWaypoint.Peek()) < ReachedDistance(minDistance))
        {
            routeToNextWaypoint.Pop();
        }
    }

    private void AdjustHeading(float heading, CancellationToken token)
    {
        float diff1 = Abs(Tau + heading - playerReader.Direction) % Tau;
        float diff2 = Abs(heading - playerReader.Direction - Tau) % Tau;

        float diff = Min(diff1, diff2);
        if (diff > minAngleToTurn)
        {
            if (diff > minAngleToStopBeforeTurn)
            {
                stopMoving.Stop();
            }

            playerDirection.SetDirection(heading, routeToNextWaypoint.Peek(), ReachedDistance(OutDoorMinDistance), token);
        }
    }

    private bool AdjustNextWaypointPointToClosest()
    {
        if (wayPoints.Count < 2) { return false; }

        Vector3 A = wayPoints.Pop();
        Vector3 B = wayPoints.Peek();
        Vector2 result = VectorExt.GetClosestPointOnLineSegment(A.AsVector2(), B.AsVector2(), playerReader.WorldPos.AsVector2());
        Vector3 newPoint = new(result.X, result.Y, playerReader.WorldPosZ);

        if (newPoint.WorldDistanceXYTo(wayPoints.Peek()) > OutDoorMinDistance)
        {
            wayPoints.Push(newPoint);
            if (debug)
                LogDebug("Adjusted resume point");

            return false;
        }

        if (debug)
            LogDebug("Skipped next point in path");

        return true;
    }

    private void V1_AttemptToKeepRouteToWaypoint()
    {
        float totalDistance = VectorExt.TotalDistance<Vector3>(TotalRoute, VectorExt.WorldDistanceXY);
        if (totalDistance > MaxDistance / 2)
        {
            Vector3 playerW = playerReader.WorldPos;
            float distanceToRoute = playerW.WorldDistanceXYTo(routeToNextWaypoint.Peek());
            float distanceToPrevLoc = playerW.WorldDistanceXYTo(playerWorldPos);
            float dynamicThreshold = 2 * ReachedDistance(OutDoorMinDistance);
            if (distanceToRoute > dynamicThreshold &&
                distanceToPrevLoc > dynamicThreshold)
            {
                LogV1ClearRouteToWaypoint(logger, patherName, distanceToRoute);
                routeToNextWaypoint.Clear();
            }
            else
            {
                LogV1KeepRouteToWaypoint(logger, patherName, distanceToRoute);
                ResetStuckParameters();
            }
        }
        else
        {
            LogV1ClearRouteToWaypointTooFar(logger, patherName, totalDistance, MaxDistance / 2);
            routeToNextWaypoint.Clear();
        }
    }

    private float SimplifyTolerance()
    {
        float speed = playerReader.RunSpeed;
        float baseTolerance = OutDoorMinDistance / 2;
        return speed <= 0f ? baseTolerance : Max(baseTolerance, speed * SIMPLIFY_LOOK_AHEAD);
    }

    private void SimplyfyRouteToWaypoint()
    {
        const bool HighQuality = false;
        Span<Vector3> reduced = PathSimplify.Simplify(routeToNextWaypoint.ToArray(), SimplifyTolerance(), HighQuality);
        if (debug)
            LogDebug($"{nameof(SimplyfyRouteToWaypoint)} {routeToNextWaypoint.Count} -> {reduced.Length} | HQ: {HighQuality}");

        routeToNextWaypoint.Clear();
        for (int i = reduced.Length - 1; i >= 0; i--)
        {
            routeToNextWaypoint.Push(reduced[i]);
        }
    }

    private void UpdateTotalRoute()
    {
        TotalRoute = new Vector3[routeToNextWaypoint.Count + wayPoints.Count];
        routeToNextWaypoint.CopyTo(TotalRoute, 0);
        wayPoints.CopyTo(TotalRoute, routeToNextWaypoint.Count);
    }

    private bool HasBeenActiveRecently()
    {
        return (DateTime.UtcNow - LastActive).TotalSeconds < 2;
    }


    private void LogDebug(string text)
    {
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("D: {Text}", text);
    }

    #region Logging

    [LoggerMessage(
        EventId = 0046,
        Level = LogLevel.Warning,
        Message = "Pathfinder - Trivial: {isTriviallyClose} | {elapsedMs}ms - {startW} -> {endW}")]
    static partial void LogPathfinderTrivial(ILogger logger, bool isTriviallyClose, double elapsedMs, Vector3 startW, Vector3 endW);

    [LoggerMessage(
        EventId = 0047,
        Level = LogLevel.Debug,
        Message = "Thread stopped!")]
    static partial void LogThreadStopped(ILogger logger);

    [LoggerMessage(
        EventId = 0048,
        Level = LogLevel.Error,
        Message = "Local pathing disabled: failed to load native StormLib. " +
            "Ensure MPQ/StormLib_<arch>.dll exists and matches the process architecture " +
            "(x64/x86/arm64).")]
    static partial void LogNativePathingLoadFailed(ILogger logger, Exception ex);

    [LoggerMessage(
        EventId = 0040,
        Level = LogLevel.Warning,
        Message = "Unable to find path {start} -> {end}. Character may stuck! {elapsedMs}ms")]
    static partial void LogPathfinderFailed(ILogger logger, Vector3 start, Vector3 end, double elapsedMs);

    [LoggerMessage(
        EventId = 0041,
        Level = LogLevel.Information,
        Message = "Pathfinder - {distance} - {start} -> {end} {elapsedMs}ms")]
    static partial void LogPathfinderSuccess(ILogger logger, float distance, Vector3 start, Vector3 end, double elapsedMs);

    [LoggerMessage(
        EventId = 0042,
        Level = LogLevel.Information,
        Message = "Clear route to waypoint! Stucked for {elapsedMs}ms")]
    static partial void LogClearRouteToWaypointStuck(ILogger logger, double elapsedMs);

    [LoggerMessage(
        EventId = 0043,
        Level = LogLevel.Information,
        Message = "[{name}] distance from nearlest point is {distance}. Have to clear RouteToWaypoint.")]
    static partial void LogV1ClearRouteToWaypoint(ILogger logger, string name, float distance);

    [LoggerMessage(
        EventId = 0044,
        Level = LogLevel.Information,
        Message = "[{name}] distance is close {distance}. Keep RouteToWaypoint.")]
    static partial void LogV1KeepRouteToWaypoint(ILogger logger, string name, float distance);

    [LoggerMessage(
        EventId = 0045,
        Level = LogLevel.Information,
        Message = "[{name}] total distance {totalDistance} > {maxDistancehalf}. Have to clear RouteToWaypoint.")]
    static partial void LogV1ClearRouteToWaypointTooFar(ILogger logger, string name, float totalDistance, float maxDistancehalf);

    [LoggerMessage(
        EventId = 0046,
        Level = LogLevel.Warning,
        Message = "Spline follower off path by {distance:0.0}yd - requesting a fresh path")]
    static partial void LogSplineOffPath(ILogger logger, float distance);

    [LoggerMessage(
        EventId = 0049,
        Level = LogLevel.Information,
        Message = "Follower: {which} (SplineFollower.Enabled={enabled}, PathsAreSmoothed={smoothed}, WalkKey={canWalk})")]
    static partial void LogFollowerSelected(ILogger logger, string which, bool enabled, bool smoothed, bool canWalk);

    [LoggerMessage(
        EventId = 0050,
        Level = LogLevel.Debug,
        Message = "Spline loaded: {points} points, runSpeed {runSpeed:0.0}")]
    static partial void LogSplineLoaded(ILogger logger, int points, float runSpeed);

    [LoggerMessage(
        EventId = 0051,
        Level = LogLevel.Trace,
        Message = "Spline consumed {consumed} point(s), {remaining} remain")]
    static partial void LogSplineConsumed(ILogger logger, int consumed, int remaining);

    [LoggerMessage(
        EventId = 0052,
        Level = LogLevel.Debug,
        Message = "Spline segment completed, {waypointsRemaining} waypoint(s) remain")]
    static partial void LogSplineCompleted(ILogger logger, int waypointsRemaining);

    [LoggerMessage(
        EventId = 0053,
        Level = LogLevel.Debug,
        Message = "Spline brake={braking} (offPath {offPath:0.0}yd)")]
    static partial void LogSplineBrake(ILogger logger, bool braking, float offPath);

    [LoggerMessage(
        EventId = 0054,
        Level = LogLevel.Debug,
        Message = "Spline walk-speed={walk}")]
    static partial void LogSplineWalkToggle(ILogger logger, bool walk);

    [LoggerMessage(
        EventId = 0055,
        Level = LogLevel.Warning,
        Message = "Spline wants walk-speed hairpin approach but no walk key bound (TOGGLERUN/WalkKey); staying at run speed")]
    static partial void LogSplineNoWalkKey(ILogger logger);

    #endregion
}