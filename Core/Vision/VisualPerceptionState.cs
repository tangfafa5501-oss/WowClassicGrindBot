using System;
using System.Globalization;
using System.Numerics;

namespace Core;

public sealed class VisualEntityInfo
{
    public string Kind { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public float Cx { get; set; }
    public float Cy { get; set; }
    public float DistYd { get; set; }
    public float AngleRad { get; set; }
    public float HpPct { get; set; } = 1f;
}

public sealed class VisualPathPointInfo
{
    public float Nx { get; set; }
    public float Ny { get; set; }
    public float RightYd { get; set; }
    public float FwdYd { get; set; }
    public float Clear { get; set; }
}

public sealed class VisualPerceptionUpdate
{
    public bool DepthBlocked { get; set; }
    public bool WallAhead { get; set; }
    public bool FacingWarning { get; set; }
    public string SuggestTurn { get; set; } = string.Empty;
    public float TurnStrength { get; set; }
    public float[] SectorNears { get; set; } = [];
    public float[] SectorProts { get; set; } = [];
    public float[] SectorClearYd { get; set; } = [];
    public VisualPathPointInfo[] PathPoints { get; set; } = [];
    public VisualEntityInfo[] Entities { get; set; } = [];
    public bool MobAhead { get; set; }
    public int MobCount { get; set; }
    public bool Indoor { get; set; }
    public float ValleyX { get; set; } = 0.5f;
    public float ValleyConf { get; set; }
    public float DepthMs { get; set; }
    public string Provider { get; set; } = "NONE";
    public string Source { get; set; } = string.Empty;
}

public sealed record VisualPerceptionSnapshot(
    bool Fresh,
    long AgeMs,
    bool DepthBlocked,
    bool WallAhead,
    bool FacingWarning,
    string SuggestTurn,
    float TurnStrength,
    float[] SectorNears,
    float[] SectorProts,
    float[] SectorClearYd,
    VisualPathPointInfo[] PathPoints,
    VisualEntityInfo[] Entities,
    bool MobAhead,
    int MobCount,
    bool Indoor,
    float ValleyX,
    float ValleyConf,
    float DepthMs,
    string Provider,
    string Source,
    long TotalFrames,
    long ProactiveAvoidCount,
    long StuckGuidedCount);

public sealed record PolestarNavSnapshot(
    bool Fresh,
    long AgeMs,
    int ContinentId,
    float TargetX,
    float TargetY,
    float TargetZ,
    bool HasTargetZ,
    float AimX,
    float AimY,
    bool HasAim,
    float FloorZ,
    bool HasFloorZ,
    float Distance,
    string Raw,
    string Kind,
    int QuestId,
    int NpcId,
    int ItemId,
    int StepIdx,
    int GoalIdx,
    int MapId,
    float MapX,
    float MapY,
    float Area,
    string NavState,
    string GuideId,
    int ObjIdx,
    int ObjectId,
    float[][] Spots,
    int[] TargetNpcIds);

public sealed record NavDestinationSnapshot(
    bool Active,
    bool Reached,
    bool Failed,
    float WorldX,
    float WorldY,
    float WorldZ,
    string Label,
    string Reason,
    long SetTickMs);

public sealed class VisualPerceptionState
{
    public const long FreshnessWindowMs = 1800;
    public const long PolestarFreshnessMs = 15000;

    private readonly object sync = new();

    private long updatedTickMs;
    private bool depthBlocked;
    private bool wallAhead;
    private bool facingWarning;
    private string suggestTurn = string.Empty;
    private float turnStrength;
    private float[] sectorNears = [];
    private float[] sectorProts = [];
    private float[] sectorClearYd = [];
    private VisualPathPointInfo[] pathPoints = [];
    private VisualEntityInfo[] entities = [];
    private bool mobAhead;
    private int mobCount;
    private bool indoor;
    private float valleyX = 0.5f;
    private float valleyConf;
    private float depthMs;
    private string provider = "NONE";
    private string source = string.Empty;
    private long totalFrames;
    private long proactiveAvoidCount;
    private long stuckGuidedCount;

