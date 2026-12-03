using Core.Database;
using Core.GOAP;

using Microsoft.Extensions.Logging;

using SharedLib;
using SharedLib.Extensions;
using SharedLib.NpcFinder;

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

using WowheadDB;

namespace Core.Goals;

public sealed partial class LootGoal : GoapGoal, IGoapEventListener
{
    public override float Cost => 4.6f;

    private const int MAX_TIME_TO_REACH_MELEE = 10000;

    private readonly ILogger<LootGoal> logger;
    private readonly ConfigurableInput input;

    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly Wait wait;
    private readonly AreaDB areaDb;
    private readonly StopMoving stopMoving;
    private readonly BagReader bagReader;
    private readonly ClassConfiguration classConfig;
    private readonly NpcNameTargeting npcNameTargeting;
    private readonly CombatLog combatLog;
    private readonly PlayerDirection playerDirection;
    private readonly GoapAgentState state;

    private readonly CancellationToken token;

    private readonly List<CorpseEvent> corpseLocations = [];

    private bool canGather;
    private int targetId;

    // Monotonic loot-open sequence number captured immediately before pressing Interact.
    // A corpse counts as opened ONLY when Lua increments LootOpenSeq on LOOT_READY/LOOT_OPENED
    // (or LootWindowCount > 0), completely immune to delayed copper/bag updates from a prior corpse.
    private int lootSeqBeforeLoot;

    public LootGoal(ILogger<LootGoal> logger,
        ConfigurableInput input, Wait wait,
        PlayerReader playerReader, AreaDB areaDb, BagReader bagReader,
        StopMoving stopMoving, AddonBits bits,
        ClassConfiguration classConfig, NpcNameTargeting npcNameTargeting,
        PlayerDirection playerDirection,
        GoapAgentState state, CombatLog combatLog,
        CancellationTokenSource cts)
        : base(nameof(LootGoal))
    {
        this.logger = logger;
        this.input = input;
        this.wait = wait;
        this.playerReader = playerReader;
        this.bits = bits;
        this.areaDb = areaDb;
        this.stopMoving = stopMoving;
        this.bagReader = bagReader;
        this.combatLog = combatLog;
        this.classConfig = classConfig;
        this.npcNameTargeting = npcNameTargeting;
        this.playerDirection = playerDirection;
        this.state = state;

        this.token = cts.Token;
        AddPrecondition(GoapKey.pulled, false);
        AddPrecondition(GoapKey.dangercombat, false);
        AddPrecondition(GoapKey.shouldloot, true);
        AddEffect(GoapKey.shouldloot, false);
    }

    public override void OnEnter()
    {
        stopMoving.StopForward();

        if (combatLog.DamageTakenCount() == 0 && bits.Target() && !bits.Target_Dead())
        {
            WaitForLosingTarget();
        }

        CheckInventoryFull();

        // Snapshot monotonic loot transaction sequence before pressing Interact.
        lootSeqBeforeLoot = playerReader.LootOpenSeq.Value;

        if (TryLoot())
        {
            HandleSuccessfulLoot();
        }
        else
        {
            HandleFailedLoot();
        }

        CleanUpAfterLooting();

        ClearTargetIfNeeded();
    }

    private void WaitForLosingTarget()
    {
        float elapsedMs = wait.Until(playerReader.DoubleNetworkLatency, bits.NoTarget);

        LogLostTarget(logger, elapsedMs);
    }

    private void CheckInventoryFull()
    {
        if (!bagReader.BagsFull())
            return;

        logger.LogWarning("Inventory is full");
    }

    private bool TryLoot()
    {
        bool keyboardSuccessful = LootKeyboard();
        if (!keyboardSuccessful)
        {
            LogKeyboardLootFailed(logger, bits.Target());
        }
        else
        {
            return true;
        }

        return !input.KeyboardOnly && LootMouse();
    }

