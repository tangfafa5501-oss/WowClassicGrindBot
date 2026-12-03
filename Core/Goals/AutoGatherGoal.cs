using Core.Addon;
using Core.GoalsComponent;
using Core.GOAP;

using Game;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using SharedLib;
using SharedLib.Extensions;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace Core.Goals;

public sealed class AutoGatherGoal : GoapGoal, IGoapEventListener, IRouteProvider, IDisposable
{
    public const string KeyActionName = "AutoGathering";

    private const float INTERACTION_RANGE_YARDS = 2f;
    private const long NODE_SUCCESS_COOLDOWN_MS = 4000;
    private const long NODE_FAIL_COOLDOWN_MS = 30_000;

    private static readonly int[] MiningPickIds =
    [
        2901, 40772, 40893, 20723, 1959, 9465, 1819, 40892, 778, 1893, 756
    ];

    public override float Cost => HasSoftInteractGatherNode() ? 6.5f : key.Cost;
    public DateTime LastActive => navigation.LastActive;

    private readonly ILogger<AutoGatherGoal> logger;
    private readonly ConfigurableInput input;
    private readonly Navigation navigation;
    private readonly KeyAction key;
    private readonly ClassConfiguration classConfig;
    private readonly PlayerReader playerReader;
    private readonly SpellBookReader spellBookReader;
    private readonly BagReader bagReader;
    private readonly EquipmentReader equipmentReader;
    private readonly Wait wait;
    private readonly AddonBits bits;
    private readonly FoundNodeListener foundNodeListener;
    private readonly StopMoving stopMoving;
    private readonly CursorScan cursorScan;
    private readonly IMouseInput mouseInput;
    private readonly PlayerDirection playerDirection;
    private readonly CancellationToken token;

    private readonly Dictionary<int, long> nodeCooldownUntilMs = new();
    private bool loggedMissingMiningSkill;
    private bool loggedMissingMiningPick;

    public AutoGatherGoal(
        ILogger<AutoGatherGoal> logger,
        ConfigurableInput input,
        Navigation navigation,
        ClassConfiguration classConfig,
        PlayerReader playerReader,
        SpellBookReader spellBookReader,
        BagReader bagReader,
        EquipmentReader equipmentReader,
        Wait wait,
        AddonBits bits,
        FoundNodeListener foundNodeListener,
        StopMoving stopMoving,
        CursorScan cursorScan,
        IMouseInput mouseInput,
        PlayerDirection playerDirection,
        CancellationTokenSource cts,
        [FromKeyedServices(KeyActionName)] KeyAction keyAction
        ) : base(nameof(AutoGatherGoal))
    {
        this.logger = logger;
        this.input = input;
        this.wait = wait;
        this.classConfig = classConfig;
        this.playerReader = playerReader;
        this.spellBookReader = spellBookReader;
        this.bagReader = bagReader;
        this.equipmentReader = equipmentReader;
        this.navigation = navigation;
        this.foundNodeListener = foundNodeListener;
        this.bits = bits;
        this.stopMoving = stopMoving;
        this.cursorScan = cursorScan;
        this.mouseInput = mouseInput;
        this.playerDirection = playerDirection;
        this.token = cts.Token;

        key = keyAction;

        AddPrecondition(GoapKey.incombat, false);
        AddPrecondition(GoapKey.isdead, false);
        AddPrecondition(GoapKey.producedcorpse, false);
        AddPrecondition(GoapKey.consumecorpse, false);
        AddPrecondition(GoapKey.shouldloot, false);

        foundNodeListener.NodeFound += FoundNode;
    }

    public void Dispose()
    {
        foundNodeListener.NodeFound -= FoundNode;

        navigation.Dispose();
    }

    private bool HasMiningSkill() =>
        !spellBookReader.IsInitialized || GatherSpells.Mining.Any(spellBookReader.Has);

    private bool HasHerbSkill() =>
        !spellBookReader.IsInitialized || GatherSpells.Herbalism.Any(spellBookReader.Has);

    private bool HasMiningPick()
    {
        for (int i = 0; i < MiningPickIds.Length; i++)
        {
            int itemId = MiningPickIds[i];
            if (bagReader.HasItem(itemId) || equipmentReader.HasItem(itemId))
                return true;
        }
        return false;
    }

    private bool IsNodeOnCooldown(int guid)
    {
        if (guid <= 0) return false;
        if (!nodeCooldownUntilMs.TryGetValue(guid, out long untilMs))
            return false;
        if (Environment.TickCount64 < untilMs)
            return true;
        nodeCooldownUntilMs.Remove(guid);
        return false;
    }

    private bool HasSoftInteractGatherNode()
    {
        if (bits.Combat() || bits.Dead() || !bits.SoftInteract_Enabled() || !bits.SoftInteract())
            return false;
        if (playerReader.SoftInteract_Type != GuidType.GameObject)
            return false;

        int id = playerReader.SoftInteract_Id;
        int guid = playerReader.SoftInteract_Guid;
        if (id <= 0 || guid <= 0 || IsNodeOnCooldown(guid))
            return false;

        if (classConfig.Mine && GameObject.IsMineral(id))
        {
            if (!HasMiningSkill())
            {
                if (!loggedMissingMiningSkill)
                {
                    loggedMissingMiningSkill = true;
                    logger.LogWarning("AutoGather: saw mineral node id={Id}, but character has not learned Mining yet.", id);
                }
                return false;
            }
            if (!HasMiningPick())
            {
                if (!loggedMissingMiningPick)
                {
                    loggedMissingMiningPick = true;
                    logger.LogWarning("AutoGather: saw mineral node id={Id}, but no Mining Pick (2901) found in bags/equipment.", id);
                }
                return false;
            }
            return true;
        }

        if (classConfig.Herb && GameObject.IsHerb(id))
        {
            return HasHerbSkill();
        }

        return false;
    }

