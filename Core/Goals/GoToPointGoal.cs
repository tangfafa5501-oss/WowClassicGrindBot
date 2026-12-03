using Core.GOAP;

using Microsoft.Extensions.Logging;

using SharedLib.Extensions;

using System;
using System.Diagnostics;
using System.Numerics;

namespace Core.Goals;

/// <summary>
/// Pure 3D point-to-point navigation goal driven by live wowf Navmesh + GPU VisualPerceptionState.
/// Activated whenever a destination is set on <see cref="VisualPerceptionState"/>; proactively clears
/// close blocking hostile red mobs one-by-one along the path rather than running into mob packs.
/// </summary>
public sealed class GoToPointGoal : GoapGoal, IGoapEventListener, IRouteProvider, IDisposable
{
    public override float Cost => 1.2f;

    private const int HOSTILE_PROBE_INTERVAL_MS = 750;
    private const int HOSTILE_PROBE_SETTLE_MS = 260;
    private const int PATH_BLOCKER_RANGE_YD = 18;

    private readonly ILogger<GoToPointGoal> logger;
    private readonly IBotController botController;
    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly ConfigurableInput input;
    private readonly IBlacklist targetBlacklist;
    private readonly IMountHandler mountHandler;
    private readonly Navigation navigation;
    private readonly VisualPerceptionState vision;

    private Vector3 activeTarget;
    private long activeSetTick;
    private int noPathCount;
    private long lastHostileProbeAt;
    private long hostileProbeStartedAt;
    private bool hostileProbeSettling;
    private int lastEngagedBlockerGuid;
    private long lastEngagedBlockerAt;

    public DateTime LastActive => navigation.LastActive;
    public Vector3[] MapRoute() => Array.Empty<Vector3>();
    public Vector3[] PathingRoute() => navigation.TotalRoute;
    public bool HasNext() => navigation.HasNext();
    public Vector3 NextMapPoint() => navigation.NextMapPoint();

    public GoToPointGoal(
        ILogger<GoToPointGoal> logger,
        IBotController botController,
        PlayerReader playerReader,
        AddonBits bits,
        ConfigurableInput input,
        IBlacklist targetBlacklist,
        IMountHandler mountHandler,
        Navigation navigation,
        VisualPerceptionState vision)
        : base("GoToPoint")
    {
        this.logger = logger;
        this.botController = botController;
        this.playerReader = playerReader;
        this.bits = bits;
        this.input = input;
        this.targetBlacklist = targetBlacklist;
        this.mountHandler = mountHandler;
        this.navigation = navigation;
        this.vision = vision;

        AddPrecondition(GoapKey.isdead, false);
        AddPrecondition(GoapKey.producedcorpse, false);
        AddPrecondition(GoapKey.consumecorpse, false);
        AddPrecondition(GoapKey.shouldloot, false);
        // Do NOT gate on shouldgather (stays true for non-skinnable corpses) or incombat=false:
        // path blockers are cleared one-by-one via VisualPerceptionState.SetPathBlocker().
    }

    public override bool CanRun() => vision.HasActiveDestination;

    public void Dispose()
    {
        navigation.OnDestinationReached -= HandleReached;
        navigation.OnNoPathFound -= HandleNoPath;
        navigation.Dispose();
    }

    public void OnGoapEvent(GoapEventArgs e)
    {
        if (e is ResumeEvent)
        {
            navigation.ResetStuckParameters();
        }
    }

    public override void OnEnter()
    {
        navigation.OnDestinationReached -= HandleReached;
        navigation.OnNoPathFound -= HandleNoPath;
        navigation.OnDestinationReached += HandleReached;
        navigation.OnNoPathFound += HandleNoPath;

        hostileProbeSettling = false;
        LoadCurrentDestination();
    }

    public override void OnExit()
    {
        hostileProbeSettling = false;
        navigation.OnDestinationReached -= HandleReached;
        navigation.OnNoPathFound -= HandleNoPath;
        navigation.StopMovement();
        navigation.Stop();
    }

