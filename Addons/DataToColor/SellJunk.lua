local Load = select(2, ...)
local DataToColor = unpack(Load)

if not DataToColor.DATA_CONFIG.AUTO_SELL_GREY_ITEMS then
    return
end

local CreateFrame = CreateFrame
local UIParent = UIParent
local C_Timer = C_Timer

local MerchantFrame = MerchantFrame
local UseContainerItem = DataToColor.UseContainerItem

local GetContainerItemInfo = DataToColor.GetContainerItemInfo
local GetContainerNumSlots = DataToColor.GetContainerNumSlots
local GetContainerItemLink = DataToColor.GetContainerItemLink
local GetItemInfo = DataToColor.GetItemInfo
local GetCoinTextureString = GetCoinTextureString

local MERCHANT_SELLING = 9999997
local MERCHANT_SELLING_FINISHED = 9999996

local mFrame = CreateFrame("Frame", nil, UIParent)
mFrame:RegisterEvent("MERCHANT_SHOW")
mFrame:RegisterEvent("MERCHANT_CLOSED")
mFrame:RegisterEvent("CONFIRM_BINDER")

local mIterationCount, mIterationInterval, mTotalPrice = 500, 0.2, 0
local mSellJunkTicker, mBagID, mBagSlot
local mSelling = false
local mKeptUpgradeLinks = {}

local REPAIR_PRIORITY_SLOTS = {16, 17, 5, 7, 8, 10, 6, 9, 1, 3, 18}
local PROTECTED_TOOL_IDS = {
    [6948] = true,  -- Hearthstone
    [7005] = true,  -- Skinning Knife (剥皮小刀)
    [2901] = true,  -- Mining Pick (矿工锄)
    [5956] = true,  -- Blacksmith Hammer (铁匠锤)
    [6256] = true,  -- Fishing Pole (鱼竿)
    [118]  = true,  -- Minor Healing Potion (初级治疗药水)
    [858]  = true,  -- Lesser Healing Potion (次级治疗药水)
    [929]  = true,  -- Healing Potion (治疗药水)
    [1710] = true,  -- Greater Healing Potion (强效治疗药水)
    [3928] = true,  -- Superior Healing Potion (超强治疗药水)
    [13446]= true,  -- Major Healing Potion (特效治疗药水)
}
local SKINNING_SPELL_IDS = { 8613, 8617, 8618, 10768 }
local MINING_SPELL_IDS = { 2575, 2576, 3564, 10248, 2580 }
local mMerchantOpen = false

local function IsMerchantOpen()
    return mMerchantOpen or (DataToColor.merchantOpen == true) or (MerchantFrame and MerchantFrame:IsShown()) or false
end

local function PlayerKnowsProfession(spellIds, keywords)
    if type(IsPlayerSpell) == "function" then
        for _, sid in ipairs(spellIds) do
            local ok, known = pcall(IsPlayerSpell, sid)
            if ok and known then return true end
        end
    end
    if type(GetNumSkillLines) == "function" and type(GetSkillLineInfo) == "function" then
        local okN, n = pcall(GetNumSkillLines)
        if okN and type(n) == "number" then
            for i = 1, n do
                local okS, name, isHeader = pcall(GetSkillLineInfo, i)
                if okS and not isHeader and type(name) == "string" then
                    for _, kw in ipairs(keywords) do
                        if name == kw or name:find(kw, 1, true) then
                            return true
                        end
                    end
                end
            end
        end
    end
    return false
end

local function PlayerKnowsSkinning()
    return PlayerKnowsProfession(SKINNING_SPELL_IDS, { "剥皮", "剝皮", "Skinning" })
end

local function PlayerKnowsMining()
    return PlayerKnowsProfession(MINING_SPELL_IDS, { "采矿", "採礦", "Mining" })
end

local function TryAutoBuyItemById(targetItemId, label)
    if not IsMerchantOpen() then return false end
    local cnt = (type(GetItemCount) == "function" and (GetItemCount(targetItemId, true) or 0)) or 0
    if cnt > 0 then return false end
    if type(GetMerchantNumItems) ~= "function" or type(GetMerchantItemLink) ~= "function" or type(BuyMerchantItem) ~= "function" then
        return false
    end
    local num = GetMerchantNumItems() or 0
    local money = (type(GetMoney) == "function" and GetMoney()) or 0
    for i = 1, num do
        local link = GetMerchantItemLink(i)
        if link then
            local iid = tonumber(string.match(link, "item:(%d+)")) or 0
            if iid == targetItemId then
                local _, _, price = GetMerchantItemInfo(i)
                if (price or 0) <= money then
                    pcall(BuyMerchantItem, i, 1)
                    DataToColor:Print("AutoBuy: " .. label .. " (" .. tostring(targetItemId) .. ") for " .. tostring(price or 0) .. "c")
                    return true
                end
            end
        end
    end
    return false
end

local function TryAutoBuyProfessionTools()
    local bought = false
    if PlayerKnowsSkinning() then
        if TryAutoBuyItemById(7005, "Skinning Knife") then bought = true end
    end
    if PlayerKnowsMining() then
        if TryAutoBuyItemById(2901, "Mining Pick") then bought = true end
    end
    return bought
end

local function TryAutoRepair()
    if IsShiftKeyDown and IsShiftKeyDown() then
        return false
    end
    if not IsMerchantOpen() then
        return false
    end
    if type(CanMerchantRepair) == "function" and CanMerchantRepair() and type(GetRepairAllCost) == "function" then
        local ok, repairCost, canRepair = pcall(GetRepairAllCost)
        local money = (type(GetMoney) == "function" and GetMoney()) or 0
        if ok and canRepair and repairCost and repairCost > 0 then
            if repairCost <= money and type(RepairAllItems) == "function" then
                pcall(RepairAllItems)
                DataToColor:Print("AutoRepair: " .. (GetCoinTextureString and GetCoinTextureString(repairCost) or (repairCost .. "c")))
                return true
            elseif money > 0 and type(ShowRepairCursor) == "function" and type(InRepairMode) == "function" and type(PickupInventoryItem) == "function" then
                -- Partial repair when copper < full repair cost: repair weapon & primary armor piece by piece!
                local repaired = 0
                for _, slot in ipairs(REPAIR_PRIORITY_SLOTS) do
                    local curDur, maxDur = 0, 0
                    if type(GetInventoryItemDurability) == "function" then
                        local dok, c, m = pcall(GetInventoryItemDurability, slot)
                        if dok and c and m then curDur, maxDur = c, m end
                    end
                    if maxDur > 0 and curDur < maxDur then
                        pcall(ShowRepairCursor)
                        if InRepairMode() then
                            local mBefore = (type(GetMoney) == "function" and GetMoney()) or 0
                            pcall(PickupInventoryItem, slot)
                            local mAfter = (type(GetMoney) == "function" and GetMoney()) or 0
                            if mAfter < mBefore then
                                repaired = repaired + 1
                            end
                        end
                    end
                end
                if type(HideRepairCursor) == "function" then pcall(HideRepairCursor) end
                if type(ClearCursor) == "function" then pcall(ClearCursor) end
                if repaired > 0 then
                    DataToColor:Print("AutoRepair(partial): repaired " .. tostring(repaired) .. " slot(s)")
                    return true
                end
            end
        end
    end
    return false