    public override bool CanRun() =>
        !bits.Combat() &&
        !bits.Dead() &&
        ((key.Path != Array.Empty<Vector3>() && key.Path.Length == 1 && key.Path[0] != default && key.CanRun()) ||
         HasSoftInteractGatherNode());

    public bool HasNext()
    {
        return navigation.HasNext();
    }

    public Vector3[] MapRoute()
    {
        return key.Path;
    }

    public Vector3 NextMapPoint()
    {
        return navigation.NextMapPoint();
    }
    public Vector3[] PathingRoute()
    {
        return navigation.TotalRoute;
    }

    public void OnGoapEvent(GoapEventArgs e)
    {
        if (e.GetType() == typeof(ResumeEvent))
        {
            Resume();

        }
        else if (e.GetType() == typeof(AbortEvent))
        {
            Abort();
        }
    }

    private void Resume()
    {
        navigation.Resume();
    }

    private void Abort()
    {
        navigation.StopMovement();
        navigation.Stop();
    }

    public override void OnEnter() => Resume();

    public override void OnExit() => Abort();

    public override void Update()
    {
        if (bits.Drowning())
            input.PressJumpAscend();

        // Near-body SoftInteract mineral/herb direct gathering (works in both Grind and AutoGather modes)
        if ((key.Path == null || key.Path.Length == 0 || key.Path[0] == default) && HasSoftInteractGatherNode())
        {
            if (playerReader.IsCasting())
            {
                wait.Update();
                return;
            }

            int guid = playerReader.SoftInteract_Guid;
            int id = playerReader.SoftInteract_Id;
            stopMoving.Stop();
            navigation.StopMovement();

            logger.LogInformation("AutoGather: gathering nearby node id={Id} guid={Guid} via SoftInteract", id, guid);
            input.PressInteract();

            wait.Until(1200, () => bits.Combat() || playerReader.IsCasting() || bits.LootFrameShown());
            if (playerReader.IsCasting())
            {
                wait.Until(4500, () => bits.Combat() || !playerReader.IsCasting());
                wait.Update();
                nodeCooldownUntilMs[guid] = Environment.TickCount64 + NODE_SUCCESS_COOLDOWN_MS;
                return;
            }
            if (bits.LootFrameShown())
            {
                wait.Until(1500, () => bits.Combat() || !bits.LootFrameShown());
                nodeCooldownUntilMs[guid] = Environment.TickCount64 + NODE_SUCCESS_COOLDOWN_MS;
                return;
            }

            nodeCooldownUntilMs[guid] = Environment.TickCount64 + NODE_FAIL_COOLDOWN_MS;
            return;
        }

        // Check if we're close to the target node
        if (key.Path.Length == 1 && key.Path[0] != default)
        {
            Vector3 nodeMapPos = key.Path[0];
            Vector3 nodeWorldPos = WorldMapAreaDB.ToWorld_FlipXY(nodeMapPos, playerReader.WorldMapArea);
            float distanceYards = playerReader.WorldPos.WorldDistanceXYTo(nodeWorldPos);

            if (distanceYards < INTERACTION_RANGE_YARDS)
            {
                // Stop moving
                navigation.StopMovement();

                // If already casting (gathering), wait for it
                if (playerReader.IsCasting())
                {
                    wait.Update();
                    return;
                }

                // Turn to face the node - positions it at screen center
                float targetDirection = DirectionCalculator.CalculateMapHeading(playerReader.MapPosNoZ, nodeMapPos);
                playerDirection.SetDirection(targetDirection, token);
                wait.Update();

                // Try soft interact first (most reliable)
                if (bits.SoftInteract_Enabled())
                {
                    int id = playerReader.SoftInteract_Id;
                    if (id != 0 && (GameObject.IsMineral(id) || GameObject.IsHerb(id)))
                    {
                        input.PressInteract();
                        wait.Update();
                        return;
                    }
                }

                // Fallback: spiral cursor scan for herb/mining icons
                if (!input.KeyboardOnly)
                {
                    ReadOnlySpan<CursorType> gatherCursors = [CursorType.Mine, CursorType.Herb];

                    // Check if cursor is already over a node
                    if (cursorScan.TryMatchCurrent(gatherCursors, out _) ||
                        cursorScan.FindAny(gatherCursors, out _, out _))
                    {
                        mouseInput.InteractMouseOver(token);
                        wait.Update();
                        return;
                    }
                }
            }
        }

        // Continue navigation if not close enough or gathering failed
        navigation.Update();
        wait.Update();
    }

    public void FoundNode(Vector3 node)
    {
        if (node == default)
        {
            if (logger.IsEnabled(LogLevel.Trace))
            {
                logger.LogTrace("FoundNode: default node, clearing path");
            }
            key.Path = [];
            return;
        }

        if (key.Path.Length == 1 && key.Path[0] == node)
        {
            if (logger.IsEnabled(LogLevel.Trace))
            {
                logger.LogTrace("FoundNode: same node, skipping");
            }
            return;
        }

        if (key.Path.Length > 0 && Vector2.Distance(node.AsVector2(), key.Path[0].AsVector2()) < 0.05f)
        {
            if (logger.IsEnabled(LogLevel.Trace))
            {
                logger.LogTrace("FoundNode: node too close ({Dist:F4}), skipping",
                    Vector2.Distance(node.AsVector2(), key.Path[0].AsVector2()));
            }
            return;
        }

        logger.LogWarning($"Found node at {node}");

        key.Path = [node];
        navigation.SetWayPoints(key.Path);
    }
}