    private int wrongFloorRetryCount;
    private int sameSpotReachedCount;
    private Vector3 lastReachedPos;

    private void LoadCurrentDestination(bool resetFloorRetry = true)
    {
        NavDestinationSnapshot d = vision.GetDestinationSnapshot();
        if (!d.Active)
            return;

        activeTarget = new Vector3(d.WorldX, d.WorldY, d.WorldZ);
        activeSetTick = d.SetTickMs;
        noPathCount = 0;
        if (resetFloorRetry)
        {
            wrongFloorRetryCount = 0;
            sameSpotReachedCount = 0;
            lastReachedPos = default;
        }

        navigation.ResetStuckParameters();
        navigation.SparseWaypoints = true;
        navigation.SetWayPoints([activeTarget]);

        logger.LogInformation("GoToPoint: starting pure 3D walk to '{Label}' ({X:F1}, {Y:F1}, {Z:F1})",
            d.Label, activeTarget.X, activeTarget.Y, activeTarget.Z);
    }

    private void HandleReached()
    {
        Vector3 pw = playerReader.WorldPos;
        float dxy = pw.WorldDistanceXYTo(activeTarget);
        float dz = activeTarget.Z != 0 && pw.Z != 0 ? MathF.Abs(pw.Z - activeTarget.Z) : 0f;

        if (lastReachedPos != default && pw.WorldDistanceXYTo(lastReachedPos) < 3.0f)
        {
            sameSpotReachedCount++;
        }
        else
        {
            sameSpotReachedCount = 1;
            lastReachedPos = pw;
        }

        // Guard against stale OnDestinationReached OR partial long-distance path stopping on the wrong floor
        // directly below/above a multi-floor building/tower/cave target (e.g. dz=31yd in Northshire Abbey).
        // Cap BOTH dxy>10 and dz>6 with sameSpotReachedCount < 3 so an unreachable cliff/ledge target
        // (e.g. QuestArea_3521 Z=1339.9 above ground Z=1322.9) NEVER spins 448x in place stutter-stepping!
        bool canRetry = sameSpotReachedCount < 3 && wrongFloorRetryCount < 3;
        if (canRetry && (dxy > 10.0f || dz > 6.0f) && vision.HasActiveDestination)
        {
            if (dz > 6.0f)
                wrongFloorRetryCount++;
            logger.LogWarning(
                "GoToPoint: not yet at 3D target (dxy={Dxy:F2}yd, dz={Dz:F2}yd, floorRetry={Retry}, sameSpot={SameSpot}) at ({X:F1},{Y:F1},{Z:F1}), re-pathing to ({Tx:F1},{Ty:F1},{Tz:F1})",
                dxy, dz, wrongFloorRetryCount, sameSpotReachedCount, pw.X, pw.Y, pw.Z, activeTarget.X, activeTarget.Y, activeTarget.Z);
            LoadCurrentDestination(resetFloorRetry: false);
            return;
        }
        logger.LogInformation("GoToPoint: destination reached! dxy={Dxy:F2}yd dz={Dz:F2}yd pos=({X:F1},{Y:F1},{Z:F1})",
            dxy, dz, pw.X, pw.Y, pw.Z);
        navigation.StopMovement();
        navigation.Stop();
        vision.MarkDestinationReached();
        if (botController.IsBotActive)
        {
            botController.ToggleBotStatus();
        }
    }

    private void HandleNoPath()
    {
        noPathCount++;
        logger.LogWarning("GoToPoint: NoPathFound #{Count} toward ({X:F1},{Y:F1},{Z:F1})",
            noPathCount, activeTarget.X, activeTarget.Y, activeTarget.Z);
        if (noPathCount >= 4)
        {
            navigation.StopMovement();
            navigation.Stop();
            vision.MarkDestinationFailed("no_path_found");
            if (botController.IsBotActive)
            {
                botController.ToggleBotStatus();
            }
        }
    }

