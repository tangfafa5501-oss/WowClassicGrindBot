using Core.Goals;
using Core.Session;

using Game;

using Microsoft.Extensions.Logging;

using SharedLib;
using SharedLib.Extensions;

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Numerics;
using System.Threading;

using static System.Diagnostics.Stopwatch;

namespace Core.GOAP;

public sealed partial class GoapAgent : IDisposable
{
    // The empty-plan state can flap at addon tick rate. The bare warning still
    // logs every transition; the full report is rate limited so an oscillating
    // state cannot flood the file users attach to issues.
    private const double NO_PLAN_REPORT_INTERVAL_MS = 1000;

    private readonly ILogger logger;
    private readonly ILogger globalLogger;

    private readonly ClassConfiguration classConfig;
    private readonly AddonReader addonReader;
    private readonly PlayerReader playerReader;
    private readonly AddonBits bits;
    private readonly IWowScreen screen;
    private readonly RouteInfo routeInfo;
    private readonly ConfigurableInput input;
    private readonly IMountHandler mountHandler;
    private readonly CombatLog combatLog;
    private readonly CorpseTracker corpseTracker;

    private readonly IGrindSessionHandler sessionHandler;
    private readonly StopMoving stopMoving;
    private readonly VisualPerceptionState? vision;
    private readonly BagReader? bagReader;
    private readonly GoapGoal[] travelOnlyGoals;
    private readonly GoapGoal[] travelDefenseGoals;
    private bool lastTravelMode;
    private bool lastTravelDefending;

    private readonly Thread goapThread;
    private readonly CancellationTokenSource<GoapAgent> cts;
    private readonly ManualResetEventSlim sessionPauseEvent;

    private readonly IScreenCapture screenCapture;
    // Resolved only so the container constructs them - both subscribe in their
    // own ctor and nothing else asks for them.
    private readonly IBagChangeTracker bagChangeTracker;
    private readonly IMoneyChangeTracker moneyChangeTracker;
    // Not behind the LogBagChanges toggle the other two share - a level-up is one line
    // every few hours, not the per-item chatter that toggle exists to silence.
    private readonly LevelChangeTracker levelChangeTracker;

    private long lastNoPlanReport;

    private volatile bool active;

    private void ForceReleaseMovementKeys()
    {
        stopMoving.Stop();
        input.SetKeyState(input.ForwardKey, false, true);
        input.SetKeyState(input.BackwardKey, false, true);
        input.SetKeyState(input.TurnLeftKey, false, true);
        input.SetKeyState(input.TurnRightKey, false, true);
        if (input.StrafeLeft.ConsoleKey != default)
            input.SetKeyState(input.StrafeLeft.ConsoleKey, false, true);
        if (input.StrafeRight.ConsoleKey != default)
            input.SetKeyState(input.StrafeRight.ConsoleKey, false, true);
        input.Reset();
    }

    public bool Active
    {
        get => active;
        set
        {
            active = value;
            if (!active)
            {
                sessionPauseEvent.Reset();

                foreach (IGoapEventListener goal in AvailableGoals.OfType<IGoapEventListener>())
                {
                    goal.OnGoapEvent(new AbortEvent());
                }

                // Stop first: StopMoving decides which key to release from the
                // input's own record of what is held, and ForceReleaseMovementKeys
                // unconditionally sends KEYUP even when bits.Moving() was false (wedged).
                ForceReleaseMovementKeys();

                if (classConfig.Mode is Mode.AttendedGrind or Mode.Grind)
                {
                    sessionHandler.Stop("Stopped", false);
                }

                screen.Enabled = false;
            }
            else
            {
                addonReader.SessionReset();
                SessionStat.Reset();
                State.SoftLootAttempted.Clear();

                if (CurrentGoal is IGoapEventListener listener)
                {
                    listener.OnGoapEvent(new ResumeEvent());
                }

                sessionPauseEvent.Set();

                if (classConfig.Mode is Mode.AttendedGrind or Mode.Grind)
                {
                    SessionStat.Start();
                    sessionHandler.Start(classConfig.OverridePathFilename ?? classConfig.PathFilename);
                }
            }
        }
    }