    private long polestarTickMs;
    private int polestarContinent = -1;
    private float polestarTargetX;
    private float polestarTargetY;
    private float polestarTargetZ;
    private bool polestarHasTargetZ;
    private float polestarAimX;
    private float polestarAimY;
    private bool polestarHasAim;
    private float polestarFloorZ;
    private bool polestarHasFloorZ;
    private float polestarDistance;
    private string polestarRaw = string.Empty;
    private string polestarKind = string.Empty;
    private int polestarQuestId;
    private int polestarNpcId;
    private int polestarItemId;
    private int polestarStepIdx;
    private int polestarGoalIdx;
    private int polestarMapId;
    private float polestarMapX;
    private float polestarMapY;
    private float polestarArea;
    private string polestarNavState = string.Empty;
    private string polestarGuideId = string.Empty;
    private int polestarObjIdx = 1;
    private int polestarObjectId;
    private float[][] polestarSpots = [];
    private int[] polestarTargetNpcIds = [];

    private readonly System.Collections.Generic.HashSet<int> questNpcWhitelist = new();

    public bool HasQuestNpcWhitelist
    {
        get { lock (sync) { return questNpcWhitelist.Count > 0; } }
    }

    public bool IsQuestNpcAllowed(int npcId)
    {
        lock (sync)
        {
            return questNpcWhitelist.Count == 0 || questNpcWhitelist.Contains(npcId);
        }
    }

    public void SetQuestNpcWhitelist(System.Collections.Generic.IEnumerable<int>? ids)
    {
        lock (sync)
        {
            questNpcWhitelist.Clear();
            if (ids != null)
            {
                foreach (int id in ids)
                {
                    if (id > 0) questNpcWhitelist.Add(id);
                }
            }
        }
    }

    public void ClearQuestNpcWhitelist()
    {
        lock (sync) { questNpcWhitelist.Clear(); }
    }

    public int[] GetQuestNpcWhitelist()
    {
        lock (sync)
        {
            if (questNpcWhitelist.Count == 0) return [];
            int[] arr = new int[questNpcWhitelist.Count];
            questNpcWhitelist.CopyTo(arr);
            return arr;
        }
    }

    private bool destActive;
    private bool destReached;
    private bool destFailed;
    private Vector3 destWorld;
    private string destLabel = string.Empty;
    private string destReason = string.Empty;
    private long destSetTickMs;
    private volatile bool travelMode;

    private int travelPathBlockerGuid;
    private long travelPathBlockerSetMs;
    private readonly System.Collections.Generic.Dictionary<int, long> abandonedPathBlockers = new();

    public void SetPathBlocker(int targetGuid)
    {
        if (targetGuid <= 0) return;
        lock (sync)
        {
            travelPathBlockerGuid = targetGuid;
            travelPathBlockerSetMs = Environment.TickCount64;
        }
    }

    public void ClearPathBlocker()
    {
        lock (sync)
        {
            travelPathBlockerGuid = 0;
            travelPathBlockerSetMs = 0;
        }
    }

    public bool HasActivePathBlocker(int currentTargetGuid)
    {
        if (currentTargetGuid <= 0) return false;
        lock (sync)
        {
            if (travelPathBlockerGuid != currentTargetGuid)
                return false;
            if (Environment.TickCount64 - travelPathBlockerSetMs > 20_000)
            {
                abandonedPathBlockers[currentTargetGuid] = Environment.TickCount64 + 15_000;
                travelPathBlockerGuid = 0;
                travelPathBlockerSetMs = 0;
                return false;
            }
            return true;
        }
    }

    public void RecordAbandonedPathBlocker(int targetGuid)
    {
        if (targetGuid <= 0) return;
        lock (sync)
        {
            abandonedPathBlockers[targetGuid] = Environment.TickCount64 + 15_000;
            if (travelPathBlockerGuid == targetGuid)
            {
                travelPathBlockerGuid = 0;
                travelPathBlockerSetMs = 0;
            }
        }
    }

    public bool IsPathBlockerAbandoned(int targetGuid)
    {
        if (targetGuid <= 0) return false;
        lock (sync)
        {
            long now = Environment.TickCount64;
            if (abandonedPathBlockers.TryGetValue(targetGuid, out long until))
            {
                if (now < until) return true;
                abandonedPathBlockers.Remove(targetGuid);
            }
            return false;
        }
    }

    public bool TravelMode
    {
        get => travelMode;
        set => travelMode = value;
    }

