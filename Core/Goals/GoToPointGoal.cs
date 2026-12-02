using Core.GOAP;

using Microsoft.Extensions.Logging;

using SharedLib.Extensions;

using System;
using System.Numerics;

namespace Core.Goals;

/// <summary>
/// Pure 3D point-to-point navigation goal driven by live wowf Navmesh + GPU VisualPerceptionState.
/// Activated whenever a destination is set on <see cref="VisualPerceptionState"/>; does not pull mobs.
/// </summary>
public sealed class GoToPointGoal : GoapGoal, IGoapEventListener, IRouteProvider, IDisposable
{
    public override float Cost => 1.2f;

    private readonly ILogger<GoToPointGoal> logger;
    private readonly IBotController botController;
    private readonly PlayerReader playerReader;
    private readonly Navigation navigation;
    private readonly VisualPerceptionState vision;

    private Vector3 activeTarget;
    private long activeSetTick;
    private int noPathCount;

    public DateTime LastActive => navigation.LastActive;
    public Vector3[] MapRoute() => Array.Empty<Vector3>();
    public Vector3[] PathingRoute() => navigation.TotalRoute;
    public bool HasNext() => navigation.HasNext();
    public Vector3 NextMapPoint() => navigation.NextMapPoint();

    public GoToPointGoal(
        ILogger<GoToPointGoal> logger,
        IBotController botController,
        PlayerReader playerReader,
        Navigation navigation,
        VisualPerceptionState vision)
        : base("GoToPoint")
    {
        this.logger = logger;
        this.botController = botController;
        this.playerReader = playerReader;
        this.navigation = navigation;
        this.vision = vision;

        AddPrecondition(GoapKey.isdead, false);
        AddPrecondition(GoapKey.producedcorpse, false);
        AddPrecondition(GoapKey.consumecorpse, false);
        AddPrecondition(GoapKey.shouldloot, false);
        AddPrecondition(GoapKey.shouldgather, false);
        // Do NOT gate on incombat=false: during pure travel, taking road aggro from a higher-level
        // mob must keep running toward the destination to leash rather than stopping to fight.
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

        LoadCurrentDestination();
    }

    public override void OnExit()
    {
        navigation.OnDestinationReached -= HandleReached;
        navigation.OnNoPathFound -= HandleNoPath;
        navigation.StopMovement();
        navigation.Stop();
    }

    private void LoadCurrentDestination()
    {
        NavDestinationSnapshot d = vision.GetDestinationSnapshot();
        if (!d.Active)
            return;

        activeTarget = new Vector3(d.WorldX, d.WorldY, d.WorldZ);
        activeSetTick = d.SetTickMs;
        noPathCount = 0;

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
        // Guard against stale Navigation.OnDestinationReached firing from a superseded waypoint
        // while activeTarget was just updated to a further road waypoint!
        if (dxy > 10.0f && vision.HasActiveDestination)
        {
            logger.LogWarning("GoToPoint: ignoring stale OnDestinationReached (dxy={Dxy:F2}yd > 10yd) at ({X:F1},{Y:F1}), reloading active target ({Tx:F1},{Ty:F1})",
                dxy, pw.X, pw.Y, activeTarget.X, activeTarget.Y);
            LoadCurrentDestination();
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
}