    public BitVector32 WorldState { get; private set; }

    public SessionStat SessionStat { get; }

    public GoapAgentState State { get; }
    public GoapGoal[] AvailableGoals { get; }

    public Stack<GoapGoal> Plan { get; private set; }
    public GoapGoal? CurrentGoal { get; private set; }

    public GoapAgent(
        ILogger<GoapAgent> logger,
        ILogger globalLogger,
        CancellationTokenSource<GoapAgent> cts,
        RouteInfo routeInfo,
        IScreenCapture screenCapture,
        ClassConfiguration classConfiguration,
        IWowScreen screen,
        GoapAgentState state,
        AddonReader addonReader,
        PlayerReader playerReader,
        AddonBits bits,
        ConfigurableInput input,
        IMountHandler mountHandler,
        CombatLog combatLog,
        CorpseTracker corpseTracker,
        IBagChangeTracker bagChangeTracker,
        IMoneyChangeTracker moneyChangeTracker,
        LevelChangeTracker levelChangeTracker,
        SessionStat sessionStat,
        StopMoving stopMoving,
        IGrindSessionHandler sessionHandler,
        IEnumerable<GoapGoal> availableGoals,
        VisualPerceptionState? vision = null,
        BagReader? bagReader = null
        )
    {
        this.bagReader = bagReader;
        this.routeInfo = routeInfo;

        this.cts = cts;

        this.logger = logger;
        this.globalLogger = globalLogger;

        this.screenCapture = screenCapture;
        this.classConfig = classConfiguration;

        this.screen = screen;
        this.State = state;
        this.addonReader = addonReader;
        this.playerReader = playerReader;
        this.bits = bits;

        this.input = input;
        this.mountHandler = mountHandler;

        this.combatLog = combatLog;
        this.corpseTracker = corpseTracker;
        this.bagChangeTracker = bagChangeTracker;
        this.moneyChangeTracker = moneyChangeTracker;
        this.levelChangeTracker = levelChangeTracker;

        SessionStat = sessionStat;

        this.stopMoving = stopMoving;

        this.sessionHandler = sessionHandler;

        this.AvailableGoals = availableGoals.OrderBy(a => a.Cost).ToArray();
        this.vision = vision;
        this.travelOnlyGoals = this.AvailableGoals
            .Where(g => g is GoToPointGoal or WalkToCorpseGoal or WaitGoal)
            .ToArray();
        this.travelDefenseGoals = this.AvailableGoals
            .Where(g => g is WalkToCorpseGoal or WaitGoal or BlacklistTargetGoal
                or FleeGoal or FindThreatGoal or CombatGoal or ApproachTargetGoal
                or PullTargetGoal or AdhocGoal or AutoGatherGoal
                or ConsumeCorpseGoal or LootGoal or SkinningGoal or CorpseConsumedGoal)
            .ToArray();

        combatLog.KillCredit += OnKillCredit;
        combatLog.PlayerDeath += PlayerDied;

        addonReader.SessionReset();
        sessionStat.Reset();

        this.Plan = new();

        foreach (GoapGoal a in AvailableGoals)
        {
            a.GoapEvent += HandleGoapEvent;

            foreach (IGoapEventListener b in AvailableGoals.OfType<IGoapEventListener>())
            {
                if (b != a)
                    a.GoapEvent += b.OnGoapEvent;
            }
        }

        sessionPauseEvent = new(false);
        goapThread = new(GoapThread);
        goapThread.Start();
    }

    public void Dispose()
    {
        cts.Cancel();
        sessionPauseEvent.Set();

        foreach (GoapGoal a in AvailableGoals)
        {
            a.GoapEvent -= HandleGoapEvent;

            foreach (IGoapEventListener b in AvailableGoals.OfType<IGoapEventListener>())
            {
                if (b != a)
                    a.GoapEvent -= b.OnGoapEvent;
            }
        }

        combatLog.KillCredit -= OnKillCredit;
        combatLog.PlayerDeath -= PlayerDied;
    }