    public bool HasActiveDestination
    {
        get { lock (sync) { return destActive; } }
    }

    public void SetDestination(Vector3 worldPos, string label)
    {
        lock (sync)
        {
            destWorld = worldPos;
            destLabel = label ?? string.Empty;
            destActive = true;
            destReached = false;
            destFailed = false;
            destReason = string.Empty;
            destSetTickMs = Environment.TickCount64;
            travelMode = true;
        }
    }

    public void ClearDestination(bool keepTravelMode = false)
    {
        lock (sync)
        {
            destActive = false;
            if (!keepTravelMode)
                travelMode = false;
        }
    }

    public void MarkDestinationReached()
    {
        lock (sync)
        {
            destActive = false;
            destReached = true;
            destFailed = false;
            destReason = "reached";
        }
    }

    public void MarkDestinationFailed(string reason)
    {
        lock (sync)
        {
            destActive = false;
            destReached = false;
            destFailed = true;
            destReason = reason ?? "failed";
        }
    }

    public NavDestinationSnapshot GetDestinationSnapshot()
    {
        lock (sync)
        {
            return new NavDestinationSnapshot(
                destActive, destReached, destFailed,
                destWorld.X, destWorld.Y, destWorld.Z,
                destLabel, destReason, destSetTickMs);
        }
    }

    public void UpdateVision(VisualPerceptionUpdate u)
    {
        if (u == null) return;
        lock (sync)
        {
            updatedTickMs = Environment.TickCount64;
            depthBlocked = u.DepthBlocked;
            wallAhead = u.WallAhead;
            facingWarning = u.FacingWarning;
            suggestTurn = u.SuggestTurn ?? string.Empty;
            turnStrength = Math.Clamp(u.TurnStrength, 0f, 1f);
            sectorNears = u.SectorNears is { Length: > 0 } ? (float[])u.SectorNears.Clone() : [];
            sectorProts = u.SectorProts is { Length: > 0 } ? (float[])u.SectorProts.Clone() : [];
            sectorClearYd = u.SectorClearYd is { Length: > 0 } ? (float[])u.SectorClearYd.Clone() : [];
            pathPoints = u.PathPoints is { Length: > 0 } ? (VisualPathPointInfo[])u.PathPoints.Clone() : [];
            entities = u.Entities is { Length: > 0 } ? (VisualEntityInfo[])u.Entities.Clone() : [];
            mobAhead = u.MobAhead;
            mobCount = Math.Max(0, u.MobCount);
            indoor = u.Indoor;
            valleyX = float.IsFinite(u.ValleyX) ? u.ValleyX : 0.5f;
            valleyConf = float.IsFinite(u.ValleyConf) ? u.ValleyConf : 0f;
            depthMs = float.IsFinite(u.DepthMs) ? u.DepthMs : 0f;
            provider = string.IsNullOrWhiteSpace(u.Provider) ? "NONE" : u.Provider;
            source = u.Source ?? string.Empty;
            totalFrames++;
        }
    }

    public VisualPerceptionSnapshot GetVisionSnapshot()
    {
        lock (sync)
        {
            long ageMs = updatedTickMs == 0 ? -1 : Math.Max(0, Environment.TickCount64 - updatedTickMs);
            bool fresh = updatedTickMs > 0 && ageMs <= FreshnessWindowMs;
            return new VisualPerceptionSnapshot(
                fresh,
                ageMs,
                depthBlocked,
                wallAhead,
                facingWarning,
                suggestTurn,
                turnStrength,
                (float[])sectorNears.Clone(),
                (float[])sectorProts.Clone(),
                (float[])sectorClearYd.Clone(),
                (VisualPathPointInfo[])pathPoints.Clone(),
                (VisualEntityInfo[])entities.Clone(),
                mobAhead,
                mobCount,
                indoor,
                valleyX,
                valleyConf,
                depthMs,
                provider,
                source,
                totalFrames,
                proactiveAvoidCount,
                stuckGuidedCount);
        }
    }