    private void HandleSuccessfulLoot()
    {
        int maxTimeLootWindowOpenMs =
            Math.Max(playerReader.DoubleNetworkLatency, Loot.LOOTFRAME_OPEN_TIME_MS);

        float windowOpenElapsedMs = wait.Until(maxTimeLootWindowOpenMs,
            LootWindowOpen,
            TryPressSafeApproachOnCooldown);

        int availableItems = playerReader.LootWindowCount.Value;
        if (playerReader.TargetGuid > 0)
        {
            state.RecentlyLooted.Add(playerReader.TargetGuid);
            state.SoftLootAttempted.Add(playerReader.TargetGuid);
        }
        if (bits.SoftInteract() && bits.SoftInteract_Dead() && playerReader.SoftInteract_Guid > 0)
        {
            state.RecentlyLooted.Add(playerReader.SoftInteract_Guid);
            state.SoftLootAttempted.Add(playerReader.SoftInteract_Guid);
        }

        int maxTimeLootWindowClosedMs =
            Math.Max(playerReader.LootWindowCount.Value, 1) *
            (playerReader.DoubleNetworkLatency + Loot.LOOT_PER_ITEM_TIME_MS);

        float windowClosedElapsedMs = wait.Until(maxTimeLootWindowClosedMs, LootWindowClosed);

        bool success = windowOpenElapsedMs >= 0 && windowClosedElapsedMs >= 0;
        if (success)
        {
            LogLootSuccess(logger, availableItems, windowOpenElapsedMs, windowClosedElapsedMs);
        }
        else
        {
            SendGoapEvent(ScreenCaptureEvent.Default);
            LogLootFailed(logger, windowOpenElapsedMs, windowClosedElapsedMs);
        }

        if (success)
        {
            GatherCorpseIfNeeded();
        }

        if (bits.LootFrameShown())
        {
            input.PressESC();
            wait.Update();
        }
    }

    private void GatherCorpseIfNeeded()
    {
        if (!canGather)
            return;

        state.GatherableCorpseCount++;

        CorpseEvent? ce = GetClosestCorpse();
        if (ce == null)
            return;

        SendGoapEvent(new SkinCorpseEvent(ce.MapLoc, ce.Radius, targetId));
    }

    private void HandleFailedLoot()
    {
        SendGoapEvent(ScreenCaptureEvent.Default);
        Log("Loot Failed, target not found!");
    }

    private void CleanUpAfterLooting()
    {
        if (bits.SoftInteract() && bits.SoftInteract_Dead() && playerReader.SoftInteract_Guid > 0)
        {
            state.SoftLootAttempted.Add(playerReader.SoftInteract_Guid);
        }

        SendGoapEvent(new RemoveClosestPoi(CorpseEvent.NAME));
        state.LootableCorpseCount = Math.Max(0, state.LootableCorpseCount - 1);

        if (corpseLocations.Count > 0)
        {
            corpseLocations.Remove(GetClosestCorpse()!);
        }
    }

    private void ClearTargetIfNeeded()
    {
        if (canGather || !bits.Target())
        {
            return;
        }

        if (bits.Target() && bits.Target_Dead())
        {
            input.PressClearTarget();
            wait.Until(220, bits.NoTarget);
        }

        if (bits.Target())
        {
            SendGoapEvent(ScreenCaptureEvent.Default);
            LogWarning("Unable to clear target! Check Bindpad settings!");
        }
    }

    public void OnGoapEvent(GoapEventArgs e)
    {
        if (e is CorpseEvent corpseEvent)
        {
            corpseLocations.Add(corpseEvent);
        }
    }

