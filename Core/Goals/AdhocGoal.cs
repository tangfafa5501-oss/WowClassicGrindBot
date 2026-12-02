using Core.GOAP;

using Microsoft.Extensions.Logging;

using System;

namespace Core.Goals;

public sealed class AdhocGoal : GoapGoal
{
    private bool IsRecoveryAction =>
        key.Name.Equals("Food", StringComparison.OrdinalIgnoreCase) ||
        key.Name.Equals("Drink", StringComparison.OrdinalIgnoreCase);

    // Ensure Food/Drink recovery never preempts ConsumeCorpse (4.1), Skinning (4.4), Loot (4.6), or CorpseConsumed (4.7)
    public override float Cost => IsRecoveryAction ? Math.Max(key.Cost, 5.5f) : key.Cost;

    private readonly ILogger logger;
    private readonly ConfigurableInput input;

    private readonly Wait wait;
    private readonly StopMoving stopMoving;
    private readonly PlayerReader playerReader;

    private readonly KeyAction key;
    private readonly CastingHandler castingHandler;
    private readonly IMountHandler mountHandler;
    private readonly AddonBits bits;
    private readonly CombatLog combatLog;

    private readonly bool? combatMatters;

    public AdhocGoal(KeyAction key, ILogger logger,
        ConfigurableInput input, Wait wait,
        PlayerReader playerReader, StopMoving stopMoving,
        CastingHandler castingHandler, IMountHandler mountHandler,
        AddonBits bits, CombatLog combatLog)
        : base(nameof(AdhocGoal))
    {
        this.logger = logger;
        this.input = input;
        this.wait = wait;
        this.stopMoving = stopMoving;
        this.playerReader = playerReader;
        this.key = key;
        this.castingHandler = castingHandler;
        this.mountHandler = mountHandler;
        this.bits = bits;
        this.combatLog = combatLog;

        if (bool.TryParse(key.InCombat, out bool result))
        {
            AddPrecondition(GoapKey.incombat, result);
            combatMatters = result;
        }

        Keys = [key];
    }

    public override bool CanRun() => key.CanRun();

    public override void OnEnter()
    {
        if (key.BeforeCastDismount && mountHandler.IsMounted())
        {
            mountHandler.Dismount();
        }

        // Avoid sitting down to eat/drink right on top of hostile mob spawns when hostiles are visible nearby
        if (IsRecoveryAction && !bits.Combat() && playerReader.NearbyHostileCount() > 0)
        {
            logger.LogInformation("Adhoc recovery ({Name}): {Hostiles} hostile(s) visible nearby; backing away before resting",
                key.Name, playerReader.NearbyHostileCount());
            input.StartBackward(true);
            wait.Until(900, () => bits.Combat() || playerReader.NearbyHostileCount() == 0);
            input.StopBackward(true);
            stopMoving.Stop();
            wait.Update();
        }
    }

    public override void Update()
    {
        wait.Update();

        if (!CanRun() || castingHandler.SpellInQueue())
            return;

        if (key.Charge >= 1 && key.CanRun())
            castingHandler.CastIfReady(key, Interrupt);
    }

    private bool Interrupt()
    {
        if (key.Interrupts.Count > 0 && key.CanBeInterrupted())
            return true;

        return combatMatters.HasValue
            ? combatMatters.Value == bits.Combat() && combatLog.DamageTakenCount() > 0
            : combatLog.DamageTakenCount() > 0;
    }
}