    public bool TryGetPreferredAvoidLeft(out bool avoidLeft, out float strength)
    {
        avoidLeft = false;
        strength = 0f;

        lock (sync)
        {
            if (updatedTickMs == 0 || Environment.TickCount64 - updatedTickMs > FreshnessWindowMs)
                return false;

            if (suggestTurn.Equals("left", StringComparison.OrdinalIgnoreCase) &&
                (depthBlocked || turnStrength >= 0.25f))
            {
                avoidLeft = true;
                strength = turnStrength;
                return true;
            }

            if (suggestTurn.Equals("right", StringComparison.OrdinalIgnoreCase) &&
                (depthBlocked || turnStrength >= 0.25f))
            {
                avoidLeft = false;
                strength = turnStrength;
                return true;
            }

            if (sectorNears.Length == 5)
            {
                float leftNear = 0.6f * sectorNears[1] + 0.4f * sectorNears[0];
                float rightNear = 0.6f * sectorNears[3] + 0.4f * sectorNears[4];
                float diff = rightNear - leftNear;
                if (MathF.Abs(diff) >= 0.08f)
                {
                    avoidLeft = diff > 0f; // smaller disparity = farther/clearer
                    strength = Math.Clamp(MathF.Abs(diff), 0.1f, 1f);
                    return true;
                }
            }

            return false;
        }
    }

    public bool ShouldProactiveSteer(out bool avoidLeft, out float strength)
    {
        avoidLeft = false;
        strength = 0f;

        lock (sync)
        {
            if (updatedTickMs == 0 || Environment.TickCount64 - updatedTickMs > FreshnessWindowMs)
                return false;

            if (!depthBlocked || turnStrength < 0.35f)
                return false;

            if (suggestTurn.Equals("left", StringComparison.OrdinalIgnoreCase))
            {
                avoidLeft = true;
                strength = turnStrength;
                return true;
            }

            if (suggestTurn.Equals("right", StringComparison.OrdinalIgnoreCase))
            {
                avoidLeft = false;
                strength = turnStrength;
                return true;
            }

            return false;
        }
    }

    public void RecordProactiveAvoid()
    {
        lock (sync) { proactiveAvoidCount++; }
    }

    public void RecordStuckGuided()
    {
        lock (sync) { stuckGuidedCount++; }
    }

    /// <summary>
    /// Parses compact Polestar navigation + live guide string:
    /// "c,tx,ty,tz,ax,ay,fz,dist|kind,questId,npcId,itemId,stepIdx,goalIdx,mapId,mapX,mapY,area,state,guideId,objIdx,objectId|x1:y1;x2:y2"
    /// Backward-compatible with legacy 8-field "c,tx,ty,tz,ax,ay,fz,dist".
    /// </summary>
    public void UpdatePolestar(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return;
        string[] sections = payload.Split('|');
        string[] parts = sections[0].Split(',');
        if (parts.Length < 3) return;

        static bool TryF(string[] p, int idx, out float v)
        {
            v = 0f;
            return idx < p.Length && !string.IsNullOrEmpty(p[idx]) &&
                float.TryParse(p[idx], NumberStyles.Float, CultureInfo.InvariantCulture, out v) &&
                float.IsFinite(v);
        }

        static int TryI(string[] p, int idx, int def = 0)
        {
            return idx < p.Length && !string.IsNullOrEmpty(p[idx]) &&
                int.TryParse(p[idx], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
                ? v : def;
        }

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int c))
            return;
        _ = TryF(parts, 1, out float tx);
        _ = TryF(parts, 2, out float ty);
        bool hasTz = TryF(parts, 3, out float tz);
        bool hasAx = TryF(parts, 4, out float ax);
        bool hasAy = TryF(parts, 5, out float ay);
        bool hasFz = TryF(parts, 6, out float fz);
        _ = TryF(parts, 7, out float dist);

        string kind = string.Empty;
        int questId = 0, npcId = 0, itemId = 0, stepIdx = 0, goalIdx = 0, mapId = 0, objIdx = 1, objectId = 0;
        float mapX = 0f, mapY = 0f, area = 0f;
        string navState = string.Empty, guideId = string.Empty;
        int[] targetNpcIds = [];