    private bool FoundByCursor()
    {
        npcNameTargeting.ChangeNpcType(NpcNames.Corpse);

        wait.Fixed(playerReader.NetworkLatency);
        npcNameTargeting.WaitForUpdate();

        ReadOnlySpan<CursorType> types = [CursorType.Loot, CursorType.Vendor];
        if (!npcNameTargeting.FindBy(types, token))
        {
            return false;
        }

        Log("Nearest Corpse clicked...");
        float elapsedMs = wait.Until(playerReader.DoubleNetworkLatency, bits.Target);
        LogFoundNpcNameCount(logger, npcNameTargeting.NpcCount, elapsedMs);

        npcNameTargeting.ChangeNpcType(NpcNames.None);

        CheckForCanGather();

        return (bits.Target() && playerReader.MinRangeZero()) || MoveToTargetAndReached();
    }

    private CorpseEvent? GetClosestCorpse()
    {
        CorpseEvent? closest = null;

        float minDistance = float.MaxValue;
        Vector3 playerWorldLoc = playerReader.WorldPos;

        foreach (CorpseEvent corpse in corpseLocations)
        {
            Vector3 worldPos = WorldMapAreaDB.ToWorld_FlipXY(corpse.MapLoc, playerReader.WorldMapArea);

            float distance = playerWorldLoc.WorldDistanceXYTo(worldPos);
            if (distance < minDistance)
            {
                minDistance = distance;
                closest = corpse;
            }
        }

        return closest;
    }

    private void CheckForCanGather()
    {
        if (!classConfig.GatherCorpse ||
            areaDb.CurrentArea == null)
            return;

        targetId = playerReader.TargetId;
        Area area = areaDb.CurrentArea;

        canGather = GatherAvailable(classConfig, areaDb, area, targetId);

        LogShouldGather(logger, targetId, canGather);
    }

    private static bool GatherAvailable(ClassConfiguration config, AreaDB areaDB, Area area, int npcId) =>
        (config.Skin && areaDB.TryGetCreature(npcId, out Creature c) && c.SkinLoot != 0) ||
        (config.Herb && area.gatherable.AsSpan().BinarySearch(npcId) >= 0) ||
        (config.Mine && area.minable.AsSpan().BinarySearch(npcId) >= 0) ||
        (config.Salvage && area.salvegable.AsSpan().BinarySearch(npcId) >= 0);

    /// <summary>
    /// Deterministic loot-transaction check: true ONLY when Lua's monotonic
    /// <see cref="PlayerReader.LootOpenSeq"/> incremented on <c>LOOT_READY</c>/<c>LOOT_OPENED</c>
    /// after we entered <see cref="OnEnter"/>, or when loot slots are actively visible.
    /// Completely immune to delayed copper/bag updates or leftover CLOSED pulses from a prior corpse.
    /// </summary>
    private bool LootWindowOpen()
    {
        return playerReader.LootOpenSeq.Value != lootSeqBeforeLoot ||
            playerReader.LootWindowCount.Value > 0;
    }

    private bool LootWindowClosed() => !bits.LootFrameShown();

    private bool LootMouse()
    {
        stopMoving.Stop();
        wait.Update();

        if (FoundByCursor())
        {
            return true;
        }
        else if (corpseLocations.Count > 0)
        {
            Vector3 playerMap = playerReader.MapPos;
            CorpseEvent e = GetClosestCorpse()!;
            float heading = DirectionCalculator.CalculateMapHeading(playerMap, e.MapLoc);
            playerDirection.SetDirection(heading);
            wait.Fixed(playerReader.DoubleNetworkLatency);
            wait.Update();

            logger.LogInformation("Look at possible closest corpse and try once again...");

            if (FoundByCursor())
            {
                return true;
            }
        }

        return LootKeyboard();
    }

