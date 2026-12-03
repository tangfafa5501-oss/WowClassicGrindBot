using Core;
using Core.Goals;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace CoreTests.Bugbook;

internal static class Test_Bugbook
{
    public static int Run()
    {
        var cases = new List<(string Id, string Title, Action Test)>
        {
            ("BUG-101", "VisualPerceptionState PathBlocker & QuestNpcWhitelist", Test_Bug101_PathBlockerAndWhitelist),
            ("BUG-102", "Warrior_1_Human.json Flee/Mine & Release Sync", Test_Bug102_WarriorProfileAndReleaseSync),
            ("BUG-103", "Blacklist Elite/PathBlocker Guard & AutoGathering KeyOptional", Test_Bug103_BlacklistAndAutoGatherGuards),
            ("BUG-104", "CombatLog RecentlyDead & SoftInteract_Dead Guard Against Post-Kill Spin", Test_Bug104_CombatLogDeadMobNoSpin),
            ("BUG-105", "GoToPointGoal HandleReached Same-Spot Retry Cap (No Stutter-Step Loop)", Test_Bug105_GoToPointSameSpotRetryCap),
            ("BUG-106", "FollowRouteGoal Includes NpcNames.Neutral Under Quest Whitelist", Test_Bug106_FollowRouteNeutralQuestTargets),
            ("BUG-107", "FollowRouteGoal Tab-Cycles Past Blacklisted Mobs & Whitelist Blocker Range Guard", Test_Bug107_TabCycleAndBlockerRange),
        };

        int failed = 0;
        foreach (var (id, title, test) in cases)
        {
            try
            {
                test();
                Console.WriteLine($"BUGBOOK_PASS:{id}:{title}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"BUGBOOK_FAIL:{id}:{title} => {ex.Message}");
            }
        }

        Console.WriteLine($"BUGBOOK_SUMMARY:total={cases.Count},passed={cases.Count - failed},failed={failed}");
        return failed == 0 ? 0 : 1;
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (File.Exists(Path.Combine(dir, "Json", "class", "Warrior_1_Human.json")) &&
                Directory.Exists(Path.Combine(dir, "Core")))
            {
                return dir;
            }
            string? parent = Directory.GetParent(dir)?.FullName;
            if (string.IsNullOrEmpty(parent))
                break;
            dir = parent;
        }
        throw new InvalidOperationException($"Cannot locate C# repo root from {AppContext.BaseDirectory}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Test_Bug101_PathBlockerAndWhitelist()
    {
        var state = new VisualPerceptionState();

        // 1. PathBlocker mark / query / clear
        Assert(!state.HasActivePathBlocker(0), "Guid 0 must never be active path blocker");
        Assert(!state.HasActivePathBlocker(12345), "Unset guid must not be active path blocker");

        state.SetPathBlocker(12345);
        Assert(state.HasActivePathBlocker(12345), "SetPathBlocker(12345) should be active");
        Assert(!state.HasActivePathBlocker(54321), "Other guid should not match active path blocker");

        state.ClearPathBlocker();
        Assert(!state.HasActivePathBlocker(12345), "ClearPathBlocker should clear active blocker");

        // 2. Abandoned blocker enters 15s cooldown & clears active blocker
        state.SetPathBlocker(25700);
        Assert(!state.IsPathBlockerAbandoned(25700), "Fresh blocker should not be abandoned");
        state.RecordAbandonedPathBlocker(25700);
        Assert(!state.HasActivePathBlocker(25700), "Abandoned blocker must clear active blocker");
        Assert(state.IsPathBlockerAbandoned(25700), "Abandoned blocker must enter cooldown");

        // 3. Quest NPC whitelist
        state.SetQuestNpcWhitelist([248362]);
        Assert(state.HasQuestNpcWhitelist, "Whitelist should be active after SetQuestNpcWhitelist");
        Assert(state.IsQuestNpcAllowed(248362), "Explicit quest NPC 248362 must be allowed");
        Assert(!state.IsQuestNpcAllowed(257), "Unlisted mob 257 must not be in quest whitelist");
    }

    private static void Test_Bug102_WarriorProfileAndReleaseSync()
    {
        string root = FindRepoRoot();
        string srcPath = Path.Combine(root, "Json", "class", "Warrior_1_Human.json");
        Assert(File.Exists(srcPath), $"Missing {srcPath}");

        string json = File.ReadAllText(srcPath);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement rootEl = doc.RootElement;

        Assert(
            rootEl.TryGetProperty("Mine", out JsonElement mineEl) && mineEl.ValueKind == JsonValueKind.True,
            "Warrior_1_Human.json must explicitly set \"Mine\": true");

        if (!rootEl.TryGetProperty("Flee", out JsonElement fleeEl) ||
            !fleeEl.TryGetProperty("Sequence", out JsonElement seqEl) ||
            seqEl.GetArrayLength() < 1)
        {
            throw new InvalidOperationException("Warrior_1_Human.json must define Flee.Sequence");
        }

        string req = seqEl[0].GetProperty("Requirement").GetString() ?? string.Empty;
        Assert(
            req.Contains("TargetElite && Health% < 38", StringComparison.Ordinal),
            $"Flee requirement lost low-HP elite guard (preventing 95% HP false flee): {req}");

        // Verify Release output copy matches source SHA256 if Release bin exists
        string releasePath = Path.Combine(
            root, "BlazorServer", "bin", "Release", "net10.0-windows10.0.19041.0",
            "Json", "class", "Warrior_1_Human.json");
        if (File.Exists(releasePath))
        {
            string h1 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(srcPath)));
            string h2 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(releasePath)));
            Assert(
                string.Equals(h1, h2, StringComparison.Ordinal),
                $"Warrior_1_Human.json Release copy out of sync with source! src={h1[..8]} release={h2[..8]}");
        }
    }

    private static void Test_Bug103_BlacklistAndAutoGatherGuards()
    {
        string root = FindRepoRoot();

        // 1. Blacklist.cs must exempt explicit quest targets from TargetMask and allow close path blockers
        string blacklistPath = Path.Combine(root, "Core", "GoalsComponent", "Blacklist", "Blacklist.cs");
        string blacklistSrc = File.ReadAllText(blacklistPath);
        Assert(
            blacklistSrc.Contains("isExplicitQuestTarget", StringComparison.Ordinal) &&
            blacklistSrc.Contains("!isExplicitQuestTarget && !targetMask.HasFlagF", StringComparison.Ordinal),
            "Blacklist.cs lost explicit quest target exemption from TargetMask (elite quest mob #248362 regression)!");
        Assert(
            blacklistSrc.Contains("isClosePathBlocker", StringComparison.Ordinal),
            "Blacklist.cs lost close path blocker exemption under HasQuestNpcWhitelist!");

        // 2. GoalFactory.cs must keep KeyOptional = true on AutoGathering to prevent startup warnings
        string factoryPath = Path.Combine(root, "Core", "GoalsFactory", "GoalFactory.cs");
        string factorySrc = File.ReadAllText(factoryPath);
        int idxGather = factorySrc.IndexOf("Name = AutoGatherGoal.KeyActionName", StringComparison.Ordinal);
        Assert(idxGather >= 0, "GoalFactory.cs missing Name = AutoGatherGoal.KeyActionName");
        string snippet = factorySrc.Substring(idxGather, Math.Min(160, factorySrc.Length - idxGather));
        Assert(
            snippet.Contains("KeyOptional = true", StringComparison.Ordinal),
            "GoalFactory.cs lost KeyOptional = true on AutoGatherGoal (startup warning regression)!");

        // 3. KeyAction type check
        var ka = new KeyAction { Name = AutoGatherGoal.KeyActionName, KeyOptional = true };
        Assert(ka.KeyOptional, "KeyAction.KeyOptional property failed to persist true");
    }

    private static void Test_Bug104_CombatLogDeadMobNoSpin()
    {
        string root = FindRepoRoot();
        string clPath = Path.Combine(root, "Core", "AddonComponent", "CombatLog.cs");
        string src = File.ReadAllText(clPath);
        Assert(
            src.Contains("!RecentlyDead.Contains(DamageTakenGuid.Value)", StringComparison.Ordinal),
            "CombatLog.cs must not re-add RecentlyDead mob GUIDs (e.g. spider poison DoT) back into DamageTaken!");
        Assert(
            src.Contains("bits.SoftInteract() && bits.SoftInteract_Dead()", StringComparison.Ordinal),
            "CombatLog.cs must prune confirmed-dead SoftInteract GUIDs from DamageTaken so LootGoal is not blocked by FindThreatGoal!");
    }

    private static void Test_Bug105_GoToPointSameSpotRetryCap()
    {
        string root = FindRepoRoot();
        string gtpPath = Path.Combine(root, "Core", "Goals", "GoToPointGoal.cs");
        string src = File.ReadAllText(gtpPath);
        Assert(
            src.Contains("sameSpotReachedCount < 3", StringComparison.Ordinal) &&
            src.Contains("bool canRetry = sameSpotReachedCount < 3 && wrongFloorRetryCount < 3;", StringComparison.Ordinal),
            "GoToPointGoal.HandleReached() must cap dxy>10 retries with sameSpotReachedCount < 3 to prevent 448x stutter-step loops!");
    }

    private static void Test_Bug106_FollowRouteNeutralQuestTargets()
    {
        string root = FindRepoRoot();
        string frPath = Path.Combine(root, "Core", "Goals", "FollowRouteGoal.cs");
        string src = File.ReadAllText(frPath);
        Assert(
            src.Contains("vision.HasQuestNpcWhitelist", StringComparison.Ordinal) &&
            src.Contains("npcNameToFind | NpcNames.Neutral", StringComparison.Ordinal),
            "FollowRouteGoal.cs must search NpcNames.Neutral when HasQuestNpcWhitelist is active so yellow quest mobs (e.g. Webwood Spiders #1986) are targeted!");
    }

    private static void Test_Bug107_TabCycleAndBlockerRange()
    {
        string root = FindRepoRoot();
        string frSrc = File.ReadAllText(Path.Combine(root, "Core", "Goals", "FollowRouteGoal.cs"));
        Assert(
            frSrc.Contains("for (int cyc = 0; cyc < 3", StringComparison.Ordinal) &&
            frSrc.Contains("input.PressNearestTarget(sideActivityCts.Token);", StringComparison.Ordinal),
            "FollowRouteGoal.cs must Tab-cycle past blacklisted mobs without immediately resetting via PressClearTarget!");

        string blSrc = File.ReadAllText(Path.Combine(root, "Core", "GoalsComponent", "Blacklist", "Blacklist.cs"));
        Assert(
            blSrc.Contains("vision.HasActiveDestination) ? 18 : 8", StringComparison.Ordinal),
            "Blacklist.cs must tighten isClosePathBlocker to 8yd during quest-whitelist grinding so nearby neutral mobs (10-18yd) do not override quest whitelist!");
    }
}