    private void GoapThread()
    {
        bool wasEmpty = false;

        sessionPauseEvent.Wait();

        WaitHandle[] waitHandles = [
            addonReader.DataReady.WaitHandle,
            cts.Token.WaitHandle
        ];

        while (!cts.IsCancellationRequested)
        {
            GoapGoal? newGoal = NextGoal();
            if (newGoal != null)
            {
                if (newGoal != CurrentGoal)
                {
                    wasEmpty = false;
                    CurrentGoal?.OnExit();
                    CurrentGoal = newGoal;

                    LogNewGoal(logger, newGoal.Name);
                    CurrentGoal.OnEnter();
                }

                newGoal.Update();
            }
            else if (!wasEmpty)
            {
                LogNewEmptyGoal(logger);
                ReportNoPlan();
                CurrentGoal?.OnExit();
                CurrentGoal = null;
                wasEmpty = true;
            }

            Thread.Sleep(2);

            try
            {
                if (!active)
                {
                    // Guaranteed same-thread cleanup after any in-flight goal/StuckDetector tick
                    // finishes while Active was flipped false from an HTTP/UI thread.
                    ForceReleaseMovementKeys();
                }
                WaitHandle.WaitAny(waitHandles);
                sessionPauseEvent.Wait(cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Thread stopped!");
    }

    private GoapGoal? NextGoal()
    {
        UpdateWorldState();

        bool travelMode = vision?.TravelMode == true;
        if (vision != null && (!bits.Target() || bits.Target_Dead() || !bits.Target_Hostile()))
        {
            vision.ClearPathBlocker();
        }
        bool hasPathBlocker = travelMode &&
            bits.Target() && !bits.Target_Dead() && bits.Target_Hostile() &&
            (vision?.HasActivePathBlocker(playerReader.TargetGuid) ?? false);
        bool needTravelHeal = travelMode &&
            !bits.Combat() &&
            playerReader.NearbyHostileCount() > 0 &&
            playerReader.HealthPercent() < 60 &&
            AvailableGoals.Any(g => g is AdhocGoal && g.CanRun());
        bool travelDefending = travelMode &&
            !bits.Mounted() &&
            (bits.Combat() || hasPathBlocker || needTravelHeal ||
             State.LootableCorpseCount > 0 || State.LastCombatKillCount > 0 || State.ShouldConsumeCorpse || State.Gathering);
        if (travelMode != lastTravelMode || travelDefending != lastTravelDefending)
        {
            Plan.Clear();
            lastTravelMode = travelMode;
            lastTravelDefending = travelDefending;
        }

        if (travelDefending && bits.Combat() && bits.Target() && !bits.Target_Hostile())
        {
            input.PressClearTarget();
        }

        if (Plan.Count == 0)
        {
            GoapGoal[] pool = !travelMode
                ? AvailableGoals
                : (travelDefending ? travelDefenseGoals : travelOnlyGoals);
            Plan = GoapPlanner.Plan(pool, WorldState, GoapPlanner.EmptyGoalState);
            if (Plan.Count == 0 && travelDefending)
            {
                Plan = GoapPlanner.Plan(travelOnlyGoals, WorldState, GoapPlanner.EmptyGoalState);
            }
        }

        return Plan.Count > 0 ? Plan.Pop() : null;
    }

    /// <summary>
    /// Dumps why nothing was runnable. Reuses <see cref="GoapPlanner.LastUsable"/>
    /// rather than calling <see cref="GoapGoal.CanRun"/> again - Blacklist keeps
    /// dedup state inside its check.
    /// </summary>
    private void ReportNoPlan()
    {
        if (!logger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        if (GetElapsedTime(lastNoPlanReport).TotalMilliseconds < NO_PLAN_REPORT_INTERVAL_MS)
        {
            return;
        }

        lastNoPlanReport = GetTimestamp();

        LogNoPlanReport(logger,
            NoPlanReport.Build(AvailableGoals, GoapPlanner.LastUsable,
                WorldState, playerReader, bits, combatLog, State));
    }

    private void UpdateWorldState()
    {
        AddonBits b = bits;

        bool dmgTaken = combatLog.DamageTakenCount() > 0;
        bool dmgDone = combatLog.DamageDoneCount() > 0;
        bool hasTarget = b.Target();

        // Not b.Combat(): a pet opener leaves the player unflagged until the mob
        // walks over and swings, so every combat gated goal would sit out the first
        // seconds of a pull the pet already won. See CombatLog.PetEngaged.
        bool playerCombat = combatLog.PlayerOrPetCombat();

        // WoW 12.0 / Forever CLEU-restricted fallback: when out of combat, alive, and bags not full,
        // if WoW's native SoftTargetInteract sees an unlooted non-tagged dead hostile creature at our feet,
        // trigger a single bounded loot attempt per GUID even if combat log missed kill credit.
        if (!playerCombat &&
            !b.Dead() &&
            classConfig.Loot &&
            (bagReader == null || !bagReader.BagsFull()) &&
            State.LootableCorpseCount == 0 &&
            State.LastCombatKillCount == 0 &&
            b.SoftInteract() &&
            b.SoftInteract_Hostile() &&
            b.SoftInteract_Dead() &&
            !b.SoftInteract_Tagged() &&
            playerReader.SoftInteract_Type == GuidType.Creature &&
            playerReader.SoftInteract_Guid > 0 &&
            !State.RecentlyLooted.Contains(playerReader.SoftInteract_Guid) &&
            !State.SoftLootAttempted.Contains(playerReader.SoftInteract_Guid))
        {
            if (State.SoftLootAttempted.Count > 200)
                State.SoftLootAttempted.Clear();
            State.SoftLootAttempted.Add(playerReader.SoftInteract_Guid);
            State.LootableCorpseCount++;
        }

        int data =
            (B(hasTarget) << (int)GoapKey.hastarget) |
            (B(playerCombat && dmgTaken) << (int)GoapKey.dangercombat) |
            (B(dmgTaken) << (int)GoapKey.damagetaken) |
            (B(dmgDone) << (int)GoapKey.damagedone) |
            (B(dmgTaken || dmgDone) << (int)GoapKey.damagetakenordone) |
            (B(hasTarget && !b.Target_Dead()) << (int)GoapKey.targetisalive) |

            (B(((hasTarget &&
            playerReader.TargetHealthPercent() < 30) ||
            playerReader.TargetTarget is UnitsTarget.Me or
                UnitsTarget.Pet or UnitsTarget.PartyOrPet) &&
                !combatLog.ToPull.Contains(playerReader.TargetGuid)) << (int)GoapKey.targettargetsus) |

            (B(playerCombat) << (int)GoapKey.incombat) |
            (B(playerReader.PetTarget() && !b.PetTarget_Dead()) << (int)GoapKey.pethastarget) |
            (B(mountHandler.IsMounted()) << (int)GoapKey.ismounted) |
            (B(playerReader.WithInPullRange()) << (int)GoapKey.withinpullrange) |
            (B(playerReader.WithInCombatRange()) << (int)GoapKey.incombatrange) |
            (B(playerCombat && bits.Target_Combat() && combatLog.ToPullCount() > 0) << (int)GoapKey.pulled) |
            (B(b.Dead()) << (int)GoapKey.isdead) |
            (B(State.LootableCorpseCount > 0) << (int)GoapKey.shouldloot) |
            (B(State.GatherableCorpseCount > 0) << (int)GoapKey.shouldgather) |
            (B(State.LastCombatKillCount > 0) << (int)GoapKey.producedcorpse) |
            (B(State.ShouldConsumeCorpse) << (int)GoapKey.consumecorpse) |
            (B(b.Swimming()) << (int)GoapKey.isswimming) |
            (B(b.Items_Broken()) << (int)GoapKey.itemsbroken) |
            (B(State.Gathering) << (int)GoapKey.gathering) |
            (B(b.Target_Hostile() || (bits.Target() && combatLog.ToPull.Contains(playerReader.TargetGuid))) << (int)GoapKey.targethostile) |
            (B(b.Focus()) << (int)GoapKey.hasfocus) |
            (B(b.FocusTarget()) << (int)GoapKey.focushastarget) |
            (B(State.ConsumableCorpseCount > 0) << (int)GoapKey.consumablecorpsenearby)
            ;

        WorldState = new(data);

        static int B(bool b) => b ? 1 : 0;
    }

    private void HandleGoapEvent(GoapEventArgs e)
    {
        if (e is GoapStateEvent g)
        {
            switch (g.Key)
            {
                case GoapKey.consumecorpse:
                    State.ShouldConsumeCorpse = g.Value;
                    break;
                case GoapKey.gathering:
                    State.Gathering = g.Value;
                    break;
            }
        }
        else if (e is CorpseEvent c)
        {
            routeInfo.PoiList.Add(new RouteInfoPoi(c.MapLoc, CorpseEvent.NAME, CorpseEvent.COLOR, c.Radius));
            corpseTracker.AddCorpse(c.PackedGuid, c.MapLoc);
        }
        else if (e is SkinCorpseEvent s)
        {
            routeInfo.PoiList.Add(new RouteInfoPoi(s.MapLoc, SkinCorpseEvent.NAME, SkinCorpseEvent.COLOR, s.Radius));
        }
        else if (e is RemoveClosestPoi r)
        {
            RemoveClosestPoiByType(r.Name);
        }
        else if (e is ScreenCaptureEvent)
        {
            screenCapture.Request();
        }
    }

    private void OnKillCredit()
    {
        if (!Active)
        {
            LogInactiveKillDetected(logger);
            return;
        }

        SessionStat.Kills++;

        State.LastCombatKillCount++;
        State.ConsumableCorpseCount++;

        BroadcastGoapEvent(GoapKey.producedcorpse, true);

        if (logger.IsEnabled(LogLevel.Information))
        {
            int damageTakenCount = combatLog.DamageTakenCount();
            LogActiveKillDetected(logger, SessionStat.Kills, State.LastCombatKillCount, damageTakenCount);
        }
    }

    public void PlayerDied()
    {
        SessionStat.Deaths++;
    }

    private void BroadcastGoapEvent(GoapKey goapKey, bool value)
    {
        foreach (IGoapEventListener goal in AvailableGoals.OfType<IGoapEventListener>())
        {
            goal.OnGoapEvent(new GoapStateEvent(goapKey, value));
        }
    }

    private void RemoveClosestPoiByType(string type)
    {
        if (routeInfo.PoiList.Count == 0)
            return;

        int index = -1;
        float minDistance = float.MaxValue;
        Vector3 playerMap = playerReader.MapPos;
        for (int i = 0; i < routeInfo.PoiList.Count; i++)
        {
            RouteInfoPoi poi = routeInfo.PoiList[i];
            if (poi.Name != type)
                continue;

            float mapMin = playerMap.MapDistanceXYTo(poi.MapLoc);
            if (mapMin < minDistance)
            {
                minDistance = mapMin;
                index = i;
            }
        }

        if (index > -1)
        {
            routeInfo.PoiList.RemoveAt(index);
        }
    }

    public bool HasState(GoapKey key) => WorldState[1 << (int)key];

    public void NodeFound()
    {
        State.Gathering = true;
        BroadcastGoapEvent(GoapKey.gathering, true);
    }

    #region Logging

    [LoggerMessage(
        EventId = 0050,
        Level = LogLevel.Information,
        Message = "Kill credit detected! Session Total: {sessionTotal} | Last Combat: {lastCombatCount} | Currently fighting: {currentCombatRemain}")]
    static partial void LogActiveKillDetected(ILogger logger, int sessionTotal, int lastCombatCount, int currentCombatRemain);

    [LoggerMessage(
        EventId = 0051,
        Level = LogLevel.Information,
        Message = "Inactive, kill credit detected!")]
    static partial void LogInactiveKillDetected(ILogger logger);

    [LoggerMessage(
        EventId = 0052,
        Level = LogLevel.Information,
        Message = "New Plan= {name}")]
    static partial void LogNewGoal(ILogger logger, string name);

    [LoggerMessage(
        EventId = 0053,
        Level = LogLevel.Warning,
        Message = "New Plan= NO PLAN")]
    static partial void LogNewEmptyGoal(ILogger logger);

    [LoggerMessage(
        EventId = 0054,
        Level = LogLevel.Warning,
        Message = "{report}")]
    static partial void LogNoPlanReport(ILogger logger, string report);

    #endregion
}