    private bool LootKeyboard()
    {
        // Community SoftInteract + Interact Key (F9) fast path:
        // Clear any living target OR already-looted dead target first so INTERACTTARGET (F9)
        // picks up the next unlooted soft-target corpse rather than re-interacting with an empty corpse!
        if (bits.Target() && (!bits.Target_Dead() || state.RecentlyLooted.Contains(playerReader.TargetGuid)))
        {
            input.PressClearTarget();
            wait.Until(200, bits.NoTarget);
        }

        int rttWaitMs = Math.Max(220, playerReader.NetworkLatency + 120);
        input.PressInteract();
        if (wait.Until(rttWaitMs, LootWindowOpen) >= 0)
        {
            return true;
        }

        // Second immediate Interact press in case the corpse death animation finished a moment after kill credit.
        input.PressInteract();
        if (wait.Until(rttWaitMs, LootWindowOpen) >= 0)
        {
            return true;
        }

        // If corpse wasn't in front on first two presses, face CorpseEvent once and press Interact again.
        CorpseEvent? e = GetClosestCorpse();
        if (e != null)
        {
            float targetDirection = DirectionCalculator.CalculateMapHeading(playerReader.MapPos, e.MapLoc);
            playerDirection.SetDirection(targetDirection);
            wait.Fixed(playerReader.NetworkLatency);
            wait.Update();

            input.PressInteract();
            if (wait.Until(rttWaitMs, LootWindowOpen) >= 0)
            {
                return true;
            }
        }

        // Multi-kill SoftInteract sweep: in KeyboardOnly mode, PressLastTarget only recalls the final corpse.
        // Sweep up to 5 crisp ~65deg steps to pick up remaining unlooted corpses at our feet via SoftInteract + F9.
        if (bits.SoftInteract_Enabled() && !bits.Combat() && combatLog.DamageTakenCount() == 0)
        {
            for (int sweep = 0; sweep < 5; sweep++)
            {
                if (bits.Combat() || combatLog.DamageTakenCount() > 0)
                    break;

                if (EligibleCorpseSoftTargetExists() &&
                    !state.RecentlyLooted.Contains(playerReader.SoftInteract_Guid))
                {
                    input.PressInteract();
                    if (wait.Until(rttWaitMs, LootWindowOpen) >= 0)
                    {
                        return true;
                    }
                    if (bits.Moving())
                    {
                        wait.Until(1100, () => LootWindowOpen() || bits.Combat() || !bits.Moving());
                        if (LootWindowOpen())
                        {
                            return true;
                        }
                        input.PressInteract();
                        if (wait.Until(rttWaitMs, LootWindowOpen) >= 0)
                        {
                            return true;
                        }
                    }
                }

                input.PressFixed(input.TurnRightKey, 360, token);
                wait.Fixed(80);
                wait.Update();
            }
        }

        if (!bits.Target())
        {
            input.PressLastTargetAndWait(wait, bits.Target);
            if (bits.Target() && state.RecentlyLooted.Contains(playerReader.TargetGuid))
            {
                input.PressClearTarget();
                wait.Update();
            }
        }

        if (bits.Target() && bits.Target_Dead())
        {
            CheckForCanGather();
            if (playerReader.MinRangeZero() || playerReader.IsInMeleeRange())
            {
                if (!LootWindowOpen())
                {
                    input.PressInteract();
                    wait.Until(rttWaitMs, LootWindowOpen);
                }
                return true;
            }
            return MoveToTargetAndReached();
        }

        if (bits.Target() && !bits.Target_Dead())
        {
            input.PressClearTarget();
            wait.Update();
        }

        return LootWindowOpen();
    }

    private bool EligibleCorpseSoftTargetExists() =>
        bits.SoftInteract() &&
        bits.SoftInteract_Hostile() &&
        bits.SoftInteract_Dead() &&
        !bits.SoftInteract_Tagged() &&
        playerReader.SoftInteract_Type == GuidType.Creature;