    public override void Update()
    {
        NavDestinationSnapshot d = vision.GetDestinationSnapshot();
        if (!d.Active)
        {
            navigation.StopMovement();
            navigation.Stop();
            return;
        }

        if (d.SetTickMs != activeSetTick)
        {
            LoadCurrentDestination();
        }

        Vector3 pw = playerReader.WorldPos;
        float dxy = pw.WorldDistanceXYTo(activeTarget);
        bool zKnown = activeTarget.Z == 0 || pw.Z != 0;
        float dz = (activeTarget.Z != 0 && pw.Z != 0) ? MathF.Abs(pw.Z - activeTarget.Z) : 0f;
        if (dxy <= 2.4f && zKnown && dz <= 3.0f)
        {
            HandleReached();
            return;
        }

        if (TryClearHostilePathBlocker(d.Label))
        {
            return;
        }

        navigation.Update();

        if (Environment.TickCount64 - activeSetTick > 3000 && navigation.IsUnreachable)
        {
            logger.LogWarning("GoToPoint: destination unreachable after stuck ladder at pos=({X:F1},{Y:F1},{Z:F1})",
                pw.X, pw.Y, pw.Z);
            navigation.StopMovement();
            navigation.Stop();
            vision.MarkDestinationFailed("unreachable");
            if (botController.IsBotActive)
            {
                botController.ToggleBotStatus();
            }
        }
    }

    private bool TryClearHostilePathBlocker(string label)
    {
        if (bits.Combat() || bits.Dead() || mountHandler.IsMounted() || playerReader.IsCasting() ||
            label.StartsWith("SafePark", StringComparison.OrdinalIgnoreCase))
        {
            hostileProbeSettling = false;
            return false;
        }

        if (playerReader.NearbyHostileCount() == 0)
        {
            hostileProbeSettling = false;
            return false;
        }

        if (hostileProbeSettling)
        {
            if (Stopwatch.GetElapsedTime(hostileProbeStartedAt).TotalMilliseconds < HOSTILE_PROBE_SETTLE_MS)
                return false;
            hostileProbeSettling = false;
        }

        if (bits.Target())
        {
            if (bits.Target_Dead() || !bits.Target_Hostile())
            {
                input.PressClearTarget();
                return false;
            }

            int guid = playerReader.TargetGuid;
            bool targetInOtherCombat = bits.Target_Combat() && !bits.TargetTarget_PlayerOrPet();
            bool isCloseBlocker = playerReader.MaxRange() > 0 && playerReader.MinRange() <= PATH_BLOCKER_RANGE_YD;

            if (guid > 0 && guid == lastEngagedBlockerGuid &&
                lastEngagedBlockerAt > 0 &&
                Stopwatch.GetElapsedTime(lastEngagedBlockerAt).TotalSeconds < 12)
            {
                vision.RecordAbandonedPathBlocker(guid);
                lastEngagedBlockerGuid = 0;
                input.PressClearTarget();
                return false;
            }

            if (isCloseBlocker && !targetInOtherCombat &&
                !vision.IsPathBlockerAbandoned(guid) && !targetBlacklist.Is())
            {
                navigation.StopMovement();
                navigation.Stop();
                lastEngagedBlockerGuid = guid;
                lastEngagedBlockerAt = Stopwatch.GetTimestamp();
                vision.SetPathBlocker(guid);
                logger.LogWarning(
                    "GoToPoint: stopping to clear hostile path blocker guid={Guid} id={Id} range={Min}-{Max}yd ahead!",
                    guid, playerReader.TargetId, playerReader.MinRange(), playerReader.MaxRange());
                return true;
            }

            input.PressClearTarget();
            return false;
        }

        if (Stopwatch.GetElapsedTime(lastHostileProbeAt).TotalMilliseconds >= HOSTILE_PROBE_INTERVAL_MS &&
            !input.TargetNearestTarget.OnCooldown())
        {
            lastHostileProbeAt = Stopwatch.GetTimestamp();
            hostileProbeStartedAt = lastHostileProbeAt;
            hostileProbeSettling = true;
            input.PressNearestTarget();
        }

        return false;
    }
}
