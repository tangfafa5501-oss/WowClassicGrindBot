using Core.GOAP;

using Microsoft.Extensions.Logging;

using SharedLib.Extensions;

using System;
using System.Numerics;

using static System.MathF;

namespace Core.Goals;

public sealed class WrongZoneGoal : GoapGoal
{
    public override float Cost => 19f;

    private readonly ILogger<WrongZoneGoal> logger;
    private readonly ConfigurableInput input;
    private readonly PlayerReader playerReader;
    private readonly PlayerDirection playerDirection;
    private readonly StuckDetector stuckDetector;
    private readonly ClassConfiguration classConfig;
    private readonly IPPather pather;
    private readonly AddonBits bits;

    private long last3DScanMs;
    private const long ScanIntervalMs = 33;
    private const float ScanRangeYd = 6.5f;
    private const float SteerThresholdYd = 2.6f;

    private float lastDistance = 999;

    public DateTime LastActive { get; private set; }

    public WrongZoneGoal(ILogger<WrongZoneGoal> logger,
        PlayerReader playerReader, ConfigurableInput input,
        PlayerDirection playerDirection,
        StuckDetector stuckDetector, ClassConfiguration classConfig,
        IPPather pather, AddonBits bits)
        : base(nameof(WrongZoneGoal))
    {
        this.playerReader = playerReader;
        this.input = input;
        this.playerDirection = playerDirection;
        this.logger = logger;
        this.stuckDetector = stuckDetector;
        this.classConfig = classConfig;
        this.pather = pather;
        this.bits = bits;

        AddPrecondition(GoapKey.incombat, false);
    }

    public override bool CanRun()
    {
        return playerReader.UIMapId.Value == classConfig.WrongZone.ZoneId;
    }

    public override void Update()
    {
        Vector3 exitMap = classConfig.WrongZone.ExitZoneLocation;

        // 30 Hz real-time 3D Navmesh obstacle fan scanner: never drive straight into a wall/fence.
        long nowMs = Environment.TickCount64;
        if (!bits.Falling() && !bits.Swimming() && nowMs - last3DScanMs >= ScanIntervalMs)
        {
            last3DScanMs = nowMs;
            if (pather.TryScanObstacleFan3D(
                    playerReader.UIMapId.Value,
                    bits.Indoors(),
                    playerReader.WorldPos,
                    playerReader.Direction,
                    ScanRangeYd,
                    out float frontClear,
                    out float leftClear,
                    out float rightClear) &&
                frontClear < SteerThresholdYd)
            {
                ConsoleKey steerKey = leftClear >= rightClear ? input.TurnLeftKey : input.TurnRightKey;
                if (frontClear < 1.5f)
                    input.StopForward(true);
                input.PressFixed(steerKey, 160, default);
                input.StartForward(true);
                LastActive = DateTime.UtcNow;
                return;
            }
        }

        input.StartForward(true);

        if ((DateTime.UtcNow - LastActive).TotalMilliseconds > 10000)
        {
            stuckDetector.SetTargetLocation(exitMap);
        }

        Vector3 playerMap = playerReader.MapPos;
        float mapDistance = playerMap.MapDistanceXYTo(exitMap);
        float heading = DirectionCalculator.CalculateMapHeading(playerMap, exitMap);

        if (lastDistance < mapDistance)
        {
            logger.LogInformation("Further away");
            playerDirection.SetDirection(heading, exitMap);
        }
        else if (!stuckDetector.IsGettingCloser())
        {
            input.StartForward(true);

            if (HasBeenActiveRecently())
            {
                stuckDetector.Update();
            }
            else
            {
                logger.LogInformation("Resuming movement");
            }
        }
        else
        {
            float diff1 = Abs(Tau + heading - playerReader.Direction) % Tau;
            float diff2 = Abs(heading - playerReader.Direction - Tau) % Tau;

            if (Min(diff1, diff2) > 0.3)
            {
                logger.LogInformation("Correcting direction");
                playerDirection.SetDirection(heading, exitMap);
            }
        }

        lastDistance = mapDistance;

        LastActive = DateTime.UtcNow;
    }

    private bool HasBeenActiveRecently()
    {
        return (DateTime.UtcNow - LastActive).TotalMilliseconds < 2000;
    }
}