    private bool MoveToTargetAndReached()
    {
        if (!bits.Moving())
        {
            logger.LogInformation("Moving to corpse...");
            wait.While(input.Approach.OnCooldown);

            TryPressSafeApproachOnCooldownIfNeeded();
            float movementStartedMs = wait.Until(input.Approach.PressDuration, bits.Moving);
            logger.LogWarning("Movement Detected ? {elapsedMs}ms", movementStartedMs);
        }

        float elapsedMs = wait.Until(MAX_TIME_TO_REACH_MELEE,
            NotMovingOrLootAvailable, TryPressSafeApproachOnCooldownIfNeeded);

        if (logger.IsEnabled(LogLevel.Information))
        {
            bool target = bits.Target();
            bool moving = bits.Moving();
            bool minRangeZero = playerReader.MinRangeZero();
            LogReachedCorpse(logger, target, moving, minRangeZero, elapsedMs);
        }

        if (LootWindowOpen())
        {
            return true;
        }
        bool inRange = bits.Target() && (playerReader.MinRangeZero() || playerReader.IsInMeleeRange());
        if (inRange)
        {
            input.PressInteract();
            wait.Update();
        }
        return inRange;
    }

    private bool NotMovingOrLootAvailable() => !bits.Target() || bits.NotMoving() || playerReader.LootWindowCount.Value > 0;

    private void TryPressSafeApproachOnCooldownIfNeeded()
    {
        if (bits.Target() && (!bits.SoftInteract() || EligibleCorpseSoftTargetExists()))
        {
            if (!bits.Moving() && !playerReader.IsInMeleeRange())
            {
                if (input.PressedApproachOnCooldown())
                {
                    wait.Update();
                }
            }
        }
    }

    private void TryPressSafeApproachOnCooldown()
    {
        if (bits.Target() && input.PressedApproachOnCooldown())
        {
            wait.Update();
        }
    }


    private bool LootReset()
    {
        return (LootStatus)playerReader.LootEvent.Value == LootStatus.CORPSE;
    }

    #region Logging

    private void Log(string text)
    {
        logger.LogInformation(text);
    }

    private void LogWarning(string text)
    {
        logger.LogWarning(text);
    }

    [LoggerMessage(
        EventId = 0130,
        Level = LogLevel.Information,
        Message = "Loot Successful items: {count} - open: {openElapsedMs}ms - close: {closedElapsedMs}ms")]
    static partial void LogLootSuccess(ILogger logger, int count, float openElapsedMs, float closedElapsedMs);

    [LoggerMessage(
        EventId = 0131,
        Level = LogLevel.Information,
        Message = "Loot Failed open: {openElapsedMs}ms - close: {closedElapsedMs}ms")]
    static partial void LogLootFailed(ILogger logger, float openElapsedMs, float closedElapsedMs);

    [LoggerMessage(
        EventId = 0132,
        Level = LogLevel.Information,
        Message = "Found NpcName Count: {npcCount} {elapsedMs}ms")]
    static partial void LogFoundNpcNameCount(ILogger logger, int npcCount, float elapsedMs);

    [LoggerMessage(
        EventId = 0133,
        Level = LogLevel.Information,
        Message = "Has target ? {hasTarget} | moving ? {moving} | meleeRange ? {meleeRange} | Reached corpse ? {elapsedMs}ms")]
    static partial void LogReachedCorpse(ILogger logger, bool hasTarget, bool moving, bool meleeRange, float elapsedMs);

    [LoggerMessage(
        EventId = 0134,
        Level = LogLevel.Information,
        Message = "Should gather {targetId} ? {shouldGather}")]
    static partial void LogShouldGather(ILogger logger, int targetId, bool shouldGather);

    [LoggerMessage(
        EventId = 0135,
        Level = LogLevel.Information,
        Message = "Lost target {elapsedMs}ms")]
    static partial void LogLostTarget(ILogger logger, float elapsedMs);

    [LoggerMessage(
        EventId = 0136,
        Level = LogLevel.Error,
        Message = "Keyboard loot failed! Has target ? {hasTarget}")]
    static partial void LogKeyboardLootFailed(ILogger logger, bool hasTarget);

    [LoggerMessage(
        EventId = 0147,
        Level = LogLevel.Warning,
        Message = "OnEnter window still open! Available Loot: {count} {elapsedMs}ms")]
    static partial void LogWarnWindowStillOpen(ILogger logger, int count, float elapsedMs);

    #endregion
}
