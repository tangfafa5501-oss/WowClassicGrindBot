using Core.GOAP;

using Game;

using Microsoft.Extensions.Logging;

using System;
using System.Numerics;

using static System.Diagnostics.Stopwatch;
using static System.MathF;

namespace Core.Goals;

public sealed class CombatGoal : GoapGoal, IGoapEventListener
{
    public override float Cost => 4f;

    private readonly ILogger<CombatGoal> logger;
    private readonly ConfigurableInput input;
    private readonly ClassConfiguration classConfig;
    private readonly Wait wait;
    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly StopMoving stopMoving;
    private readonly CastingHandler castingHandler;
    private readonly IMountHandler mountHandler;
    private readonly CombatLog combatLog;
    private readonly ActionBarCastTimeReader castTimeReader;
    private readonly ThreatFinder threatFinder;

    private float lastDirection;
    private float lastMinDistance;
    private float lastMaxDistance;
    private int lastFacingErrTime = -1;
    private long lastFacingTurnAt;
    private int consecutiveFacingErrors;
    private int lastTargetHpPct = 100;
    private int lastTargetGuid;
    private long lastDamageProgressAt;

    public CombatGoal(ILogger<CombatGoal> logger, ConfigurableInput input,
        Wait wait, PlayerReader playerReader, StopMoving stopMoving, AddonBits bits,
        ClassConfiguration classConfiguration, ClassConfiguration classConfig,
        CastingHandler castingHandler, CombatLog combatLog,
        IMountHandler mountHandler,
        ActionBarCastTimeReader castTimeReader,
        ThreatFinder threatFinder)
        : base(nameof(CombatGoal))
    {
        this.threatFinder = threatFinder;

        this.logger = logger;
        this.input = input;

        this.wait = wait;
        this.playerReader = playerReader;
        this.bits = bits;
        this.combatLog = combatLog;

        this.stopMoving = stopMoving;
        this.castingHandler = castingHandler;
        this.mountHandler = mountHandler;
        this.classConfig = classConfig;
        this.castTimeReader = castTimeReader;

        AddPrecondition(GoapKey.incombat, true);
        AddPrecondition(GoapKey.hastarget, true);
        AddPrecondition(GoapKey.targetisalive, true);
        AddPrecondition(GoapKey.targethostile, true);
        //AddPrecondition(GoapKey.targettargetsus, true);
        AddPrecondition(GoapKey.incombatrange, true);

        AddEffect(GoapKey.producedcorpse, true);
        AddEffect(GoapKey.targetisalive, false);
        AddEffect(GoapKey.hastarget, false);

        Keys = classConfiguration.Combat.Sequence;
    }

    public void OnGoapEvent(GoapEventArgs e)
    {
        if (e is GoapStateEvent s && s.Key == GoapKey.producedcorpse)
        {
            // have to check range
            // ex. target died far away have to consider the range and approximate
            float distance = (lastMaxDistance + lastMinDistance) / 2f;
            int packedGuid = combatLog.DeadGuid.Value;
            SendGoapEvent(new CorpseEvent(GetCorpseLocation(distance), distance, playerReader.Direction, playerReader.MapPos, packedGuid));
        }
    }

    public override void OnEnter()
    {
        if (mountHandler.IsMounted())
        {
            mountHandler.Dismount();
        }

        // Immediately brake any leftover Forward / F9 Click-to-Move momentum so we never sprint past the mob!
        stopMoving.Stop();

        consecutiveFacingErrors = 0;
        lastFacingErrTime = -1;
        lastFacingTurnAt = 0;
        lastTargetHpPct = playerReader.TargetHealthPercent();
        lastTargetGuid = playerReader.TargetGuid;
        lastDamageProgressAt = GetTimestamp();

        // Immediately snap-face the living target on combat entry (~50ms) even if we were just moving
        // (stopMoving.Stop() was just issued above), then brake immediately so F9 never sprints past.
        if (bits.Target_Alive() &&
            playerReader.IsInMeleeRange() &&
            !bits.SoftInteract_CombatBlocker() &&
            (playerReader.SoftInteract_Id == 0 || playerReader.SoftInteract_Id == playerReader.TargetId))
        {
            input.PressFastInteract();
            wait.Update();
            if (playerReader.IsInMeleeRange() && bits.Moving())
            {
                stopMoving.Stop();
            }
        }

        if (bits.Target_Alive() && !bits.Auto_Attack() && Keys.Length > 0 && Keys[0].Name == "Attack")
        {
            castingHandler.CastIfReady(Keys[0], () => bits.Target_Alive());
        }

        lastDirection = playerReader.Direction;
    }

