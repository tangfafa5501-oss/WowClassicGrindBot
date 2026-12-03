local Load = select(2, ...)
local DataToColor = unpack(Load)

local CreateFrame = CreateFrame
local UIParent = UIParent
local C_Timer = C_Timer

local GetMoney = GetMoney
local GetSpellInfo = DataToColor.GetSpellInfo
local GetCoinTextureString = GetCoinTextureString
local gmatch = string.gmatch
local tonumber = tonumber
local pairs = pairs
local wipe = wipe
local pcall = pcall

-- Deliberately not captured at file scope: the trainer API is absent on some clients,
-- and a nil local would raise on call instead of degrading to TRAINER_NO_MATCH.

-- Reported on the trainer cell. Both sit above any spell id and below
-- QUEUE_COUNT_MARKER, and are only ever read on this cell.
local TRAINER_NO_MATCH = 16776001
local TRAINER_NO_MONEY = 16776002

-- One purchase per tick: BuyTrainerService renumbers the service list, so the
-- next index is only trustworthy after TRAINER_UPDATE has been processed.
local ITERATION_INTERVAL = 0.3
local ITERATION_COUNT = 60

local tFrame = CreateFrame("Frame", nil, UIParent)
tFrame:RegisterEvent("TRAINER_SHOW")
tFrame:RegisterEvent("TRAINER_CLOSED")

-- spellId -> true, filled by TAdd
local mWanted = {}
-- spellId -> localized name, spellId -> rank subtext. Resolved once per run so the
-- match works on a localized client: GetSpellInfo answers for spells the player does
-- not know yet, which is exactly the case here.
local mName = {}
local mRank = {}

local mBought = {}
local mBoughtCount = 0
local mRunning = false
local mTrainerOpen = false
local mSawMatch = false
local mSawUnaffordable = false
-- Buy everything the trainer offers instead of only the wanted ids.
local mTrainAll = false
local mTicker
local mTicks = 0

DataToColor.lastTrainSeq = DataToColor.lastTrainSeq or 0
DataToColor.lastTrainLearned = DataToColor.lastTrainLearned or 0
DataToColor.lastTrainNoMoney = DataToColor.lastTrainNoMoney or 0

local function ReportAndStop()
    if mTicker then
        mTicker:Cancel()
        mTicker = nil
    end

    if not mRunning then return end
    mRunning = false

    DataToColor.lastTrainSeq = (DataToColor.lastTrainSeq or 0) + 1
    DataToColor.lastTrainLearned = mBoughtCount
    DataToColor.lastTrainNoMoney = (mSawUnaffordable and 1 or 0)
    if DataToColor._QSchedule then
        pcall(DataToColor._QSchedule, 0.15, true)
    end

    -- Reason first, then the batch. Nothing bought is still a completed visit, so the
    -- header is sent even when the count is zero - it is the only completion signal.
    if mBoughtCount == 0 then
        if mSawMatch and mSawUnaffordable then
            DataToColor:Print("Trainer: cannot afford any wanted spell")
            DataToColor.trainerQueue:push(TRAINER_NO_MONEY)
        elseif not mSawMatch then
            DataToColor:Print("Trainer: teaches none of the wanted spells")
            DataToColor.trainerQueue:push(TRAINER_NO_MATCH)
        end
    else
        DataToColor:Print("Trainer: learned " .. mBoughtCount .. " spell(s)")
    end

    DataToColor.trainerQueue:push(DataToColor.QUEUE_COUNT_MARKER + mBoughtCount)
    for i = 1, mBoughtCount do
        DataToColor.trainerQueue:push(mBought[i])
    end
end

-- The trainer UI is a separate Blizzard addon and MoP grants class spells on level up
-- instead of selling them, so neither the API nor a non-empty list can be assumed.
-- Returning 0 here reports TRAINER_NO_MATCH rather than raising: an error would take
-- out the ticker and leave the bot waiting for a completion that never arrives.
local function NumServices()
    if not GetNumTrainerServices then return 0 end
    return GetNumTrainerServices() or 0
end

-- Matches a trainer service against one wanted spell id.
-- Ranked clients (som/tbc/wrath) carry "Rank N" in both subtexts, so name plus rank
-- identifies the exact rank. Cata and MoP dropped ranks and answer an empty subtext,
-- where the name alone is unambiguous.
local function ServiceMatches(serviceName, serviceRank, spellId)
    if serviceName ~= mName[spellId] then
        return false
    end

    local rank = mRank[spellId]
    if rank and rank ~= "" then
        return rank == (serviceRank or "")
    end

    return true
end

local AUTO_BAR_BUTTON = {
    [772] = 3, [6546] = 3, [6547] = 3, [6548] = 3, [11572] = 3, [11573] = 3,   -- Rend -> Key 3
    [6343] = 4, [8198] = 4, [8204] = 4, [8205] = 4, [11580] = 4, [11581] = 4,  -- Thunder Clap -> Key 4
    [100] = 7, [6178] = 7, [11578] = 7,                                         -- Charge -> Key R (ACTIONBUTTON7)
    [6673] = 8, [5242] = 8, [6192] = 8, [11549] = 8, [11550] = 8, [11551] = 8, -- Battle Shout -> Key T (ACTIONBUTTON8)
}

local function FindAutoBarButton(spellId, serviceName)
    if spellId and AUTO_BAR_BUTTON[spellId] then
        return AUTO_BAR_BUTTON[spellId]
    end
    if serviceName and type(GetSpellInfo) == "function" then
        for id, btn in pairs(AUTO_BAR_BUTTON) do
            local n = GetSpellInfo(id)
            if n and n == serviceName then
                return btn
            end
        end
    end
    return nil
end

local function AutoPlaceLearnedSpell(spellId, serviceName)
    local btn = FindAutoBarButton(spellId, serviceName)
    if not btn or not serviceName or (InCombatLockdown and InCombatLockdown()) then return end
    local offset = (type(GetBonusBarOffset) == "function" and GetBonusBarOffset()) or 0
    local slot = (offset > 0) and (60 + offset * 12 + btn) or btn
    C_Timer.After(0.30, function()
        if InCombatLockdown and InCombatLockdown() then return end
        if type(DataToColor.PS) == "function" then
            pcall(DataToColor.PS, DataToColor, serviceName, slot)
        end
    end)