end

mFrame:SetScript("OnEvent", function(self, event)
    if event == "CONFIRM_BINDER" then
        if type(ConfirmBinder) == "function" then
            pcall(ConfirmBinder)
            DataToColor:Print("AutoBind: confirmed Hearthstone home")
        end
        return
    elseif event == "MERCHANT_SHOW" then
        mMerchantOpen = true
        DataToColor.merchantOpen = true
        mTotalPrice, mBagID, mBagSlot = 0, -1, -1
        mKeptUpgradeLinks = {}

        TryAutoRepair()
        TryAutoBuyProfessionTools()
        C_Timer.After(0.20, TryAutoRepair)
        C_Timer.After(0.35, TryAutoBuyProfessionTools)

        if mSellJunkTicker then mSellJunkTicker:Cancel() end
        mSellJunkTicker = C_Timer.NewTicker(mIterationInterval, SellJunkFunc, mIterationCount)
        mFrame:RegisterEvent("ITEM_LOCKED")
        mFrame:RegisterEvent("ITEM_UNLOCKED")
    elseif event == "ITEM_LOCKED" then
        mFrame:UnregisterEvent("ITEM_LOCKED")
    elseif event == "ITEM_UNLOCKED" then
        mFrame:UnregisterEvent("ITEM_UNLOCKED")
        if mBagID and mBagSlot and mBagID ~= -1 and mBagSlot ~= -1 then
            local texture, count, locked = GetContainerItemInfo(mBagID, mBagSlot)
            if count and not locked then
                StopSelling()
            end
        end
    elseif event == "MERCHANT_CLOSED" then
        mMerchantOpen = false
        DataToColor.merchantOpen = false
        StopSelling()
    end
end)

function StopSelling()
    if mSellJunkTicker then mSellJunkTicker:Cancel() end
    mFrame:UnregisterEvent("ITEM_LOCKED")
    mFrame:UnregisterEvent("ITEM_UNLOCKED")

    -- Retry AutoRepair AFTER selling grey items (fixes 0-copper + grey-drops + broken-gear deadlock!)
    if IsMerchantOpen() then
        TryAutoRepair()
        C_Timer.After(0.25, TryAutoRepair)
    end

    if mSelling then
        mSelling = false
        DataToColor.gossipQueue:push(MERCHANT_SELLING_FINISHED)
    end
end

local function GetQuestInfoCompat(bagID, bagSlot)
    if C_Container and type(C_Container.GetContainerItemQuestInfo) == "function" then
        local ok, info = pcall(C_Container.GetContainerItemQuestInfo, bagID, bagSlot)
        if ok and type(info) == "table" then
            return info.isQuestItem == true, tonumber(info.questID) or 0, info.isActive == true
        end
    elseif type(GetContainerItemQuestInfo) == "function" then
        local ok, isQ, qid, isAct = pcall(GetContainerItemQuestInfo, bagID, bagSlot)
        if ok then
            return isQ == true, tonumber(qid) or 0, isAct == true
        end
    end
    return false, 0, false
end