    public override void OnExit()
    {
        if (combatLog.DamageTakenCount() > 0 && !bits.Target())
        {
            stopMoving.Stop();
        }
    }

    public override void Update()
    {
        wait.Update();

        if (Abs(lastDirection - playerReader.Direction) > PI / 2)
        {
            logger.LogInformation("Turning too fast!");
            stopMoving.Stop();
        }

        lastDirection = playerReader.Direction;
        lastMinDistance = playerReader.MinRange();
        lastMaxDistance = playerReader.MaxRange();

        if (playerReader.IsInMeleeRange() && bits.Moving())
        {
            stopMoving.Stop();
        }

        if (bits.Drowning())
        {
            input.PressJumpAscend();
            return;
        }

        // Only clear dead soft-target lock when we do NOT already have a living target in melee range;
        // otherwise spinning 120deg away from a corpse at our feet spins us AWAY from the living attacker!
        if (bits.SoftInteract_Enabled() && !(bits.Target_Alive() && playerReader.IsInMeleeRange()))
        {
            threatFinder.UnstuckDeadSoftTargetLock();
        }

        int curTargetGuid = playerReader.TargetGuid;
        int curTargetHpPct = playerReader.TargetHealthPercent();
        if (curTargetGuid != lastTargetGuid)
        {
            lastTargetGuid = curTargetGuid;
            lastTargetHpPct = curTargetHpPct;
            lastDamageProgressAt = GetTimestamp();
            consecutiveFacingErrors = 0;
        }
        else if (curTargetHpPct < lastTargetHpPct)
        {
            lastTargetHpPct = curTargetHpPct;
            lastDamageProgressAt = GetTimestamp();
            consecutiveFacingErrors = 0;
        }
        else
        {
            lastTargetHpPct = curTargetHpPct;
        }

        // Never fight with back to an enemy:
        // (1) Immediate trigger on ERR_BADATTACKFACING (which also maps SPELL_FAILED_UNIT_NOT_INFRONT), OR
        // (2) Hard 2.0s melee no-damage watchdog: if the living target is in melee range but has taken
        //     zero HP drop for >= 2.0s (e.g. auto-attack facing error not surfaced to LastUIError),
        //     force F9 snap-face -> backstep + crisp turn so we never stand with our back to a mob!
        bool hasFacingErr = playerReader.LastUIError == UI_ERROR.ERR_BADATTACKFACING;
        bool noDmgStall = !hasFacingErr &&
            bits.Target_Alive() &&
            playerReader.IsInMeleeRange() &&
            !playerReader.IsCasting() &&
            lastDamageProgressAt != 0 &&
            GetElapsedTime(lastDamageProgressAt).TotalMilliseconds >= 2000 &&
            (lastFacingTurnAt == 0 || GetElapsedTime(lastFacingTurnAt).TotalMilliseconds >= 1800);

        if (hasFacingErr || noDmgStall)
        {
            int errTime = playerReader.UIErrorTime.Value;
            if (hasFacingErr)
                playerReader.LastUIError = UI_ERROR.NONE;
            bool isDup = hasFacingErr && errTime != 0 && errTime == lastFacingErrTime;
            bool inCd = hasFacingErr && lastFacingTurnAt != 0 && GetElapsedTime(lastFacingTurnAt).TotalMilliseconds < 200;
            if (!isDup && !inCd)
            {
                if (hasFacingErr)
                    lastFacingErrTime = errTime;
                else
                    logger.LogWarning("CombatGoal: No melee damage for 2.0s (hp={Hp}%) - forcing re-face!", curTargetHpPct);
                lastFacingTurnAt = GetTimestamp();
                consecutiveFacingErrors++;
                stopMoving.Stop();

                bool softSafe = !bits.SoftInteract_CombatBlocker() &&
                    (playerReader.SoftInteract_Id == 0 || playerReader.SoftInteract_Id == playerReader.TargetId);
                bool snapped = false;
                if (consecutiveFacingErrors == 1 && softSafe)
                {
                    float beforeDir = playerReader.Direction;
                    input.PressFastInteract();
                    wait.Update();
                    if (playerReader.IsInMeleeRange() && bits.Moving())
                    {
                        stopMoving.Stop();
                    }
                    bool moved = wait.UntilCount(3, () => beforeDir != playerReader.Direction) >= 0;
                    if (moved)
                    {
                        wait.AfterEquals(250, 2, playerReader._Direction);
                        if (playerReader.IsInMeleeRange() && bits.Moving())
                        {
                            stopMoving.Stop();
                        }
                        float diff = Abs(playerReader.Direction - beforeDir);
                        if (diff > PI) diff = 2f * PI - diff;
                        snapped = diff >= 0.12f;
                    }
                }

                if (!snapped)
                {
                    if (playerReader.MinRange() == 0)
                    {
                        input.StartBackward(true);
                        wait.Fixed(180);
                        input.StopBackward(true);
                    }
                    input.PressFixed(input.TurnRightKey, 450, default);
                }

                wait.Update();
                lastDirection = playerReader.Direction;
                if (playerReader.LastUIError == UI_ERROR.ERR_BADATTACKFACING)
                    playerReader.LastUIError = UI_ERROR.NONE;
                return;
            }
        }

        if (classConfig.AutoPetAttack &&
            bits.Pet() &&
            bits.Target_Alive() &&
            (!playerReader.PetTarget() || playerReader.PetTargetGuid != playerReader.TargetGuid) &&
            !input.PetAttack.OnCooldown())
        {
            input.PressPetAttack();
        }

        ReadOnlySpan<KeyAction> span = Keys;
        for (int i = 0; bits.Target_Alive() && i < span.Length; i++)
        {
            KeyAction keyAction = span[i];

            // Never fire Approach (F9 / Interact) when already in melee range of a living target:
            // near quest ground objects (e.g. grape crates), F9 tries to loot/gather mid-combat
            // and gets interrupted endlessly instead of hitting the mob!
            if (keyAction.ConsoleKey == input.Approach.ConsoleKey &&
                keyAction.Name == "Approach" &&
                playerReader.IsInMeleeRange())
            {
                continue;
            }

            if (castingHandler.SpellInQueue() && !keyAction.BaseAction)
            {
                continue;
            }

            // Items / auto-repeat actions (Shoot, Auto Shot, trinkets,
            // on-use items) cannot be queued against an in-progress spell
            // cast — pressing them now triggers ERR_SPELL_FAILED_ANOTHER_IN_PROGRESS.
            // Cast-time spells DO benefit from SQW so they are not gated here.
            if (playerReader.IsCasting() &&
                !keyAction.BaseAction &&
                castTimeReader.IsItem(keyAction))
            {
                continue;
            }

            bool interrupt() => bits.Target_Alive() && keyAction.CanBeInterrupted();

            if (castingHandler.CastIfReady(keyAction, interrupt))
            {
                break;
            }
        }

        if (!bits.Target() || (bits.Target() && bits.Target_Dead()))
        {
            logger.LogInformation("Lost target!");

            if (combatLog.DamageTakenCount() > 0)
            {
                if (bits.Target() && bits.Target_Dead())
                {
                    logger.LogInformation("Clear current dead target!");
                    input.PressClearTarget();
                    wait.Update();
                }

                logger.LogWarning("Search Possible Threats!");
                stopMoving.Stop();

                threatFinder.FindPossibleThreats(Keys);
            }
            else
            {
                input.PressClearTarget();
                wait.Update();
            }
        }
    }

    private Vector3 GetCorpseLocation(float distance)
    {
        return PointEstimator.GetMapPos(playerReader.WorldMapArea, playerReader.WorldPos, playerReader.Direction, distance);
    }
}