end

-- The spell id behind a trainer service. Supports Forever 1.60.1 (C_TooltipInfo)
-- and Classic/Wrath (GameTooltip:GetSpell).
local function TrainerServiceSpellId(index)
    if C_TooltipInfo and type(C_TooltipInfo.GetTrainerService) == "function" then
        local ok, info = pcall(C_TooltipInfo.GetTrainerService, index)
        if ok and type(info) == "table" and type(info.id) == "number" and info.id > 0 then
            return info.id
        end
    end

    if GameTooltip and GameTooltip.SetTrainerService and GameTooltip.GetSpell then
        GameTooltip:SetOwner(UIParent, "ANCHOR_NONE")
        GameTooltip:SetTrainerService(index)
        local _, spellId = GameTooltip:GetSpell()
        GameTooltip:Hide()
        if spellId and spellId > 0 then
            return spellId
        end
    end

    return 0
end

local function Tick()
    if not mRunning then return end

    -- The ticker stops calling once its iterations run out. Reporting here rather than
    -- letting it lapse silently is what stops the bot waiting on a batch that never comes.
    mTicks = mTicks + 1
    if mTicks > ITERATION_COUNT then
        ReportAndStop()
        return
    end

    local count = NumServices()
    if count == 0 or not BuyTrainerService then
        ReportAndStop()
        return
    end

    local money = GetMoney()

    for i = 1, count do
        -- Classic 1.15 returns (name, rank, category); Forever 1.60.1 / modern returns (name, category, expanded)
        local serviceName, a2, a3 = GetTrainerServiceInfo(i)
        local serviceRank, category
        if a2 == "available" or a2 == "unavailable" or a2 == "used" or a2 == "header" then
            serviceRank, category = "", a2
        else
            serviceRank, category = a2 or "", a3
        end

        if serviceName and category == "available" then
            -- Buy(spellId) returns true when a purchase happened, which ends this tick:
            -- indices shift afterwards, so the list is rescanned next time round.
            local function Buy(spellId)
                mSawMatch = true

                local cost = GetTrainerServiceCost(i) or 0
                if cost > money then
                    mSawUnaffordable = true
                    return false
                end

                BuyTrainerService(i)
                AutoPlaceLearnedSpell(spellId, serviceName)

                mBoughtCount = mBoughtCount + 1
                mBought[mBoughtCount] = spellId
                -- Learned, so it must not match again on the rescan.
                if spellId > 0 then mWanted[spellId] = nil end

                DataToColor:Print("Trainer: learning " .. serviceName ..
                    (serviceRank and serviceRank ~= "" and (" (" .. serviceRank .. ")") or "") ..
                    " for " .. (GetCoinTextureString and GetCoinTextureString(cost) or (cost .. "c")))

                return true
            end

            if mTrainAll then
                local spellId = TrainerServiceSpellId(i)
                if Buy(spellId) then
                    return
                end
            else
                for spellId in pairs(mWanted) do
                    if ServiceMatches(serviceName, serviceRank, spellId) and Buy(spellId) then
                        return
                    end
                end
            end
        end
    end

    -- A full pass bought nothing, so nothing further is buyable this visit.
    ReportAndStop()
end

if DataToColor_AutoTrain == nil then DataToColor_AutoTrain = true end

tFrame:SetScript("OnEvent", function(self, event)
    if event == "TRAINER_CLOSED" then
        mTrainerOpen = false
        DataToColor.trainerOpen = false
        ReportAndStop()
    elseif event == "TRAINER_SHOW" then
        mTrainerOpen = true
        DataToColor.trainerOpen = true
        if not DataToColor_AutoTrain then return end
        if InCombatLockdown and InCombatLockdown() then return end
        if IsShiftKeyDown and IsShiftKeyDown() then return end
        C_Timer.After(0.35, function()
            if not DataToColor_AutoTrain then return end
            if InCombatLockdown and InCombatLockdown() then return end
            if IsShiftKeyDown and IsShiftKeyDown() then return end
            if (mTrainerOpen or (ClassTrainerFrame and ClassTrainerFrame:IsShown())) and not mRunning then
                DataToColor:TGo(1)
            end
        end)
    end
end)

-- TC: Trainer Clear
-- Drops any whitelist left over from a previous visit.
function DataToColor:TC()
    wipe(mWanted)
    wipe(mName)
    wipe(mRank)
end

-- TAdd: Add wanted spell ids
-- Called 1-N times, paginated to stay under the 255 character chat limit.
-- Parameters:
--   ids: Comma-separated string of spell ids (e.g. "6673,5242,100")
function DataToColor:TAdd(ids)
    if not ids or ids == "" then return end
    for id in gmatch(ids, "(%d+)") do
        local spellId = tonumber(id)
        if spellId then
            mWanted[spellId] = true
        end
    end
end

-- The on/off argument flipped type inside a single client version: 2.5.3 takes 1 and
-- errors on a boolean, 2.5.6 takes true and errors on a number, both reporting
-- "Missing on/off parameter" and both answering WOW_PROJECT_ID 5. There is no build
-- gate to write, so the accepted form is probed once and remembered. Nothing is cached
-- until a form lands, leaving a probe that failed for any other reason - the trainer
-- frame not being open - to retry on the next visit.
local mFilterOn

-- Unhide everything so a service is never missed because of a leftover filter.
local function UnfilterServices()
    local f = SetTrainerServiceTypeFilter
    if not f then return end

    if mFilterOn == nil then
        if pcall(f, "available", true) then
            mFilterOn = true
        elseif pcall(f, "available", 1) then
            mFilterOn = 1
        else
            return
        end
    end

    f("available", mFilterOn)
    f("unavailable", mFilterOn)
    f("used", mFilterOn)