local function CollectActiveQuestObjectiveTexts()
    local texts = {}
    if C_QuestLog and C_QuestLog.GetNumQuestLogEntries and C_QuestLog.GetInfo and C_QuestLog.GetQuestObjectives then
        local okN, num = pcall(C_QuestLog.GetNumQuestLogEntries)
        if okN and type(num) == "number" then
            for i = 1, num do
                local okI, info = pcall(C_QuestLog.GetInfo, i)
                if okI and type(info) == "table" and not info.isHeader and info.questID then
                    local okO, objs = pcall(C_QuestLog.GetQuestObjectives, info.questID)
                    if okO and type(objs) == "table" then
                        for j = 1, #objs do
                            local o = objs[j]
                            if o and type(o.text) == "string" and o.text ~= "" then
                                texts[#texts + 1] = o.text
                            end
                        end
                    end
                end
            end
        end
    end
    return texts
end

local function IsNameUsedByActiveQuest(itemName, objTexts)
    if type(itemName) ~= "string" or itemName == "" or not objTexts then return false end
    for i = 1, #objTexts do
        if string.find(objTexts[i], itemName, 1, true) then
            return true
        end
    end
    return false
end

local function IsLikelyFoodConsumable(itemName, classID, subClassID)
    if classID ~= 0 then return false end
    -- In Classic/Forever: classID 0 subClass 5 = Food & Drink (or subClass 0 generic consumable in older era)
    if subClassID ~= 5 and subClassID ~= 0 then return false end
    local nm = tostring(itemName or "")
    local nmL = nm:lower()
    -- Skip pure mana drinks for Warrior; keep solid food (面包/肉/干粮/苹果/奶酪/鱼/蘑菇/jerky/bread/meat/cheese/apple)
    if nm:find("泉水") or nm:find("牛奶") or nm:find("清水") or nm:find("果汁") or nm:find("药水")
        or nmL:find("water") or nmL:find("milk") or nmL:find("potion") or nmL:find("scroll") or nm:find("卷轴") then
        return false
    end
    return true
end

local function IsSkinningOrMiningMaterial(itemName, rarity, classID, subClassID)
    -- Only protect White+ (rarity >= 1); grey junk (rarity == 0) is still sold.
    if (rarity or 0) < 1 then return false end
    -- WoW Classic Trade Goods (classID == 7):
    --   subClassID 6 = Leather/Hide/Scale (剥皮产物)
    --   subClassID 7 = Metal & Stone (采矿产物：矿石、石头、锭)
    --   subClassID 4 = Jewelcrafting/Gems (采矿伴生宝石：孔雀石、虎眼石、暗影石等)
    if classID == 7 and (subClassID == 6 or subClassID == 7 or subClassID == 4) then
        return true
    end
    local nm = tostring(itemName or "")
    if nm == "" then return false end
    if classID == 7 or classID == nil then
        local nmL = nm:lower()
        if nm:find("皮", 1, true) or nm:find("毛皮", 1, true) or nm:find("鳞片", 1, true) or nm:find("鱗片", 1, true)
            or nm:find("矿石", 1, true) or nm:find("礦石", 1, true) or nm:find("石头", 1, true) or nm:find("石頭", 1, true)
            or nm:find("铜锭", 1, true) or nm:find("锡锭", 1, true) or nm:find("银锭", 1, true) or nm:find("铁锭", 1, true) or nm:find("金锭", 1, true) or nm:find("秘银锭", 1, true) or nm:find("瑟银锭", 1, true)
            or nm:find("孔雀石", 1, true) or nm:find("虎眼石", 1, true) or nm:find("暗影石", 1, true) or nm:find("绿玛瑙", 1, true) or nm:find("黄水晶", 1, true) or nm:find("青绿石", 1, true)
            or nmL:find("leather", 1, true) or nmL:find("hide", 1, true) or nmL:find("scale", 1, true)
            or nmL:find(" ore", 1, true) or nmL:find(" stone", 1, true) or nmL:find(" bar", 1, true) then
            return true
        end
    end
    return false
end

-- Build smart sell plan (fafa 2026-11-30):
-- Keep: Hearthstone (6948), Quest & Quest-Starter items, active quest collect items,
--       Green/Blue/Purple+ (rarity >= 2), better equippable gear, upgrade bags,
--       and 1 best stack of solid Food. Sell all remaining Grey (0) & excess White (1) items.
function DataToColor:BuildSellPlan()
    local objTexts = CollectActiveQuestObjectiveTexts()
    local bestFoodKey, bestFoodScore = nil, -1
    local candidates = {}

    for bagID = 0, 4 do
        local slots = GetContainerNumSlots(bagID) or 0
        for bagSlot = 1, slots do
            local itemLink = GetContainerItemLink(bagID, bagSlot)
            if itemLink then
                local itemName, _, rarity, ilvl, reqLvl, _, _, _, eqLoc, _, itemPrice, classID, subClassID = GetItemInfo(itemLink)
                local _, itemCount = GetContainerItemInfo(bagID, bagSlot)
                local itemId = tonumber(string.match(itemLink, "item:(%d+)")) or 0
                local isQuestItem, starterQid = GetQuestInfoCompat(bagID, bagSlot)
                local key = bagID * 100 + bagSlot

                -- Track 1 best food stack to keep
                if rarity and rarity <= 1 and IsLikelyFoodConsumable(itemName, classID, subClassID)
                    and not isQuestItem and starterQid == 0 and not IsNameUsedByActiveQuest(itemName, objTexts) then
                    local fScore = (reqLvl or 0) * 1000 + (ilvl or 0) * 20 + (itemCount or 1)
                    if fScore > bestFoodScore then
                        bestFoodScore = fScore
                        bestFoodKey = key
                    end
                end

                candidates[#candidates + 1] = {
                    bag = bagID, slot = bagSlot, key = key, link = itemLink,
                    name = itemName, id = itemId, rarity = rarity, price = itemPrice or 0,
                    count = itemCount or 1, classID = classID, subClassID = subClassID,
                    isQuest = isQuestItem or (starterQid > 0) or (classID == 12) or IsNameUsedByActiveQuest(itemName, objTexts),
                }
            end
        end
    end

    local sellMap = {}
    local sellCount = 0
    for i = 1, #candidates do
        local c = candidates[i]
        local keep = false
        if c.price <= 0 then
            keep = true
        elseif PROTECTED_TOOL_IDS[c.id] or (type(c.name) == "string" and (c.name:find("剥皮小刀") or c.name:find("Skinning Knife") or c.name:find("矿工锄") or c.name:find("礦工鋤") or c.name:find("Mining Pick") or c.name:find("铁匠锤") or c.name:find("鱼竿") or c.name:find("治疗药水") or c.name:lower():find("healing potion"))) then
            keep = true -- Hearthstone, Profession Tools & Healing Potions (never sell!)
        elseif c.isQuest then
            keep = true -- Quest or Quest-starter item
        elseif IsSkinningOrMiningMaterial(c.name, c.rarity, c.classID, c.subClassID) then
            keep = true -- Skinning & Mining materials (keep for user!)
        elseif c.rarity == nil or c.rarity >= 2 then
            keep = true -- Keep Green/Blue/Purple+ (iron rule: never sell Blue/Purple+)
        elseif c.key == bestFoodKey then
            keep = true -- Keep 1 best stack of food
        elseif c.classID == 1 then
            keep = true -- Keep bags so AutoEquip can equip larger containers
        elseif type(DataToColor.IsBagItemUpgrade) == "function" and DataToColor:IsBagItemUpgrade(c.bag, c.slot, c.link) then
            keep = true
            if not mKeptUpgradeLinks[c.link] then
                mKeptUpgradeLinks[c.link] = true
                DataToColor:Print("SellJunk: kept better gear " .. c.link)
            end
        end
        if not keep then
            sellMap[c.key] = c
            sellCount = sellCount + 1
        end
    end
    return sellMap, sellCount
end

function DataToColor:CountSellableBagItems()
    local _, cnt = DataToColor:BuildSellPlan()
    return cnt
end

function SellJunkFunc()
    if IsShiftKeyDown and IsShiftKeyDown() then
        StopSelling()
        return
    end

    local sellMap = DataToColor:BuildSellPlan()
    local soldCount = 0

    for bagID = 0, 4 do
        for bagSlot = 1, GetContainerNumSlots(bagID) do
            local c = sellMap[bagID * 100 + bagSlot]
            if c then
                if not IsMerchantOpen() then
                    DataToColor:Print("Unable to sell. Merchant Frame is closed!")
                    StopSelling()
                    return
                end

                soldCount = soldCount + 1
                UseContainerItem(bagID, bagSlot)

                if not mSelling then
                    mSelling = true
                    DataToColor.gossipQueue:push(MERCHANT_SELLING)
                end

                if mSellJunkTicker._remainingIterations == mIterationCount then
                    mTotalPrice = mTotalPrice + (c.price * (c.count or 1))
                    if soldCount == 1 then
                        mBagID, mBagSlot = bagID, bagSlot
                    end
                end
            end
        end
    end

    -- Stop selling if no items were sold for this iteration or iteration limit was reached
    if soldCount == 0 or mSellJunkTicker and mSellJunkTicker._remainingIterations == 1 then
        StopSelling()
        if mTotalPrice > 0 then
            DataToColor:Print("Total Price for all items: " .. GetCoinTextureString(mTotalPrice))
        end
    end
end

-------------------------------------------------------------------------------
-- Pure event-driven AutoQuest (zero /run chat commands, Shift or combat pauses).
-- Delays 0.18s so ForeverRecorder captures raw quest/NPC records first.
-------------------------------------------------------------------------------
do
    if DataToColor_AutoQuest == nil then DataToColor_AutoQuest = true end
    local aqFrame = CreateFrame("Frame", nil, UIParent)
    local lastGossipAct = 0
    local EQUIP_SLOT = {
        INVTYPE_HEAD = 1, INVTYPE_NECK = 2, INVTYPE_SHOULDER = 3,
        INVTYPE_CHEST = 5, INVTYPE_ROBE = 5, INVTYPE_WAIST = 6,
        INVTYPE_LEGS = 7, INVTYPE_FEET = 8, INVTYPE_WRIST = 9,
        INVTYPE_HAND = 10, INVTYPE_FINGER = 11, INVTYPE_TRINKET = 13,
        INVTYPE_CLOAK = 15, INVTYPE_WEAPON = 16, INVTYPE_WEAPONMAINHAND = 16,
        INVTYPE_2HWEAPON = 16, INVTYPE_SHIELD = 17, INVTYPE_HOLDABLE = 17,
        INVTYPE_RANGED = 18,
    }

    local function aqAllowed()
        if not DataToColor_AutoQuest then return false end
        if InCombatLockdown and InCombatLockdown() then return false end
        if IsShiftKeyDown and IsShiftKeyDown() then return false end
        return true
    end

    local function aqItemData(linkOrId)
        if not linkOrId then return nil end
        local fn = (C_Item and C_Item.GetItemInfo) or GetItemInfo
        if type(fn) ~= "function" then return nil end
        local ok, _, _, q, ilvl, req, _, _, _, eq, _, price, classID, subClassID = pcall(fn, linkOrId)
        if not ok then return nil end
        return q, ilvl, req, eq, price, classID, subClassID
    end

    local function aqCanWear(linkOrId, classID, subClassID, pLvl)
        local eqFn = (C_Item and C_Item.IsEquippableItem) or IsEquippableItem
        if type(eqFn) == "function" then
            local ok, eq = pcall(eqFn, linkOrId)
            if not ok or not eq then return false end
        end
        if classID == 4 then
            local cls = DataToColor.C and DataToColor.C.CHARACTER_CLASS
            local sub = subClassID or 0
            if sub == 4 and not ((cls == "WARRIOR" or cls == "PALADIN") and pLvl >= 40) then return false end
            if sub == 3 and not ((cls == "WARRIOR" or cls == "PALADIN") or ((cls == "HUNTER" or cls == "SHAMAN") and pLvl >= 40)) then return false end
            if sub == 2 and (cls == "MAGE" or cls == "PRIEST" or cls == "WARLOCK") then return false end
            if sub == 6 and not (cls == "WARRIOR" or cls == "PALADIN" or cls == "SHAMAN") then return false end
        end
        return true
    end

    local function aqPickBestReward()
        local n = (type(GetNumQuestChoices) == "function" and GetNumQuestChoices()) or 0
        if n <= 1 then return 1 end
        local pLvl = (type(UnitLevel) == "function" and UnitLevel("player")) or 1
        local mhId = type(GetInventoryItemID) == "function" and GetInventoryItemID("player", 16)
        local has2H = false
        if mhId then
            local _, _, _, mhEq = aqItemData(mhId)
            has2H = (mhEq == "INVTYPE_2HWEAPON")
        end
        local bestUpIdx, bestGain, bestPriceIdx, bestPrice = 1, 0, 1, -1
        for i = 1, n do
            local link = type(GetQuestItemLink) == "function" and GetQuestItemLink("choice", i)
            if link then
                local q, ilvl, req, eq, price, classID, subClassID = aqItemData(link)
                price = price or 0
                if price > bestPrice then bestPrice, bestPriceIdx = price, i end
                local slot = eq and EQUIP_SLOT[eq]
                if slot and not (slot == 17 and has2H) and aqCanWear(link, classID, subClassID, pLvl) and ((req or 0) <= pLvl) then
                    local curLink = type(GetInventoryItemLink) == "function" and GetInventoryItemLink("player", slot)
                    local gain
                    if type(DataToColor.GetItemScore) == "function" then
                        local candS = DataToColor:GetItemScore(link) or 0
                        local curS = curLink and (DataToColor:GetItemScore(curLink) or -1) or -1
                        gain = candS - curS
                    else
                        local curId = type(GetInventoryItemID) == "function" and GetInventoryItemID("player", slot)
                        local cq, cilvl
                        if curId then cq, cilvl = aqItemData(curId) end
                        local curScore = (cq ~= nil or cilvl ~= nil) and ((cq or 0) * 25 + (cilvl or 0) * 10) or -1
                        gain = ((q or 0) * 25 + (ilvl or 0) * 10) - curScore
                    end
                    if gain > bestGain then bestGain, bestUpIdx = gain, i end
                end
            end
        end
        return (bestGain > 0) and bestUpIdx or bestPriceIdx
    end

    for _, ev in ipairs({
        "GOSSIP_SHOW", "QUEST_GREETING", "QUEST_DETAIL",
        "QUEST_ACCEPT_CONFIRM", "QUEST_PROGRESS", "QUEST_COMPLETE",
    }) do
        pcall(aqFrame.RegisterEvent, aqFrame, ev)
    end

    aqFrame:SetScript("OnEvent", function(_, event)
        if not aqAllowed() then return end
        local delay = (event == "QUEST_COMPLETE") and 0.20 or 0.18
        C_Timer.After(delay, function()
            if not aqAllowed() then return end
            if event == "GOSSIP_SHOW" then
                if not GossipFrame or not GossipFrame:IsShown() then return end
                local now = GetTime()
                if now - lastGossipAct < 0.14 then return end
                if C_GossipInfo and C_GossipInfo.GetActiveQuests then
                    local ok, act = pcall(C_GossipInfo.GetActiveQuests)
                    if ok and type(act) == "table" then
                        for _, q in ipairs(act) do
                            if q and q.isComplete and q.questID then
                                lastGossipAct = now
                                pcall(C_GossipInfo.SelectActiveQuest, q.questID)
                                return
                            end
                        end
                    end
                end
                if C_GossipInfo and C_GossipInfo.GetAvailableQuests then
                    local ok, avail = pcall(C_GossipInfo.GetAvailableQuests)
                    if ok and type(avail) == "table" then
                        local pLvl = (type(UnitLevel) == "function" and UnitLevel("player")) or 1
                        for _, q in ipairs(avail) do
                            if q and q.questID and (not q.repeatable) and (not q.isTrivial or pLvl <= 10) then
                                lastGossipAct = now
                                pcall(C_GossipInfo.SelectAvailableQuest, q.questID)
                                return
                            end
                        end
                    end
                end
                if DataToColor_AutoTrain ~= false and C_GossipInfo and C_GossipInfo.GetOptions then
                    local ok, opts = pcall(C_GossipInfo.GetOptions)
                    if ok and type(opts) == "table" then
                        for _, opt in ipairs(opts) do
                            if opt and opt.gossipOptionID then
                                local nm = tostring(opt.name or "")
                                local tp = tostring(opt.type or ""):lower()
                                if opt.icon == 132058 or tp == "trainer" or nm:find("训练") or nm:lower():find("train") then
                                    lastGossipAct = now
                                    pcall(C_GossipInfo.SelectOption, opt.gossipOptionID)
                                    return
                                end
                            end
                        end
                        local curBind = (type(GetBindLocation) == "function" and tostring(GetBindLocation() or "")) or ""
                        local curSub = (type(GetSubZoneText) == "function" and tostring(GetSubZoneText() or "")) or ""
                        local curZone = (type(GetZoneText) == "function" and tostring(GetZoneText() or "")) or ""
                        local needBind = (curBind == "") or (curSub ~= "" and curBind ~= curSub and curBind ~= curZone)
                        if needBind then
                            for _, opt in ipairs(opts) do
                                if opt and opt.gossipOptionID then
                                    local nm = tostring(opt.name or "")
                                    local tp = tostring(opt.type or ""):lower()
                                    if opt.icon == 132052 or tp == "binder" or nm:find("把这里") or nm:find("设成我的家") or nm:lower():find("inn your home") then
                                        lastGossipAct = now
                                        pcall(C_GossipInfo.SelectOption, opt.gossipOptionID)
                                        return
                                    end
                                end
                            end
                        end
                        for _, opt in ipairs(opts) do
                            if opt and opt.gossipOptionID then
                                local nm = tostring(opt.name or "")
                                local tp = tostring(opt.type or ""):lower()
                                if opt.icon == 132060 or tp == "vendor" or nm:find("浏览") or nm:find("货物") or nm:find("商品") or nm:lower():find("browse") or nm:lower():find("goods") then
                                    lastGossipAct = now
                                    pcall(C_GossipInfo.SelectOption, opt.gossipOptionID)
                                    return
                                end
                            end
                        end
                    end
                end
            elseif event == "QUEST_GREETING" then
                if not QuestFrame or not QuestFrame:IsShown() then return end
                for i = 1, (GetNumActiveQuests() or 0) do
                    local _, isComp = GetActiveTitle(i)
                    if isComp then pcall(SelectActiveQuest, i); return end
                end
                if (GetNumAvailableQuests() or 0) > 0 then pcall(SelectAvailableQuest, 1) end
            elseif event == "QUEST_DETAIL" then
                if not QuestFrame or not QuestFrame:IsShown() then return end
                if (GetQuestID and (GetQuestID() or 0) > 0) then pcall(AcceptQuest) end
            elseif event == "QUEST_ACCEPT_CONFIRM" then
                pcall(ConfirmAcceptQuest)
            elseif event == "QUEST_PROGRESS" then
                if not QuestFrame or not QuestFrame:IsShown() then return end
                if IsQuestCompletable and IsQuestCompletable() then pcall(CompleteQuest) end
            elseif event == "QUEST_COMPLETE" then
                if not QuestFrame or not QuestFrame:IsShown() then return end
                pcall(GetQuestReward, aqPickBestReward())
            end
        end)
    end)
end

-------------------------------------------------------------------------------
-- Pure event-driven Loot-Time AutoEquip (inspired by AutoGear, zero /run).
-- Rules (fafa 2026-11-28):
--   1. Evaluate immediately on loot/bag update/combat-exit, BEFORE any vendor sell.
--   2. Grey (0), White (1), Green (2) gear are ALL scored by real combat value
--      (DPS + Armor + class stats + ilvl); better grey gear IS equipped immediately
--      and the old worse piece returns to bag to be sold later.
--   3. Blue (3), Purple (4), and Legendary (5+) items are NEVER auto-sold and
--      NEVER auto-equipped — left untouched in bag for the user to decide.
-------------------------------------------------------------------------------
do
    if DataToColor_AutoEquip == nil then DataToColor_AutoEquip = true end

    local aeFrame = CreateFrame("Frame", nil, UIParent)
    local aePending = false
    local aeBurstCount = 0
    local aeLastBurstTime = 0
    local aeRetryScheduled = false

    local PickupContainerItem = DataToColor.PickupContainerItem
    local ContainerIDToInventoryID = DataToColor.ContainerIDToInventoryID
    local GetItemStatsFn = (C_Item and C_Item.GetItemStats) or GetItemStats
    local GetItemInfoFn = (C_Item and C_Item.GetItemInfo) or GetItemInfo
    local IsUsableItemFn = (C_Item and C_Item.IsUsableItem) or IsUsableItem
    local IsEquippableItemFn = (C_Item and C_Item.IsEquippableItem) or IsEquippableItem

    local EQUIP_SLOTS = {
        INVTYPE_HEAD = {1},
        INVTYPE_NECK = {2},
        INVTYPE_SHOULDER = {3},
        INVTYPE_CHEST = {5},
        INVTYPE_ROBE = {5},
        INVTYPE_WAIST = {6},
        INVTYPE_LEGS = {7},
        INVTYPE_FEET = {8},
        INVTYPE_WRIST = {9},
        INVTYPE_HAND = {10},
        INVTYPE_FINGER = {11, 12},
        INVTYPE_TRINKET = {13, 14},
        INVTYPE_CLOAK = {15},
        INVTYPE_WEAPON = {16},
        INVTYPE_WEAPONMAINHAND = {16},
        INVTYPE_2HWEAPON = {16},
        INVTYPE_SHIELD = {17},
        INVTYPE_HOLDABLE = {17},
        INVTYPE_WEAPONOFFHAND = {17},
        INVTYPE_RANGED = {18},
        INVTYPE_RANGEDRIGHT = {18},
        INVTYPE_THROWN = {18},
    }

    local CLASS_WEIGHTS = {
        WARRIOR = { STR = 3.0, STA = 2.2, AGI = 1.8, INT = 0.0, SPI = 0.2, AP = 1.2, RAP = 0.1, SP = 0.0, CRIT = 2.0, HIT = 2.5, ARMOR = 0.35, DPS = 12.0 },
        PALADIN = { STR = 2.6, STA = 2.2, AGI = 1.4, INT = 1.6, SPI = 0.8, AP = 1.1, RAP = 0.0, SP = 1.2, CRIT = 1.8, HIT = 2.2, ARMOR = 0.35, DPS = 11.0 },
        ROGUE   = { STR = 1.8, STA = 1.8, AGI = 3.2, INT = 0.0, SPI = 0.1, AP = 1.4, RAP = 0.2, SP = 0.0, CRIT = 2.0, HIT = 2.5, ARMOR = 0.25, DPS = 12.0 },
        HUNTER  = { STR = 0.8, STA = 1.8, AGI = 3.2, INT = 1.2, SPI = 0.5, AP = 0.8, RAP = 1.5, SP = 0.0, CRIT = 2.0, HIT = 2.2, ARMOR = 0.25, DPS = 10.0 },
        SHAMAN  = { STR = 2.2, STA = 2.0, AGI = 1.8, INT = 2.2, SPI = 1.2, AP = 0.9, RAP = 0.0, SP = 2.0, CRIT = 1.8, HIT = 2.0, ARMOR = 0.30, DPS = 10.0 },
        DRUID   = { STR = 2.2, STA = 2.2, AGI = 2.5, INT = 2.0, SPI = 1.5, AP = 1.0, RAP = 0.0, SP = 1.8, CRIT = 1.8, HIT = 2.0, ARMOR = 0.30, DPS = 10.0 },
        MAGE    = { STR = 0.0, STA = 2.0, AGI = 0.0, INT = 3.2, SPI = 1.8, AP = 0.0, RAP = 0.0, SP = 3.2, CRIT = 2.0, HIT = 2.2, ARMOR = 0.15, DPS = 4.0 },
        WARLOCK = { STR = 0.0, STA = 2.4, AGI = 0.0, INT = 2.8, SPI = 1.4, AP = 0.0, RAP = 0.0, SP = 3.2, CRIT = 2.0, HIT = 2.2, ARMOR = 0.15, DPS = 4.0 },
        PRIEST  = { STR = 0.0, STA = 2.0, AGI = 0.0, INT = 3.0, SPI = 2.6, AP = 0.0, RAP = 0.0, SP = 3.0, CRIT = 1.6, HIT = 1.8, ARMOR = 0.15, DPS = 4.0 },
    }

    local function aeGetWeights()
        local cls = DataToColor.C and DataToColor.C.CHARACTER_CLASS
        if not cls and type(UnitClass) == "function" then
            local _, c = UnitClass("player")
            cls = c
        end
        return CLASS_WEIGHTS[cls] or CLASS_WEIGHTS.WARRIOR
    end

    local function aeIsBusyUI()
        if MerchantFrame and MerchantFrame:IsShown() then return true end
        if BankFrame and BankFrame:IsShown() then return true end
        if MailFrame and MailFrame:IsShown() then return true end
        if TradeFrame and TradeFrame:IsShown() then return true end
        if AuctionFrame and AuctionFrame:IsShown() then return true end
        if GossipFrame and GossipFrame:IsShown() then return true end
        if QuestFrame and QuestFrame:IsShown() then return true end
        if ClassTrainerFrame and ClassTrainerFrame:IsShown() then return true end
        if GetCursorInfo and GetCursorInfo() ~= nil then return true end
        return false
    end

    local function aeAllowed()
        if not DataToColor_AutoEquip then return false end
        if InCombatLockdown and InCombatLockdown() then return false end
        if UnitAffectingCombat and UnitAffectingCombat("player") then return false end
        if UnitIsDeadOrGhost and UnitIsDeadOrGhost("player") then return false end
        if IsShiftKeyDown and IsShiftKeyDown() then return false end
        if aeIsBusyUI() then return false end
        return true
    end

    local function aeIsRedColor(col)
        return type(col) == "table" and (col.r or 0) > 0.90 and (col.g or 1) < 0.25 and (col.b or 1) < 0.25
    end

    -- Inspect tooltip via Forever 1.60.1 C_TooltipInfo to detect red usability restrictions
    -- AND extract true Armor / Weapon DPS for grey items when GetItemStats omits them.
    local function aeParseTooltip(link, bagID, bagSlot)
        local hasRedReq, redSample, tipArmor, tipDps = false, "", 0, 0
        if not C_TooltipInfo then return hasRedReq, tipArmor, tipDps, redSample end
        local ok, data
        if bagID ~= nil and bagSlot ~= nil and type(C_TooltipInfo.GetBagItem) == "function" then
            ok, data = pcall(C_TooltipInfo.GetBagItem, bagID, bagSlot)
        elseif link and type(C_TooltipInfo.GetHyperlink) == "function" then
            ok, data = pcall(C_TooltipInfo.GetHyperlink, link)
        end
        if not ok or type(data) ~= "table" or type(data.lines) ~= "table" then
            return hasRedReq, tipArmor, tipDps, redSample
        end
        for idx, line in ipairs(data.lines) do
            if type(line) == "table" then
                if idx >= 2 then
                    if aeIsRedColor(line.leftColor) then
                        hasRedReq = true
                        if redSample == "" then redSample = tostring(line.leftText or "L") end
                    elseif aeIsRedColor(line.rightColor) then
                        hasRedReq = true
                        if redSample == "" then redSample = tostring(line.rightText or "R") end
                    end
                end
                local lt = type(line.leftText) == "string" and line.leftText or ""
                local rt = type(line.rightText) == "string" and line.rightText or ""
                for _, txt in ipairs({lt, rt}) do
                    if txt ~= "" then
                        if tipArmor == 0 then
                            local a = txt:match("(%d+)%s*点护甲") or txt:match("(%d+)%s*點護甲") or txt:match("^(%d+)%s*[Aa]rmor$")
                            if a then tipArmor = tonumber(a) or 0 end
                        end
                        if tipDps == 0 then
                            local d = txt:match("每秒伤害%s*([%d%.]+)")
                                or txt:match("([%d%.]+)%s*每秒伤害")
                                or txt:match("每秒傷害%s*([%d%.]+)")
                                or txt:match("([%d%.]+)%s*damage per second")
                            if d then tipDps = tonumber(d) or 0 end
                        end
                    end
                end
            end
        end
        return hasRedReq, tipArmor, tipDps, redSample
    end

    local function aeItemScore(link, bagID, bagSlot)
        if not link then return -1, nil end
        if type(GetItemInfoFn) ~= "function" then return -1, nil end
        local ok, _, _, quality, ilvl, reqLevel, _, _, _, equipLoc, _, _, classID, subClassID = pcall(GetItemInfoFn, link)
        if not ok or quality == nil then
            return nil, nil -- uncached
        end

        local w = aeGetWeights()
        local armor, dps, statScore = 0, 0, 0

        if type(GetItemStatsFn) == "function" then
            local sok, stats = pcall(GetItemStatsFn, link)
            if sok and type(stats) == "table" then
                armor = (stats["RESISTANCE0_NAME"] or stats["ITEM_MOD_ARMOR_SHORT"] or 0)
                dps = (stats["ITEM_MOD_DAMAGE_PER_SECOND_SHORT"] or 0)
                statScore = statScore
                    + (stats["ITEM_MOD_STRENGTH_SHORT"] or 0) * w.STR
                    + (stats["ITEM_MOD_STAMINA_SHORT"] or 0) * w.STA
                    + (stats["ITEM_MOD_AGILITY_SHORT"] or 0) * w.AGI
                    + (stats["ITEM_MOD_INTELLECT_SHORT"] or 0) * w.INT
                    + (stats["ITEM_MOD_SPIRIT_SHORT"] or 0) * w.SPI
                    + (stats["ITEM_MOD_ATTACK_POWER_SHORT"] or 0) * w.AP
                    + (stats["ITEM_MOD_RANGED_ATTACK_POWER_SHORT"] or 0) * w.RAP
                    + (stats["ITEM_MOD_SPELL_POWER_SHORT"] or 0) * w.SP
                    + (stats["ITEM_MOD_CRIT_RATING_SHORT"] or 0) * w.CRIT
                    + (stats["ITEM_MOD_HIT_RATING_SHORT"] or 0) * w.HIT
            end
        end

        local hasRedReq, tipArmor, tipDps, redSample = aeParseTooltip(link, bagID, bagSlot)
        if armor == 0 and tipArmor > 0 then armor = tipArmor end
        if dps == 0 and tipDps > 0 then dps = tipDps end

        local score = dps * w.DPS + statScore + armor * w.ARMOR + (ilvl or 0) * 0.20 + (quality or 0) * 0.50
        return score, {
            quality = quality,
            ilvl = ilvl or 0,
            reqLevel = reqLevel or 0,
            equipLoc = equipLoc,
            classID = classID,
            subClassID = subClassID,
            hasRedReq = hasRedReq,
            redSample = redSample,
        }
    end

    local function aeEvaluateBagCandidate(bagID, bagSlot, itemLink, dbgReasons)
        if not itemLink then return false end
        local candScore, info = aeItemScore(itemLink, bagID, bagSlot)
        if candScore == nil or not info then
            return false, true -- uncached
        end
        -- Iron rule: Blue (3), Purple (4), Legendary (5+) NEVER auto-equipped
        if info.quality >= 3 then return false end

        local slots = info.equipLoc and EQUIP_SLOTS[info.equipLoc]
        if not slots then return false end

        if type(IsEquippableItemFn) == "function" then
            local eok, eq = pcall(IsEquippableItemFn, itemLink)
            if not eok or not eq then
                if dbgReasons then dbgReasons[#dbgReasons + 1] = (info.equipLoc or "?") .. ":notEq" end
                return false
            end
        end

        local pLvl = (type(UnitLevel) == "function" and UnitLevel("player")) or 1
        if (info.reqLevel or 0) > pLvl then
            if dbgReasons then dbgReasons[#dbgReasons + 1] = (info.equipLoc or "?") .. ":lvl" .. tostring(info.reqLevel) end
            return false
        end

        if info.hasRedReq then
            if dbgReasons then dbgReasons[#dbgReasons + 1] = (info.equipLoc or "?") .. ":red(" .. tostring(info.redSample) .. ")" end
            return false
        end

        -- Classic/Forever armor proficiency belt-and-suspenders (in addition to tooltip red-line check):
        -- C_Item.IsUsableItem(link) returns false for non-consumable armor in 12.0/Forever, so do NOT use it here.
        if info.classID == 4 then
            local cls = DataToColor.C and DataToColor.C.CHARACTER_CLASS
            local sub = info.subClassID or 0
            if sub == 4 and not ((cls == "WARRIOR" or cls == "PALADIN") and pLvl >= 40) then
                return false
            elseif sub == 3 and not ((cls == "WARRIOR" or cls == "PALADIN") or ((cls == "HUNTER" or cls == "SHAMAN") and pLvl >= 40)) then
                return false
            elseif sub == 2 and (cls == "MAGE" or cls == "PRIEST" or cls == "WARLOCK") then
                return false
            elseif sub == 6 and not (cls == "WARRIOR" or cls == "PALADIN" or cls == "SHAMAN") then
                return false
            end
        end

        -- Protect 2H weapon from being replaced by an offhand/shield
        if slots[1] == 17 and type(GetInventoryItemLink) == "function" then
            local mhLink = GetInventoryItemLink("player", 16)
            if mhLink then
                local _, _, _, _, _, _, _, _, mhLoc = GetItemInfoFn(mhLink)
                if mhLoc == "INVTYPE_2HWEAPON" then
                    if dbgReasons then dbgReasons[#dbgReasons + 1] = (info.equipLoc or "?") .. ":2H" end
                    return false
                end
            end
        end

        -- Pick the best target slot (for rings/trinkets choose the weaker or empty slot)
        local bestSlot, worstCurScore = nil, nil
        for _, slot in ipairs(slots) do
            local curLink = type(GetInventoryItemLink) == "function" and GetInventoryItemLink("player", slot)
            local curScore = -1
            if curLink then
                local s = aeItemScore(curLink, nil, nil)
                if s == nil then return false, true end
                curScore = s
            end
            if worstCurScore == nil or curScore < worstCurScore then
                worstCurScore = curScore
                bestSlot = slot
            end
        end

        if bestSlot and candScore > (worstCurScore + 0.05) then
            return true, false, bestSlot, candScore, worstCurScore
        end
        if dbgReasons then
            dbgReasons[#dbgReasons + 1] = string.format("%s:%.1f<=%.1f", tostring(info.equipLoc), candScore, worstCurScore or -1)
        end
        return false
    end

    -- Public helpers used by AutoQuest reward selector and SellJunkFunc()
    function DataToColor:GetItemScore(itemLink)
        local ok, score = pcall(aeItemScore, itemLink, nil, nil)
        return ok and score or nil
    end

    function DataToColor:IsBagItemUpgrade(bagID, bagSlot, itemLink)
        local ok, isUp = pcall(aeEvaluateBagCandidate, bagID, bagSlot, itemLink)
        return ok and isUp == true
    end

    local function aeSchedule(delay, verbose)
        if aePending then return end
        aePending = true
        C_Timer.After(delay or 0.25, function()
            aePending = false
            local ok, err = pcall(DataToColor.RunAutoEquip, DataToColor, verbose)
            if not ok then
                DataToColor:Print("AutoEquip ERR: " .. tostring(err))
            end
        end)
    end

    function DataToColor:RunAutoEquip(verbose)
        if not aeAllowed() then
            if verbose then DataToColor:Print("AutoEquip skipped: not allowed/busyUI") end
            return
        end

        local now = GetTime and GetTime() or 0
        if now - aeLastBurstTime > 2.5 then
            aeBurstCount = 0
        end
        if aeBurstCount >= 10 then return end

        local sawUncached = false
        local dbgReasons = verbose and {} or nil

        -- 1) Equip any standard bag into an empty bag slot (slots 1..4)
        if type(ContainerIDToInventoryID) == "function" and type(GetInventoryItemID) == "function" then
            local emptyBagInvSlot = nil
            for bagIdx = 1, 4 do
                local invSlot = ContainerIDToInventoryID(bagIdx)
                if invSlot and not GetInventoryItemID("player", invSlot) then
                    emptyBagInvSlot = invSlot
                    break
                end
            end
            if emptyBagInvSlot then
                for bagID = 0, 4 do
                    for bagSlot = 1, GetContainerNumSlots(bagID) do
                        local _, _, locked = GetContainerItemInfo(bagID, bagSlot)
                        local link = not locked and GetContainerItemLink(bagID, bagSlot)
                        if link then
                            local ok, _, _, quality, _, reqLevel, _, _, _, equipLoc, _, _, classID, subClassID = pcall(GetItemInfoFn, link)
                            local pLvl = (type(UnitLevel) == "function" and UnitLevel("player")) or 1
                            if ok and equipLoc == "INVTYPE_BAG" and classID == 1 and subClassID == 0
                                and (quality or 0) < 3 and (reqLevel or 0) <= pLvl then
                                ClearCursor()
                                PickupContainerItem(bagID, bagSlot)
                                EquipCursorItem(emptyBagInvSlot)
                                pcall(EquipPendingItem, 0)
                                ClearCursor()
                                aeBurstCount = aeBurstCount + 1
                                aeLastBurstTime = now
                                DataToColor:Print("AutoEquip Bag: " .. link .. " -> invSlot " .. emptyBagInvSlot)
                                aeSchedule(0.35, verbose)
                                return
                            end
                        end
                    end
                end
            end
        end

        -- 2) Find the strongest upgrade across all bags (grey/white/green included; blue/purple skipped)
        local bestBag, bestBagSlot, bestInvSlot, bestGain, bestLink, bestScore, bestCurScore = nil, nil, nil, 0, nil, 0, 0
        for bagID = 0, 4 do
            for bagSlot = 1, GetContainerNumSlots(bagID) do
                local _, _, locked = GetContainerItemInfo(bagID, bagSlot)
                local link = not locked and GetContainerItemLink(bagID, bagSlot)
                if link then
                    local isUp, uncached, targetSlot, candScore, curScore = aeEvaluateBagCandidate(bagID, bagSlot, link, dbgReasons)
                    if uncached then
                        sawUncached = true
                    elseif isUp and targetSlot then
                        local gain = candScore - curScore
                        if gain > bestGain then
                            bestGain = gain
                            bestBag = bagID
                            bestBagSlot = bagSlot
                            bestInvSlot = targetSlot
                            bestLink = link
                            bestScore = candScore
                            bestCurScore = curScore
                        end
                    end
                end
            end
        end

        if bestBag ~= nil and bestInvSlot ~= nil then
            DataToColor:Print(string.format("AutoEquip: %s -> slot %d (%.1f > %.1f)",
                tostring(bestLink), bestInvSlot, bestScore, bestCurScore))
            ClearCursor()
            PickupContainerItem(bestBag, bestBagSlot)
            if type(EquipCursorItem) == "function" then
                EquipCursorItem(bestInvSlot)
            elseif type(AutoEquipCursorItem) == "function" then
                AutoEquipCursorItem()
            end
            pcall(EquipPendingItem, 0)
            ClearCursor()
            aeBurstCount = aeBurstCount + 1
            aeLastBurstTime = now
            aeSchedule(0.35, verbose)
            return
        end

        if verbose and dbgReasons then
            DataToColor:Print("AutoEquip scan: none (" .. table.concat(dbgReasons, ", ") .. ")")
        end

        if sawUncached and not aeRetryScheduled then
            aeRetryScheduled = true
            C_Timer.After(0.8, function()
                aeRetryScheduled = false
                aeSchedule(0.1, verbose)
            end)
        end
    end

    for _, ev in ipairs({
        "BAG_UPDATE_DELAYED",
        "LOOT_CLOSED",
        "PLAYER_REGEN_ENABLED",
        "MERCHANT_CLOSED",
        "PLAYER_ENTERING_WORLD",
    }) do
        pcall(aeFrame.RegisterEvent, aeFrame, ev)
    end

    aeFrame:SetScript("OnEvent", function(_, event)
        if not DataToColor_AutoEquip then return end
        if event == "PLAYER_ENTERING_WORLD" then
            aeSchedule(1.2, false)
        else
            aeSchedule(0.25, false)
        end
    end)

    -- Also run a quiet AutoEquip scan right after silent Flush State (Shift+PageDown)
    if type(DataToColor.FushState) == "function" then
        local origFlush = DataToColor.FushState
        function DataToColor:FushState(...)
            origFlush(self, ...)
            aeSchedule(0.25, false)
        end
    end
end
