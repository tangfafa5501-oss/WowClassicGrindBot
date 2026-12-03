using Core.Database;
using Core.GOAP;

using Microsoft.Extensions.Logging;

using SharedLib;

using System;
using System.Buffers;
using System.Numerics;

using static System.Diagnostics.Stopwatch;

namespace Core.Goals;

public sealed class FleeGoal : GoapGoal, IRouteProvider
{
    public override float Cost => 3.1f;

    private const float MIN_FLEE_YARDS = 55f;
    private const float EXTEND_FLEE_YARDS = 65f;
    private const double EXTEND_COOLDOWN_MS = 1200;

    private readonly ILogger<CombatGoal> logger;
    private readonly ConfigurableInput input;
    private readonly ClassConfiguration classConfig;
    private readonly Wait wait;
    private readonly PlayerReader playerReader;
    private readonly Navigation navigation;
    private readonly AddonBits bits;
    private readonly CastingHandler castingHandler;
    private readonly IPPather pather;

    private readonly SafeSpotCollector safeSpotCollector;

    private Vector3[] MapPoints = [];
    private Vector2 fleeWorldDir;
    private long lastExtendTimestamp;
    private int extendCount;

    public FleeGoal(ILogger<CombatGoal> logger, ConfigurableInput input,
        Wait wait, PlayerReader playerReader, AddonBits bits,
        CastingHandler castingHandler,
        ClassConfiguration classConfiguration, Navigation playerNavigation,
        ClassConfiguration classConfig,
        SafeSpotCollector safeSpotCollector,
        IPPather pather)
        : base(nameof(FleeGoal))
    {
        this.logger = logger;
        this.input = input;

        this.wait = wait;
        this.playerReader = playerReader;
        this.navigation = playerNavigation;
        this.bits = bits;
        this.castingHandler = castingHandler;

        this.classConfig = classConfig;

        AddPrecondition(GoapKey.incombat, true);

        Keys = classConfiguration.Flee.Sequence;

        this.safeSpotCollector = safeSpotCollector;
        this.pather = pather;
    }

    #region IRouteProvider

    public DateTime LastActive => navigation.LastActive;

    public Vector3[] MapRoute() => MapPoints;

    public Vector3[] PathingRoute()
    {
        return navigation.TotalRoute;
    }

    public bool HasNext()
    {
        return navigation.HasNext();
    }

    public Vector3 NextMapPoint()
    {
        return navigation.NextMapPoint();
    }

    #endregion

    public override bool CanRun()
    {
        return Keys.Length > 0 && Keys[0].CanRun();
    }

    public override void OnEnter()
    {
        input.PressStopAttack();

        Vector3[] snapshot;
        lock (safeSpotCollector.MapLocations)
        {
            int count = safeSpotCollector.MapLocations.Count;
            snapshot = new Vector3[count];
            safeSpotCollector.MapLocations.CopyTo(snapshot, 0);
        }

        Span<Vector3> simplified = snapshot.Length > 0
            ? PathSimplify.Simplify(snapshot, PathSimplify.HALF, true)
            : Span<Vector3>.Empty;

        Vector3 playerWorld = playerReader.WorldPos;
        WorldMapArea wma = playerReader.WorldMapArea;
        float distYards = 0f;
        Vector2 dir = DirectionCalculator.ToNormalRadianNoFlip(playerReader.Direction + MathF.PI);

        if (simplified.Length > 0)
        {
            Vector3 farWorld = WorldMapAreaDB.ToWorld_FlipXY(simplified[^1], wma);
            Vector2 delta = new(farWorld.X - playerWorld.X, farWorld.Y - playerWorld.Y);
            distYards = delta.Length();
            if (distYards >= 4f)
            {
                dir = delta / distYards;
            }
        }
        else
        {
            // No breadcrumb trail yet: probe 3D Navmesh behind the player to avoid fleeing straight into a dead-end mine wall.
            float backHeading = playerReader.Direction + MathF.PI;
            if (pather.TryScanObstacleFan3D(
                    playerReader.UIMapId.Value,
                    bits.Indoors(),
                    playerWorld,
                    backHeading,
                    12f,
                    out float backClear,
                    out float backLeftClear,
                    out float backRightClear))
            {
                float bestHeading = backHeading;
                if (backLeftClear > backClear + 1.5f && backLeftClear >= backRightClear)
                    bestHeading = backHeading + 0.837758f;
                else if (backRightClear > backClear + 1.5f)
                    bestHeading = backHeading - 0.837758f;
                dir = new Vector2(MathF.Cos(bestHeading), MathF.Sin(bestHeading));
            }
        }

        fleeWorldDir = dir;
        lastExtendTimestamp = GetTimestamp();
        extendCount = 0;

        if (distYards < MIN_FLEE_YARDS)
        {
            Vector3 extended = ProjectEscapeMapPoint(playerWorld, wma, fleeWorldDir, EXTEND_FLEE_YARDS);
            MapPoints = new Vector3[simplified.Length + 1];
            simplified.CopyTo(MapPoints);
            MapPoints[^1] = extended;
        }
        else
        {
            MapPoints = simplified.ToArray();
        }

        logger.LogWarning(
            "FleeGoal entered! hp={Hp}% safeSpots={Spots} distYards={Dist:F1} routePts={Pts} target=({X:F1},{Y:F1})",
            playerReader.HealthPercent(), snapshot.Length, distYards, MapPoints.Length,
            MapPoints.Length > 0 ? MapPoints[^1].X : 0f,
            MapPoints.Length > 0 ? MapPoints[^1].Y : 0f);

        navigation.SetWayPoints(MapPoints);
        navigation.ResetStuckParameters();
    }