        if (sections.Length >= 2 && !string.IsNullOrEmpty(sections[1]))
        {
            string[] m = sections[1].Split(',');
            if (m.Length > 0) kind = m[0].Trim();
            questId = TryI(m, 1);
            npcId = TryI(m, 2);
            itemId = TryI(m, 3);
            stepIdx = TryI(m, 4);
            goalIdx = TryI(m, 5);
            mapId = TryI(m, 6);
            _ = TryF(m, 7, out mapX);
            _ = TryF(m, 8, out mapY);
            _ = TryF(m, 9, out area);
            if (m.Length > 10) navState = m[10].Trim();
            if (m.Length > 11) guideId = m[11].Trim();
            objIdx = TryI(m, 12, 1);
            objectId = TryI(m, 13);
            if (m.Length > 14 && !string.IsNullOrEmpty(m[14]))
            {
                string[] mobParts = m[14].Split('+', StringSplitOptions.RemoveEmptyEntries);
                var mlist = new System.Collections.Generic.List<int>(mobParts.Length);
                for (int i = 0; i < mobParts.Length; i++)
                {
                    if (int.TryParse(mobParts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mid) && mid > 0)
                        mlist.Add(mid);
                }
                if (mlist.Count > 0) targetNpcIds = mlist.ToArray();
            }
        }

        float[][] spots = [];
        if (sections.Length >= 3 && !string.IsNullOrEmpty(sections[2]))
        {
            string[] rawSpots = sections[2].Split(';', StringSplitOptions.RemoveEmptyEntries);
            var list = new System.Collections.Generic.List<float[]>(rawSpots.Length);
            for (int i = 0; i < rawSpots.Length; i++)
            {
                string[] xy = rawSpots[i].Split(':');
                if (xy.Length == 2 &&
                    float.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float sx) &&
                    float.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float sy) &&
                    float.IsFinite(sx) && float.IsFinite(sy))
                {
                    list.Add([sx, sy]);
                }
            }
            if (list.Count > 0) spots = list.ToArray();
        }

        lock (sync)
        {
            bool sameStep =
                string.Equals(polestarGuideId, guideId, StringComparison.Ordinal) &&
                polestarStepIdx == stepIdx &&
                polestarGoalIdx == goalIdx;

            polestarTickMs = Environment.TickCount64;
            polestarContinent = c;
            polestarTargetX = tx;
            polestarTargetY = ty;
            polestarTargetZ = tz;
            polestarHasTargetZ = hasTz;
            polestarAimX = ax;
            polestarAimY = ay;
            polestarHasAim = hasAx && hasAy;
            polestarFloorZ = fz;
            polestarHasFloorZ = hasFz;
            polestarDistance = dist;
            polestarRaw = payload;
            polestarKind = kind;
            polestarQuestId = questId;
            polestarNpcId = npcId;
            polestarItemId = itemId;
            polestarStepIdx = stepIdx;
            polestarGoalIdx = goalIdx;
            polestarMapId = mapId;
            polestarMapX = mapX;
            polestarMapY = mapY;
            polestarArea = area;
            polestarNavState = navState;
            polestarGuideId = guideId;
            polestarObjIdx = objIdx;
            polestarObjectId = objectId;
            // Preserve patrol spots on compact same-step heartbeats where |spots was intentionally omitted
            if (sections.Length >= 3 || !sameStep)
            {
                polestarSpots = spots;
            }
            polestarTargetNpcIds = targetNpcIds;
        }
    }

    public PolestarNavSnapshot GetPolestarSnapshot()
    {
        lock (sync)
        {
            long ageMs = polestarTickMs == 0 ? -1 : Math.Max(0, Environment.TickCount64 - polestarTickMs);
            bool fresh = polestarTickMs > 0 && ageMs <= PolestarFreshnessMs;
            return new PolestarNavSnapshot(
                fresh,
                ageMs,
                polestarContinent,
                polestarTargetX,
                polestarTargetY,
                polestarTargetZ,
                polestarHasTargetZ,
                polestarAimX,
                polestarAimY,
                polestarHasAim,
                polestarFloorZ,
                polestarHasFloorZ,
                polestarDistance,
                polestarRaw,
                polestarKind,
                polestarQuestId,
                polestarNpcId,
                polestarItemId,
                polestarStepIdx,
                polestarGoalIdx,
                polestarMapId,
                polestarMapX,
                polestarMapY,
                polestarArea,
                polestarNavState,
                polestarGuideId,
                polestarObjIdx,
                polestarObjectId,
                polestarSpots,
                polestarTargetNpcIds);
        }
    }
}