end

-- TGo: Start training
-- Buys every wanted spell the trainer offers and the player can afford.
-- Parameters:
--   trainAll: 1 to ignore the wanted list and buy whatever is available and affordable
function DataToColor:TGo(trainAll)
    if mRunning then return end

    wipe(mBought)
    mBoughtCount = 0
    mSawMatch = false
    mSawUnaffordable = false
    mTicks = 0
    mTrainAll = trainAll ~= nil and trainAll ~= 0
    mRunning = true

    UnfilterServices()

    for spellId in pairs(mWanted) do
        local name, rank = GetSpellInfo(spellId)
        mName[spellId] = name
        mRank[spellId] = rank or ""
    end

    if mTicker then mTicker:Cancel() end
    mTicker = C_Timer.NewTicker(ITERATION_INTERVAL, Tick, ITERATION_COUNT)

    Tick()
end

--------------------------------------------------------------------------------
-- Zero-Command Live Quest Telemetry + Safe Auto-Accept/TurnIn (step112)
-- Embedded in Trainer.lua so /reload activates immediately without restarting Wow.exe.
--------------------------------------------------------------------------------
do
    local qTconcat = table.concat
    local qTostring = tostring
    local TRACKED_QIDS = {
        6,7,11,15,18,21,33,35,37,39,40,45,47,52,54,60,61,62,71,76,83,84,85,86,87,88,
        106,107,109,111,112,114,170,179,182,183,184,218,233,234,239,282,310,311,312,313,314,315,317,318,319,320,384,400,412,413,414,416,417,418,419,420,
        456,457,458,459,487,488,489,783,916,917,918,919,920,921,922,923,927,928,929,930,931,932,933,935,937,938,940,997,
        1097,1581,1598,1685,1688,1689,1860,1861,2158,2159,2438,2459,2518,2519,
        3100,3101,3102,3103,3104,3105,3106,3107,3108,3109,3110,3112,3113,3114,3115,3116,3117,3118,3119,3120,
        3361,3364,3365,3519,3521,3522,3903,3904,3905,4495,5261,5545,5621,5622,5623,5624,
        91723,91724,91725,91732,91733,91736,91738,91740,91741,91743,91745,91751,91752,
        91758,91772,91775,92124,92479,94774,94792,94793,94863,94864,95998,96626,96627,
        97915,97916,97917,97918,97919,97920,97921,97922,97923,97924,97925,97977,97979,
        99127,99128,99129,99130,99131,99143,
    }
    local qGuideQidsCache = {}
    local qGuideCacheKey = ""
    local function QCollectGuideQids()
        local ps = _G.Polestar or _G.PolestarGuides
        local g = ps and (ps.CurrentGuide or (ps.GetCurrentGuide and select(2, pcall(ps.GetCurrentGuide, ps)))) or nil
        if type(g) ~= "table" or type(g.steps) ~= "table" then
            return qGuideQidsCache
        end
        local key = qTostring(g.id or g.name or #g.steps)
        if key == qGuideCacheKey and #qGuideQidsCache > 0 then
            return qGuideQidsCache
        end
        local out, dup = {}, {}
        for i = 1, #g.steps do
            local st = g.steps[i]
            if type(st) == "table" and type(st.goals) == "table" then
                for j = 1, #st.goals do
                    local gl = st.goals[j]
                    local qid = type(gl) == "table" and tonumber(gl.quest) or 0
                    if qid and qid > 0 and not dup[qid] then
                        dup[qid] = true
                        out[#out + 1] = qid
                    end
                end
            end
        end
        qGuideCacheKey = key
        qGuideQidsCache = out
        return out
    end
    local qSessionDone = {}
    local qFrameCode = 0
    local qDiagTag = ""
    local qLastPayload = ""
    local qLastPushAt = 0
    local qPending = false

    local function QIsReady(qid)
        if not (C_QuestLog and C_QuestLog.IsOnQuest and C_QuestLog.IsOnQuest(qid)) then
            return false
        end
        local ready = (C_QuestLog.ReadyForTurnIn and C_QuestLog.ReadyForTurnIn(qid))
            or (C_QuestLog.IsComplete and C_QuestLog.IsComplete(qid))
        if not ready then return false end
        if C_QuestLog.GetQuestObjectives then
            local ok, objs = pcall(C_QuestLog.GetQuestObjectives, qid)
            if ok and type(objs) == "table" then
                for i = 1, #objs do
                    local o = objs[i]
                    if o and (o.type == "item" or o.type == "monster") then
                        local cur = tonumber(o.numFulfilled) or 0
                        local req = tonumber(o.numRequired) or 0
                        if not o.finished and req > 0 and cur < req then
                            return false
                        end
                    end
                end
            end
        end
        return true
    end

    local function QBuildPayload()
        local activeParts = {}
        if C_QuestLog and C_QuestLog.GetNumQuestLogEntries and C_QuestLog.GetInfo then
            local okN, numEntries = pcall(C_QuestLog.GetNumQuestLogEntries)
            if okN and type(numEntries) == "number" then
                for i = 1, numEntries do
                    local okI, info = pcall(C_QuestLog.GetInfo, i)
                    if okI and type(info) == "table" and not info.isHeader and not info.isHidden then
                        local qid = tonumber(info.questID) or 0
                        if qid > 0 then
                            local doneFlag = QIsReady(qid) and "1" or "0"
                            local objParts = {}
                            if C_QuestLog.GetQuestObjectives then
                                local okO, objs = pcall(C_QuestLog.GetQuestObjectives, qid)
                                if okO and type(objs) == "table" then
                                    for j = 1, #objs do
                                        local o = objs[j]
                                        if o then
                                            local cur = tonumber(o.numFulfilled) or 0
                                            local req = tonumber(o.numRequired) or 0
                                            if req <= 0 then
                                                req = 1
                                                cur = o.finished and 1 or 0
                                            end
                                            objParts[#objParts + 1] = cur .. "/" .. req
                                        end
                                    end
                                end
                            end
                            if #objParts > 0 then
                                activeParts[#activeParts + 1] = qid .. "=" .. doneFlag .. ":" .. qTconcat(objParts, ",")
                            else
                                activeParts[#activeParts + 1] = qid .. "=" .. doneFlag
                            end
                        end
                    end
                end
            end
        end

        local compParts, seen = {}, {}
        if C_QuestLog and C_QuestLog.IsQuestFlaggedCompleted then
            local guideQids = QCollectGuideQids()
            for i = 1, #guideQids do
                local qid = guideQids[i]
                if not seen[qid] then
                    local okC, fl = pcall(C_QuestLog.IsQuestFlaggedCompleted, qid)
                    if okC and fl then
                        compParts[#compParts + 1] = qTostring(qid)
                        seen[qid] = true
                    end
                end
            end
            for i = 1, #TRACKED_QIDS do
                local qid = TRACKED_QIDS[i]
                if not seen[qid] then
                    local okC, fl = pcall(C_QuestLog.IsQuestFlaggedCompleted, qid)
                    if okC and fl then
                        compParts[#compParts + 1] = qTostring(qid)
                        seen[qid] = true
                    end
                end
            end
        end
        for qid, _ in pairs(qSessionDone) do
            if not seen[qid] then
                compParts[#compParts + 1] = qTostring(qid)
            end
        end
        local freeSlots, totalSlots, greyCount = 0, 0, 0
        local starterPart = ""
        if DataToColor.GetContainerNumSlots and DataToColor.GetContainerItemLink then
            for bag = 0, 4 do
                local okN, n = pcall(DataToColor.GetContainerNumSlots, bag)
                if okN and type(n) == "number" and n > 0 then
                    local bagOffset = totalSlots
                    totalSlots = totalSlots + n
                    for slot = 1, n do
                        local okL, link = pcall(DataToColor.GetContainerItemLink, bag, slot)
                        if okL and link then
                            local okI, _, _, quality = pcall(DataToColor.GetItemInfo, link)
                            if okI and quality == 0 then
                                greyCount = greyCount + 1
                            end
                            -- Detect unaccepted Quest-Starter item in bag (e.g. Gnawed Book #247834 -> #91741)
                            if starterPart == "" then
                                local qid, isAct = 0, false
                                if C_Container and C_Container.GetContainerItemQuestInfo then
                                    local okQ, qi = pcall(C_Container.GetContainerItemQuestInfo, bag, slot)
                                    if okQ and type(qi) == "table" then
                                        qid = tonumber(qi.questID) or 0
                                        isAct = qi.isActive == true
                                    end
                                elseif GetContainerItemQuestInfo then
                                    local okQ, _, q2, a2 = pcall(GetContainerItemQuestInfo, bag, slot)
                                    if okQ then qid = tonumber(q2) or 0; isAct = a2 == true end
                                end
                                if qid > 0 and not isAct then
                                    local alreadyOn = C_QuestLog and C_QuestLog.IsOnQuest and C_QuestLog.IsOnQuest(qid)
                                    local alreadyDone = C_QuestLog and C_QuestLog.IsQuestFlaggedCompleted and C_QuestLog.IsQuestFlaggedCompleted(qid)
                                    if not alreadyOn and not alreadyDone then
                                        local iid = tonumber(string.match(link, "item:(%d+)")) or 0
                                        local lin = bagOffset + slot
                                        starterPart = ";Q:" .. qTostring(bag) .. ":" .. qTostring(slot) .. ":" .. qTostring(iid) .. ":" .. qTostring(qid) .. ":" .. qTostring(lin)
                                    end
                                end
                            end
                        else
                            freeSlots = freeSlots + 1
                        end
                    end
                end
            end
        end
        -- Report total sellable excess items (grey + excess white) using SellJunk smart plan
        if type(DataToColor.CountSellableBagItems) == "function" then
            local okS, sc = pcall(DataToColor.CountSellableBagItems, DataToColor)
            if okS and type(sc) == "number" then
                greyCount = sc
            end
        end
        local brokenCount, lowDurCount = 0, 0
        if GetInventoryItemDurability then
            local durSlots = {1, 3, 5, 6, 7, 8, 9, 10, 16, 17, 18}
            for i = 1, #durSlots do
                local okD, cur, mx = pcall(GetInventoryItemDurability, durSlots[i])
                if okD and mx and mx > 0 then
                    if (cur or 0) <= 0 then
                        brokenCount = brokenCount + 1
                    elseif ((cur or 0) / mx) <= 0.25 then
                        lowDurCount = lowDurCount + 1
                    end
                end
            end
        end
        local bagPart = ";B:" .. qTostring(freeSlots) .. "/" .. qTostring(totalSlots)
            .. ":" .. qTostring(greyCount) .. ":" .. qTostring(brokenCount) .. ":" .. qTostring(lowDurCount)
        local trainPart = ";T:" .. qTostring(DataToColor.lastTrainSeq or 0)
            .. ":" .. qTostring(DataToColor.lastTrainLearned or 0)
            .. ":" .. qTostring(DataToColor.lastTrainNoMoney or 0)
        local envStr = DataToColor.foreverEnvSummary or ""
        local payload = "A:" .. qTconcat(activeParts, "|")
            .. ";C:" .. qTconcat(compParts, ",")
            .. ";F:" .. qTostring(qFrameCode)
            .. bagPart .. trainPart .. starterPart
            .. (qDiagTag ~= "" and (";D:" .. qDiagTag) or "")
            .. (envStr ~= "" and (";E:" .. envStr) or "")
        if #payload > 900 then payload = payload:sub(1, 900) end
        return payload
    end

    local function QPush(force)
        local ok, payload = pcall(QBuildPayload)
        if not ok or type(payload) ~= "string" or payload == "" then return end
        local now = GetTime and GetTime() or 0
        if not force and payload == qLastPayload and (now - qLastPushAt) < 3.5 then return end
        qLastPayload = payload
        qLastPushAt = now
        local cmd = (DataToColor.TextCommand and DataToColor.TextCommand.QuestState) or 8
        DataToColor:PushText(cmd, payload)
    end

    local function QSchedule(delaySec, force)
        if qPending and not force then return end
        qPending = true
        if C_Timer and C_Timer.After then
            C_Timer.After(delaySec or 0.25, function()
                qPending = false
                QPush(force)
            end)
        else
            qPending = false
            QPush(force)
        end
    end
    DataToColor._QSchedule = QSchedule

    local function QBestReward()
        local n = (GetNumQuestChoices and GetNumQuestChoices()) or 0
        if n <= 1 then return 1 end
        local bestIdx, bestScore = 1, -1
        for i = 1, n do
            local link = GetQuestItemLink and GetQuestItemLink("choice", i)
            if link then
                local eq = IsEquippableItem and IsEquippableItem(link)
                local _, _, _, _, _, _, _, _, _, _, price = GetItemInfo(link)
                local sc = (eq and 100000 or 0) + (tonumber(price) or 0)
                if sc > bestScore then bestScore = sc; bestIdx = i end
            end
        end
        return bestIdx
    end

    local function QAutoDialog(ev)
        if IsShiftKeyDown and IsShiftKeyDown() then return end
        if ev == "QUEST_COMPLETE" then
            if qFrameCode == 4 and GetQuestReward then
                local choices = (GetNumQuestChoices and GetNumQuestChoices()) or 0
                local pick = choices > 0 and QBestReward() or 0
                local ok = pcall(GetQuestReward, pick)
                qDiagTag = "cmp_" .. qTostring(pick) .. "_" .. (ok and "1" or "0")
                QSchedule(0.20, true)
            end
        elseif ev == "QUEST_PROGRESS" then
            if qFrameCode == 3 and IsQuestCompletable and CompleteQuest then
                local ok, can = pcall(IsQuestCompletable)
                qDiagTag = "prg_" .. (can and "1" or "0")
                if ok and can then pcall(CompleteQuest) end
                QSchedule(0.20, true)
            end
        elseif ev == "QUEST_DETAIL" then
            if qFrameCode == 2 then
                if QuestGetAutoAccept and QuestGetAutoAccept() and AcknowledgeAutoAcceptQuest then
                    pcall(AcknowledgeAutoAcceptQuest)
                    qDiagTag = "dtl_auto"
                elseif AcceptQuest then
                    local ok = pcall(AcceptQuest)
                    qDiagTag = "dtl_" .. (ok and "1" or "0")
                end
                QSchedule(0.20, true)
            end
        elseif ev == "QUEST_GREETING" then
            if qFrameCode == 1 then
                local na = (GetNumActiveQuests and GetNumActiveQuests()) or 0
                local nv = (GetNumAvailableQuests and GetNumAvailableQuests()) or 0
                qDiagTag = "grt_" .. na .. "_" .. nv
                for i = 1, na do
                    local _, isComp = GetActiveTitle(i)
                    local qid = GetActiveQuestID and GetActiveQuestID(i) or 0
                    if (isComp or (qid > 0 and QIsReady(qid))) and SelectActiveQuest then
                        pcall(SelectActiveQuest, i)
                        QSchedule(0.20, true)
                        return
                    end
                end
                if nv > 0 and SelectAvailableQuest then
                    pcall(SelectAvailableQuest, 1)
                end
                QSchedule(0.20, true)
            end
        elseif ev == "GOSSIP_SHOW" then
            if qFrameCode == 5 and C_GossipInfo then
                local act = (C_GossipInfo.GetActiveQuests and select(2, pcall(C_GossipInfo.GetActiveQuests))) or {}
                local av = (C_GossipInfo.GetAvailableQuests and select(2, pcall(C_GossipInfo.GetAvailableQuests))) or {}
                if type(act) ~= "table" then act = {} end
                if type(av) ~= "table" then av = {} end
                qDiagTag = "gos_a" .. #act .. "_v" .. #av
                if C_GossipInfo.SelectActiveQuest then
                    for i = 1, #act do
                        local q = act[i]
                        if q and q.questID and (q.isComplete or QIsReady(q.questID)) then
                            local ok = pcall(C_GossipInfo.SelectActiveQuest, q.questID)
                            qDiagTag = qDiagTag .. "_sa" .. qTostring(q.questID) .. "_" .. (ok and "1" or "0")
                            QSchedule(0.20, true)
                            return
                        end
                    end
                end
                if C_GossipInfo.SelectAvailableQuest and #av > 0 and av[1] and av[1].questID then
                    local ok = pcall(C_GossipInfo.SelectAvailableQuest, av[1].questID)
                    qDiagTag = qDiagTag .. "_sv" .. qTostring(av[1].questID) .. "_" .. (ok and "1" or "0")
                    QSchedule(0.20, true)
                    return
                end
                if C_GossipInfo.GetOptions and C_GossipInfo.SelectOption then
                    local okO, opts = pcall(C_GossipInfo.GetOptions)
                    if okO and type(opts) == "table" then
                        for i = 1, #opts do
                            local o = opts[i]
                            if o and o.gossipOptionID then
                                local icon = tonumber(o.icon) or 0
                                local otype = type(o.type) == "string" and o.type:lower() or ""
                                local oname = type(o.name) == "string" and o.name or ""
                                local onameL = oname:lower()
                                local isTrainer = (icon == 132058) or (otype == "trainer")
                                    or (oname:find("训练") ~= nil) or (onameL:find("train") ~= nil)
                                local isVendor = (icon == 132060) or (otype == "vendor")
                                    or (oname:find("货物") ~= nil) or (oname:find("商品") ~= nil)
                                    or (onameL:find("browse") ~= nil) or (onameL:find("goods") ~= nil)
                                if isTrainer or isVendor then
                                    local okS = pcall(C_GossipInfo.SelectOption, o.gossipOptionID)
                                    qDiagTag = qDiagTag .. "_" .. (isTrainer and "tr" or "vd") .. "_" .. (okS and "1" or "0")
                                    QSchedule(0.25, true)
                                    return
                                end
                            end
                        end
                    end
                end
                QSchedule(0.20, true)
            end
        end
    end

    local qf = CreateFrame("Frame", nil, UIParent)
    local qEvents = {
        "PLAYER_ENTERING_WORLD", "QUEST_LOG_UPDATE", "QUEST_ACCEPTED",
        "QUEST_TURNED_IN", "QUEST_REMOVED", "QUEST_GREETING", "QUEST_DETAIL",
        "QUEST_PROGRESS", "QUEST_COMPLETE", "QUEST_FINISHED", "GOSSIP_SHOW", "GOSSIP_CLOSED",
        "BAG_UPDATE_DELAYED", "UPDATE_INVENTORY_DURABILITY", "PLAYER_LEVEL_UP",
        "TRAINER_SHOW", "TRAINER_CLOSED", "MERCHANT_SHOW", "MERCHANT_CLOSED",
    }
    for i = 1, #qEvents do pcall(qf.RegisterEvent, qf, qEvents[i]) end
    qf:SetScript("OnEvent", function(_, ev, arg1)
        if ev == "QUEST_TURNED_IN" then
            local qid = tonumber(arg1) or 0
            if qid > 0 then qSessionDone[qid] = true end
            qFrameCode = 0
            QSchedule(0.20, true)
        elseif ev == "QUEST_GREETING" then
            qFrameCode = 1; QSchedule(0.15, true)
            if C_Timer and C_Timer.After then C_Timer.After(0.30, function() QAutoDialog(ev) end) end
        elseif ev == "QUEST_DETAIL" then
            qFrameCode = 2; QSchedule(0.15, true)
            if C_Timer and C_Timer.After then C_Timer.After(0.25, function() QAutoDialog(ev) end) end
        elseif ev == "QUEST_PROGRESS" then
            qFrameCode = 3; QSchedule(0.15, true)
            if C_Timer and C_Timer.After then C_Timer.After(0.25, function() QAutoDialog(ev) end) end
        elseif ev == "QUEST_COMPLETE" then
            qFrameCode = 4; QSchedule(0.15, true)
            if C_Timer and C_Timer.After then C_Timer.After(0.25, function() QAutoDialog(ev) end) end
        elseif ev == "GOSSIP_SHOW" then
            qFrameCode = 5; QSchedule(0.15, true)
            if C_Timer and C_Timer.After then C_Timer.After(0.30, function() QAutoDialog(ev) end) end
        elseif ev == "QUEST_FINISHED" or ev == "GOSSIP_CLOSED" or ev == "TRAINER_CLOSED" or ev == "MERCHANT_CLOSED" then
            qFrameCode = 0; QSchedule(0.30, true)
        elseif ev == "PLAYER_ENTERING_WORLD" then
            qFrameCode = 0; QSchedule(1.5, true)
        else
            QSchedule(0.30, false)
        end
    end)
    if C_Timer and C_Timer.NewTicker then
        C_Timer.NewTicker(4.5, function() QPush(true) end)
    end
    QSchedule(1.0, true)

    -- ============================================================================
    -- Zero-command live Polestar Engine & Nav bridge (reuses TextCommand.PolestarNav = 7)
    -- ============================================================================
    local psLastSig = ""
    local psLastStepKey = ""
    local psLastSpotsAt = 0
    local psLastPushAt = 0
    local psPending = false
    local psStarterChecked = false
    local psUiShownOnce = false

    local function PsEnsureUiVisible()
        if psUiShownOnce then return end
        local PS = _G and _G.Polestar
        if type(PS) ~= "table" then return end
        if type(PS.IsLoggedIn) == "function" and not PS.IsLoggedIn() then return end
        if type(PS.SetHidden) == "function" then
            pcall(PS.SetHidden, false)
        end
        if type(PS.Set) == "function" then
            pcall(PS.Set, "ui.shown", true)
            pcall(PS.Set, "nav.arrow", true)
        end
        if type(PS.UI) == "table" and type(PS.UI.GuideFrame) == "table" and type(PS.UI.GuideFrame.ApplyVisibility) == "function" then
            pcall(PS.UI.GuideFrame.ApplyVisibility)
        end
        psUiShownOnce = true
    end

    local function PsCollectGoalMobIds(guide, stepIdx, goal)
        local ids, seen = {}, {}
        local function addId(v)
            local n = tonumber(v)
            if n and n > 0 and not seen[n] then
                seen[n] = true
                ids[#ids + 1] = qTostring(n)
            end
        end
        local function scanGoal(g)
            if type(g) ~= "table" then return end
            local gt = g.t
            if gt ~= "kill" and gt ~= "collect" then return end
            addId(g.npc)
            if type(g.fromNpcs) == "table" then
                for i = 1, #g.fromNpcs do
                    local fn = g.fromNpcs[i]
                    if type(fn) == "table" then addId(fn.npc) end
                end
            end
        end
        scanGoal(goal)
        -- Also include sibling incomplete kill/collect goals in the same Polestar step
        if type(guide) == "table" and type(guide.steps) == "table" and stepIdx and stepIdx > 0 then
            local st = guide.steps[stepIdx]
            if type(st) == "table" and type(st.goals) == "table" then
                for i = 1, #st.goals do
                    local sg = st.goals[i]
                    if type(sg) == "table" and sg ~= goal and (sg.t == "kill" or sg.t == "collect") then
                        local sq = tonumber(sg.quest) or 0
                        if sq > 0 and C_QuestLog and C_QuestLog.IsOnQuest and C_QuestLog.IsOnQuest(sq) and not QIsReady(sq) then
                            scanGoal(sg)
                        end
                    end
                end
            end
        end
        return qTconcat(ids, "+")
    end

    local function PsEnsureMatchingStarterGuide()
        if psStarterChecked then return end
        local PS = _G and _G.Polestar
        if type(PS) ~= "table" or type(PS.Engine) ~= "table" or type(PS.Guides) ~= "table" then return end
        if type(PS.IsLoggedIn) == "function" and not PS.IsLoggedIn() then return end
        local E, G = PS.Engine, PS.Guides
        if type(E.GetGuide) ~= "function" or type(E.SetGuide) ~= "function" or type(G.Get) ~= "function" then return end
        local okG, guide = pcall(E.GetGuide)
        if not okG or type(guide) ~= "table" or type(guide.id) ~= "string" then return end
        local curMap = (C_Map and C_Map.GetBestMapForUnit and C_Map.GetBestMapForUnit("player")) or 0
        if curMap <= 0 then return end
        local lv = (UnitLevel and UnitLevel("player")) or 1
        local targetId = nil
        -- Auto-switch ONLY if a <=11 char is stuck on a starter guide for ANOTHER zone (e.g. dwarf/01-dun-morogh while standing in Elwynn 1429)
        if lv <= 11 and guide.id:find("/01%-") and (tonumber(guide.zone) or 0) ~= curMap then
            if curMap == 1429 then
                targetId = "forever/alliance/human/01-elwynn-forest"
            elseif type(E.StartingGuide) == "function" then
                local okS, sid = pcall(E.StartingGuide)
                if okS and type(sid) == "string" and sid ~= "" and sid ~= guide.id then
                    targetId = sid
                end
            end
        else
            psStarterChecked = true
            return
        end
        if targetId and G.Get(targetId) then
            local okSet, resSet = pcall(E.SetGuide, targetId)
            if okSet and resSet then
                psStarterChecked = true
            end
        end
    end

    local function PsFmt(v, dec)
        if type(v) ~= "number" or v ~= v or v == math.huge or v == -math.huge then return "" end
        if dec == 0 then return string.format("%.0f", v) end
        return string.format(dec == 2 and "%.2f" or "%.1f", v)
    end

    local function PsCleanId(s)
        if type(s) ~= "string" then return "" end
        s = s:gsub("[,|;\r\n]", "")
        if #s > 40 then s = s:sub(1, 40) end
        return s
    end

    local function PsPickNpcId(goal, wp)
        if type(goal) ~= "table" then return 0 end
        local direct = tonumber(goal.npc)
        if direct and direct > 0 then return direct end
        if type(goal.candidates) == "table" and #goal.candidates > 0 then
            local _, pClass = UnitClass and UnitClass("player")
            local bestNpc, bestD = 0, 1e9
            local wx = tonumber(wp and wp.x) or 0
            local wy = tonumber(wp and wp.y) or 0
            for i = 1, #goal.candidates do
                local c = goal.candidates[i]
                if type(c) == "table" and tonumber(c.npc) and tonumber(c.npc) > 0 then
                    local classOk = true
                    if type(c.classes) == "table" and #c.classes > 0 and pClass then
                        classOk = false
                        for j = 1, #c.classes do
                            if c.classes[j] == pClass then classOk = true; break end
                        end
                    end
                    if classOk then
                        local cx, cy = tonumber(c.x) or 0, tonumber(c.y) or 0
                        local d = (cx - wx) * (cx - wx) + (cy - wy) * (cy - wy)
                        if d < bestD then
                            bestD = d
                            bestNpc = tonumber(c.npc) or 0
                        end
                    end
                end
            end
            if bestNpc > 0 then return bestNpc end
        end
        return 0
    end

    local function PsBuildPayload()
        local PS = _G and _G.Polestar
        if type(PS) ~= "table" then return nil, nil end
        local E = PS.Engine
        local N = PS.Nav
        local C = PS.Compat
        if type(E) ~= "table" or type(N) ~= "table" then return nil, nil end

        local okG, guide = pcall(E.GetGuide)
        if not okG then guide = nil end
        local okW, wp = pcall(N.GetTarget)
        if not okW or type(wp) ~= "table" then
            local okW2, wp2 = pcall(E.GetWaypoint)
            if okW2 and type(wp2) == "table" then wp = wp2 else wp = nil end
        end
        local okLS, liveStep = pcall(E.GetLiveStep)
        local stepIdx = (wp and tonumber(wp.stepIndex)) or (okLS and tonumber(liveStep)) or 0
        local goalIdx = (wp and tonumber(wp.goalIndex)) or 0

        local goal = nil
        if type(guide) == "table" and type(guide.steps) == "table" and stepIdx > 0 then
            local st = guide.steps[stepIdx]
            if type(st) == "table" and type(st.goals) == "table" then
                if goalIdx > 0 then
                    goal = st.goals[goalIdx]
                else
                    for i = 1, #st.goals do
                        local g = st.goals[i]
                        if type(g) == "table" and g.t and g.t ~= "note" then
                            goal = g; goalIdx = i; break
                        end
                    end
                end
            end
        end

        local okTW, tC, tX, tY, tZ = pcall(N.GetTargetWorld)
        if not okTW or type(tC) ~= "number" or type(tX) ~= "number" or type(tY) ~= "number" then
            tC, tX, tY, tZ = -1, 0, 0, nil
        end

        local state, dist, dn, dw = "none", nil, nil, nil
        local okS, s1, s2, _, s4, s5 = pcall(N.Sample)
        if okS and type(s1) == "string" then
            state = s1
            if type(s2) == "number" then dist = s2 end
            if type(s4) == "number" and type(s5) == "number" then dn, dw = s4, s5 end
        end

        local ax, ay, fz = nil, nil, nil
        if type(C) == "table" and type(C.GetPlayerWorldPosition) == "function" then
            local okP, pc, px, py = pcall(C.GetPlayerWorldPosition)
            if okP and type(pc) == "number" and type(px) == "number" and type(py) == "number" then
                if dn and dw then
                    ax = px + dn
                    ay = py + dw
                end
                if type(N.walk) == "table" and type(N.walk.Floor) == "function" then
                    local okF, flz = pcall(N.walk.Floor, pc, px, py)
                    if okF and type(flz) == "number" then fz = flz end
                end
            end
        end

        local kind = (wp and type(wp.kind) == "string" and wp.kind ~= "" and wp.kind)
            or (goal and type(goal.t) == "string" and goal.t) or "none"
        local questId = tonumber((wp and wp.quest) or (goal and goal.quest)) or 0
        local npcId = PsPickNpcId(goal, wp)
        local itemId = tonumber(goal and goal.item) or 0
        local objIdx = tonumber(goal and goal.oi) or 1
        local objectId = tonumber(goal and goal.object) or 0
        local area = tonumber((wp and wp.area) or (goal and goal.area)) or 0
        local guideId = PsCleanId(type(guide) == "table" and guide.id or "")

        local mapId = tonumber((wp and wp.map) or (goal and goal.map)) or 0
        local mapX = tonumber((wp and wp.x) or (goal and goal.x)) or 0
        local mapY = tonumber((wp and wp.y) or (goal and goal.y)) or 0
        if wp and type(N.LiveCoords) == "function" then
            local okLC, lm, lx, ly = pcall(N.LiveCoords, wp)
            if okLC and type(lm) == "number" and type(lx) == "number" and type(ly) == "number" then
                mapId, mapX, mapY = lm, lx, ly
            end
        end

        -- Collect up to 8 live patrol spots on step change, forced push, or every 12s
        local nowPs = GetTime and GetTime() or 0
        local stepKey = guideId .. ":" .. qTostring(stepIdx) .. ":" .. qTostring(goalIdx)
        local includeSpots = (stepKey ~= psLastStepKey) or ((nowPs - psLastSpotsAt) >= 12.0)
        local spotsStr = ""
        local rawSpots = (wp and type(wp.spots) == "table" and wp.spots) or (goal and type(goal.spots) == "table" and goal.spots)
        if includeSpots and type(rawSpots) == "table" and #rawSpots > 1 and (kind == "kill" or kind == "collect" or kind == "grind") then
            local spParts = {}
            local fFlag = (wp and wp.f) or (goal and goal.f)
            local stepN = math.max(1, math.floor(#rawSpots / 8))
            for i = 1, #rawSpots, stepN do
                if #spParts >= 8 then break end
                local sp = rawSpots[i]
                if type(sp) == "table" and type(sp.x) == "number" and type(sp.y) == "number" then
                    local sx, sy = sp.x, sp.y
                    if fFlag and mapId > 0 and type(N.LiveCoords) == "function" then
                        local okSL, _, lx, ly = pcall(N.LiveCoords, { map = mapId, x = sx, y = sy, f = fFlag })
                        if okSL and type(lx) == "number" and type(ly) == "number" then sx, sy = lx, ly end
                    end
                    spParts[#spParts + 1] = PsFmt(sx, 1) .. ":" .. PsFmt(sy, 1)
                end
            end
            spotsStr = qTconcat(spParts, ";")
            psLastStepKey = stepKey
            psLastSpotsAt = nowPs
        elseif includeSpots then
            psLastStepKey = stepKey
            psLastSpotsAt = nowPs
        end

        local navPart = qTconcat({
            qTostring(tC), PsFmt(tX, 1), PsFmt(tY, 1), PsFmt(tZ, 1),
            PsFmt(ax, 1), PsFmt(ay, 1), PsFmt(fz, 1), PsFmt(dist, 1),
        }, ",")
        local mobIdsStr = (kind == "kill" or kind == "collect") and PsCollectGoalMobIds(guide, stepIdx, goal) or ""
        local metaPart = qTconcat({
            PsCleanId(kind), qTostring(questId), qTostring(npcId), qTostring(itemId),
            qTostring(stepIdx), qTostring(goalIdx), qTostring(mapId),
            PsFmt(mapX, 2), PsFmt(mapY, 2), PsFmt(area, 1),
            PsCleanId(state), guideId, qTostring(objIdx), qTostring(objectId), mobIdsStr,
        }, ",")
        local payload = navPart .. "|" .. metaPart .. (spotsStr ~= "" and ("|" .. spotsStr) or "")
        if #payload > 480 then payload = payload:sub(1, 480) end

        local sig = qTostring(tC) .. "," .. PsFmt(tX, 0) .. "," .. PsFmt(tY, 0) .. "|" .. metaPart
        return payload, sig
    end

    local function PsPush(force)
        pcall(PsEnsureUiVisible)
        pcall(PsEnsureMatchingStarterGuide)
        local ok, payload, sig = pcall(PsBuildPayload)
        if not ok or type(payload) ~= "string" or payload == "" then return end
        local now = GetTime and GetTime() or 0
        if not force then
            if sig == psLastSig and (now - psLastPushAt) < 4.5 then return end
            if (now - psLastPushAt) < 0.7 then return end
        end
        psLastSig = sig or ""
        psLastPushAt = now
        local cmd = (DataToColor.TextCommand and DataToColor.TextCommand.PolestarNav) or 7
        DataToColor:PushText(cmd, payload)
    end

    local function PsSchedule(delaySec, force)
        if psPending and not force then return end
        psPending = true
        if C_Timer and C_Timer.After then
            C_Timer.After(delaySec or 0.35, function()
                psPending = false
                PsPush(force)
            end)
        else
            psPending = false
            PsPush(force)
        end
    end

    local prevOnEvent = qf:GetScript("OnEvent")
    qf:SetScript("OnEvent", function(self, ev, arg1)
        if prevOnEvent then prevOnEvent(self, ev, arg1) end
        if ev == "QUEST_TURNED_IN" or ev == "QUEST_ACCEPTED" or ev == "QUEST_LOG_UPDATE" or ev == "BAG_UPDATE_DELAYED" or ev == "PLAYER_ENTERING_WORLD" then
            PsSchedule(ev == "PLAYER_ENTERING_WORLD" and 2.2 or 0.25, ev ~= "BAG_UPDATE_DELAYED")
        end
    end)
    if C_Timer and C_Timer.NewTicker then
        C_Timer.NewTicker(2.0, function() PsPush(false) end)
    end
    PsSchedule(2.0, true)
end