    public override void OnExit()
    {
        logger.LogWarning("FleeGoal exited! combat={Combat} hp={Hp}% pos=({X:F1},{Y:F1})",
            bits.Combat(), playerReader.HealthPercent(), playerReader.MapX, playerReader.MapY);

        safeSpotCollector.Reduce(playerReader.MapPosNoZ);

        navigation.Stop();
        navigation.StopMovement();

        if (bits.Target())
        {
            input.PressClearTarget();
        }
    }

    public override void Update()
    {
        wait.Update();

        // Keep fleeing along Navmesh if we reached the end of recorded safe spots while mobs still chase us
        if (bits.Combat() &&
            (!navigation.HasNext() || navigation.IsUnreachable) &&
            GetElapsedTime(lastExtendTimestamp).TotalMilliseconds >= EXTEND_COOLDOWN_MS)
        {
            lastExtendTimestamp = GetTimestamp();
            extendCount++;

            if (navigation.IsUnreachable)
            {
                // Rotate escape direction by 60 degrees if blocked by terrain
                float cos = MathF.Cos(MathF.PI / 3f);
                float sin = MathF.Sin(MathF.PI / 3f);
                fleeWorldDir = new(
                    fleeWorldDir.X * cos - fleeWorldDir.Y * sin,
                    fleeWorldDir.X * sin + fleeWorldDir.Y * cos);
            }

            Vector3 nextEscape = ProjectEscapeMapPoint(
                playerReader.WorldPos, playerReader.WorldMapArea, fleeWorldDir, EXTEND_FLEE_YARDS);
            MapPoints = [nextEscape];
            logger.LogWarning(
                "FleeGoal extended escape #{Count} (hp={Hp}%) -> ({X:F1},{Y:F1})",
                extendCount, playerReader.HealthPercent(), nextEscape.X, nextEscape.Y);
            navigation.SetWayPoints(MapPoints);
            navigation.ResetStuckParameters();
        }

        navigation.Update();

        // first element is skipped 
        // its part of the Goal Custom Condition
        ReadOnlySpan<KeyAction> span = Keys;
        for (int i = 1; i < span.Length; i++)
        {
            KeyAction keyAction = span[i];

            if (castingHandler.SpellInQueue() && !keyAction.BaseAction)
            {
                continue;
            }

            if (castingHandler.CastIfReady(keyAction,
                keyAction.Interrupts.Count > 0
                ? keyAction.CanBeInterrupted
                : bits.Combat))
            {
                break;
            }
        }
    }

    private static Vector3 ProjectEscapeMapPoint(Vector3 playerWorld, WorldMapArea wma, Vector2 worldDir, float yards)
    {
        Vector3 destWorld = new(
            playerWorld.X + worldDir.X * yards,
            playerWorld.Y + worldDir.Y * yards,
            playerWorld.Z);
        Vector3 mapPt = WorldMapAreaDB.ToMap_FlipXY(destWorld, wma);
        return new(
            Math.Clamp(mapPt.X, 2f, 98f),
            Math.Clamp(mapPt.Y, 2f, 98f),
            0f);
    }
}
