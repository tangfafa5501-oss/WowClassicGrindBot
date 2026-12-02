local Load = select(2, ...)
local DataToColor = unpack(Load)

local band = bit.band
local floor = math.floor

local UIErrorsFrame = UIErrorsFrame
local CombatLogGetCurrentEventInfo = CombatLogGetCurrentEventInfo
local GetSpellInfo = DataToColor.GetSpellInfo
local GetSpellCastTime = DataToColor.GetSpellCastTime
local GetSpellBaseCooldown = DataToColor.GetSpellBaseCooldown
local GetTime = GetTime
local GetGossipOptions = DataToColor.GetGossipOptions
local HasAction = HasAction
local CanMerchantRepair = CanMerchantRepair
local GetRepairAllCost = GetRepairAllCost
local GetMoney = GetMoney
local RepairAllItems = RepairAllItems
local UnitRangedDamage = UnitRangedDamage

local GetNumLootItems = GetNumLootItems
local LootSlot = LootSlot

local DeclineGroup = DeclineGroup
local AcceptGroup = AcceptGroup
local StaticPopup_Hide = StaticPopup_Hide

local UnitGUID = UnitGUID
local UnitIsDeadOrGhost = UnitIsDeadOrGhost
local UnitIsGhost = UnitIsGhost
local C_Map = C_Map
local DEFAULT_CHAT_FRAME = DEFAULT_CHAT_FRAME
local RepopMe = RepopMe
local RetrieveCorpse = RetrieveCorpse
local GetCorpseRecoveryDelay = GetCorpseRecoveryDelay

local ContainerIDToInventoryID = DataToColor.ContainerIDToInventoryID
local NUM_BAG_SLOTS = NUM_BAG_SLOTS

local CAST_SENT = 999997
local CAST_START = 999998
local CAST_SUCCESS = 999999

-- Short codes for the per-spell cast event queue (cell 113).
-- Errors 1..18 from errorList map directly to the same UI_ERROR.* values
-- on the bot side; sentinels above 250 are remapped by the bot back to the
-- 999997/8/9 constants. Layout: encoded = spellId + eventCode * 65536.
local EVENT_CODE_CAST_SENT = 251
local EVENT_CODE_CAST_START = 252
local EVENT_CODE_CAST_SUCCESS = 253

local function PushCastEvent(spellId, eventCode)
    if not DataToColor.castEventQueue then return end
    spellId = (tonumber(spellId) or 0) % 65536
    eventCode = (tonumber(eventCode) or 0) % 256
    if eventCode == 0 then return end
    DataToColor.castEventQueue:push(spellId + eventCode * 65536)
end

local MERCHANT_SHOW_V = 9999999
local MERCHANT_CLOSED_V = 9999998

DataToColor.GOSSIP_START = 69
DataToColor.GOSSIP_END = 9999994

local som_spellId = 0

local ignoreErrorList = {
    "ERR_ABILITY_COOLDOWN",
    "ERR_OUT_OF_RAGE",
    "ERR_NO_ATTACK_TARGET",
    "ERR_OUT_OF_MANA",
    "ERR_SPELL_FAILED_SHAPESHIFT_FORM_S",
    "ERR_GENERIC_NO_TARGET",
    "ERR_ATTACK_PREVENTED_BY_MECHANIC_S",
    "ERR_ATTACK_STUNNED",
    "ERR_NOEMOTEWHILERUNNING"
}
local ignoreErrorListMessages = {}


local errorList = {
    "ERR_BADATTACKFACING", --1 "You are facing the wrong way!"
    "ERR_SPELL_FAILED_S", --2 -- like a printf
    "SPELL_FAILED_OUT_OF_RANGE", --3 "Out of range"
    "ERR_BADATTACKPOS", --4 "You are too far away!"
    "ERR_AUTOFOLLOW_TOO_FAR", --5 "Target is too far away."
    "SPELL_FAILED_MOVING", --6 "Can't do that while moving"
    "ERR_SPELL_COOLDOWN", --7 "Spell is not ready yet."
    "ERR_SPELL_FAILED_ANOTHER_IN_PROGRESS", --8 "Another action is in progress"
    "SPELL_FAILED_STUNNED", -- 9 "Can't do that while stunned"
    "SPELL_FAILED_INTERRUPTED", -- 10 "Interrupted"
    "SPELL_FAILED_ITEM_NOT_READY", -- 11 "Item is not ready yet"
    "SPELL_FAILED_TRY_AGAIN", -- 12 "Failed attempt"
    "SPELL_FAILED_NOT_READY", -- 13 "Not yet recovered"
    "SPELL_FAILED_TARGETS_DEAD", -- 14 "Your target is dead"
    "ERR_LOOT_LOCKED", -- 15 "Someone is already looting that corpse."
    "ERR_ATTACK_PACIFIED", -- 16 "Can't attack while pacified."
    -- "ERR_USE_LOCKED_WITH_SPELL_S" -- 17 "Requires %s"
    "SPELL_FAILED_LINE_OF_SIGHT" -- 18
}
local spellFailedErrors = {
    SPELL_FAILED_UNIT_NOT_INFRONT = 1,
    SPELL_FAILED_MOVING = 6,
    SPELL_FAILED_STUNNED = 9,
    ERR_SPELL_OUT_OF_RANGE = 3,
    SPELL_FAILED_LINE_OF_SIGHT = 18
}

local specialErrorS = {}

local errorListMessages = {}

function DataToColor:RegisterEvents()
    DataToColor:SafeRegisterEvent("PLAYER_ENTERING_WORLD", "OnEnteringWorld")

    DataToColor:SafeRegisterEvent("UI_ERROR_MESSAGE", 'OnUIErrorMessage')
    -- Forever 1.60.1 (12.0 engine): CLEU is restricted to Blizzard UI (same as DBM IsRestricted / GearInsight_Forever)
    if not DataToColor.IsForever() then
        DataToColor:SafeRegisterEvent("COMBAT_LOG_EVENT_UNFILTERED", 'UnfilteredCombatEvent')
    end
    DataToColor:SafeRegisterEvent("UNIT_SPELLCAST_SENT", 'OnUnitSpellCastSent')
    DataToColor:SafeRegisterEvent("UNIT_SPELLCAST_SUCCEEDED", 'OnUnitSpellCastSucceeded')
    DataToColor:SafeRegisterEvent("UNIT_SPELLCAST_FAILED", 'OnUnitSpellCastFailed')
    DataToColor:SafeRegisterEvent("UNIT_SPELLCAST_CHANNEL_START", 'OnUnitSpellCastChannelStart')
    DataToColor:SafeRegisterEvent("UNIT_SPELLCAST_CHANNEL_STOP", 'OnUnitSpellCastChannelStop')
    --DataToColor:SafeRegisterEvent("UNIT_SPELLCAST_FAILED_QUIET", 'OnUnitSpellCastFailed')
    DataToColor:SafeRegisterEvent('LOOT_READY', 'OnLootReady')
    DataToColor:SafeRegisterEvent('LOOT_CLOSED', 'OnLootClosed')
    DataToColor:SafeRegisterEvent('BAG_UPDATE', 'OnBagUpdate')
    DataToColor:SafeRegisterEvent('BAG_CLOSED', 'OnBagUpdate')
    DataToColor:SafeRegisterEvent('MERCHANT_SHOW', 'OnMerchantShow')
    DataToColor:SafeRegisterEvent('MERCHANT_CLOSED', 'OnMerchantClosed')
    DataToColor:SafeRegisterEvent('PLAYER_TARGET_CHANGED', 'OnPlayerTargetChanged')
    DataToColor:SafeRegisterEvent('PLAYER_EQUIPMENT_CHANGED', 'OnPlayerEquipmentChanged')
    DataToColor:SafeRegisterEvent('GOSSIP_SHOW', 'OnGossipShow') -- defined in Versions.lua
    DataToColor:SafeRegisterEvent('SPELLS_CHANGED', 'OnSpellsChanged')
    DataToColor:SafeRegisterEvent('ACTIONBAR_SLOT_CHANGED', 'ActionbarSlotChanged')
    DataToColor:SafeRegisterEvent('CORPSE_IN_RANGE', 'CorpseInRangeEvent')
    DataToColor:SafeRegisterEvent('CORPSE_OUT_OF_RANGE', 'CorpseOutOfRangeEvent')
    DataToColor:SafeRegisterEvent('CHAT_MSG_OPENING', 'ChatMessageOpeningEvent')
    DataToColor:SafeRegisterEvent('UNIT_PET', 'OnPetChanged')

    DataToColor:SafeRegisterEvent('ZONE_CHANGED', 'OnZoneChanged')
    DataToColor:SafeRegisterEvent('ZONE_CHANGED_INDOORS', 'OnZoneChanged')
    DataToColor:SafeRegisterEvent('ZONE_CHANGED_NEW_AREA', 'OnZoneChanged')

    DataToColor:SafeRegisterEvent('PLAYER_REGEN_ENABLED', 'OnLeftCombat')
    if DataToColor.IsForever() then
        DataToColor:SafeRegisterEvent('PLAYER_XP_UPDATE', 'OnForeverXPUpdate')
    end

    DataToColor:SafeRegisterEvent('AUTOFOLLOW_BEGIN', 'AutoFollowBegin')
    DataToColor:SafeRegisterEvent('AUTOFOLLOW_END', 'AutoFollowEnd')

    DataToColor:SafeRegisterEvent('PLAYER_STARTED_MOVING', 'PlayerStartedMoving')
    DataToColor:SafeRegisterEvent('PLAYER_STOPPED_MOVING', 'PlayerStoppedMoving')

    DataToColor:SafeRegisterEvent('UPDATE_BINDINGS', 'OnBindingsChanged')

    DataToColor:SafeRegisterEvent('CHAT_MSG_WHISPER', 'OnMessageWhisper')
    DataToColor:SafeRegisterEvent('CHAT_MSG_SAY', 'OnMessageSay')
    DataToColor:SafeRegisterEvent('CHAT_MSG_YELL', 'OnMessageYell')
    DataToColor:SafeRegisterEvent('CHAT_MSG_EMOTE', 'OnMessageEmote')
    DataToColor:SafeRegisterEvent('CHAT_MSG_TEXT_EMOTE', 'OnMessageEmote')
    DataToColor:SafeRegisterEvent('CHAT_MSG_PARTY', 'OnMessageParty')
    DataToColor:SafeRegisterEvent('CHAT_MSG_PARTY_LEADER', 'OnMessageParty')

    -- allows to use the addon with older client version
    DataToColor:SafeRegisterEvent("PLAYER_SOFT_INTERACT_CHANGED", "OnPlayerSoftInteractChanged")

    -- MoP: a Pandaren leaves Neutral at the end of the Wandering Isle. Cell 46
    -- carries the faction, so re-detect the moment the choice lands instead of
    -- waiting for the next PLAYER_ENTERING_WORLD.
    DataToColor:SafeRegisterEvent("NEUTRAL_FACTION_SELECT_RESULT", "OnNeutralFactionSelect")

    -- Season of mastery / vanilla
    -- Must go through IsClassic(): on a Legacy client (4.3.4, 5.4.8) both
    -- WOW_PROJECT_ID and WOW_PROJECT_CLASSIC are nil, so a raw `==` compare is
    -- nil == nil and these vanilla-only handlers would register there too.
    if DataToColor.IsClassic() then
        DataToColor:SafeRegisterEvent('UNIT_SPELLCAST_START', 'SoM_OnCastStart')
        DataToColor:SafeRegisterEvent('UNIT_SPELLCAST_SUCCEEDED', 'SoM_OnCastSuccess')
        DataToColor:SafeRegisterEvent('UNIT_SPELLCAST_FAILED', 'SoM_OnCastFailed')
    end

    -- Shapeshift form cache invalidation
    DataToColor:SafeRegisterEvent('UPDATE_SHAPESHIFT_FORM', 'OnShapeshiftChanged')
    DataToColor:SafeRegisterEvent('UPDATE_SHAPESHIFT_FORMS', 'OnShapeshiftChanged')

    ---------------------------------------------------------------------------
    -- BitCache events (centralized here to avoid AceEvent overwrites)
    ---------------------------------------------------------------------------
    DataToColor:SafeRegisterEvent('UNIT_TARGET', 'OnUnitTarget_BitCache')
    DataToColor:SafeRegisterEvent('UPDATE_MOUSEOVER_UNIT', 'OnMouseoverChanged_BitCache')
    DataToColor:SafeRegisterEvent('PLAYER_FOCUS_CHANGED', 'OnFocusChanged_BitCache')
    DataToColor:SafeRegisterEvent('PLAYER_REGEN_DISABLED', 'OnEnteredCombat')
    DataToColor:SafeRegisterEvent('UNIT_FLAGS', 'OnUnitFlags_BitCache')
    DataToColor:SafeRegisterEvent('GROUP_ROSTER_UPDATE', 'OnGroupRosterUpdate_BitCache')
    DataToColor:SafeRegisterEvent('PLAYER_DEAD', 'OnPlayerDead_BitCache')
    DataToColor:SafeRegisterEvent('PLAYER_ALIVE', 'OnPlayerAlive_BitCache')
    DataToColor:SafeRegisterEvent('PLAYER_UNGHOST', 'OnPlayerUnghost_BitCache')
    DataToColor:SafeRegisterEvent('UNIT_HEALTH', 'OnUnitHealth_BitCache')
    DataToColor:SafeRegisterEvent('PET_BAR_UPDATE', 'OnPetBarUpdate_BitCache')
    DataToColor:SafeRegisterEvent('PLAYER_MOUNT_DISPLAY_CHANGED', 'OnMountChanged_BitCache')
    DataToColor:SafeRegisterEvent('PLAYER_CONTROL_GAINED', 'OnControlChanged_BitCache')
    DataToColor:SafeRegisterEvent('PLAYER_CONTROL_LOST', 'OnControlChanged_BitCache')
    DataToColor:SafeRegisterEvent('UPDATE_STEALTH', 'OnStealthChanged_BitCache')
    DataToColor:SafeRegisterEvent('UNIT_INVENTORY_CHANGED', 'OnInventoryChanged_BitCache')
    DataToColor:SafeRegisterEvent('UPDATE_INVENTORY_DURABILITY', 'OnDurabilityChanged_BitCache')
    DataToColor:SafeRegisterEvent('CHARACTER_POINTS_CHANGED', 'OnTalentChanged_BitCache')
    DataToColor:SafeRegisterEvent('PLAYER_TALENT_UPDATE', 'OnTalentChanged_BitCache')
    DataToColor:SafeRegisterEvent('START_AUTOREPEAT_SPELL', 'OnSpellStateChanged_BitCache')
    DataToColor:SafeRegisterEvent('STOP_AUTOREPEAT_SPELL', 'OnSpellStateChanged_BitCache')
    DataToColor:SafeRegisterEvent('CURRENT_SPELL_CAST_CHANGED', 'OnSpellStateChanged_BitCache')
    DataToColor:SafeRegisterEvent('MIRROR_TIMER_START', 'OnMirrorTimer_BitCache')
    DataToColor:SafeRegisterEvent('MIRROR_TIMER_STOP', 'OnMirrorTimer_BitCache')
    DataToColor:SafeRegisterEvent('LOOT_OPENED', 'OnLootOpened_BitCache')
    DataToColor:SafeRegisterEvent('MAIL_SHOW', 'OnMailShow_BitCache')
    DataToColor:SafeRegisterEvent('MAIL_CLOSED', 'OnMailClosed_BitCache')
    DataToColor:SafeRegisterEvent('TRAINER_SHOW', 'OnTrainerShow_BitCache')
    DataToColor:SafeRegisterEvent('TRAINER_CLOSED', 'OnTrainerClosed_BitCache')
    DataToColor:SafeRegisterEvent('BAG_OPEN', 'OnBagOpen_BitCache')

    ---------------------------------------------------------------------------
    -- Action cache events (invalidate isActionUseable / isCurrentAction)
    ---------------------------------------------------------------------------
    DataToColor:SafeRegisterEvent('ACTIONBAR_UPDATE_USABLE', 'OnActionbarUsabilityChanged')
    DataToColor:SafeRegisterEvent('ACTIONBAR_UPDATE_COOLDOWN', 'OnActionbarUsabilityChanged')
    DataToColor:SafeRegisterEvent('SPELL_UPDATE_USABLE', 'OnActionbarUsabilityChanged')
    DataToColor:SafeRegisterEvent('UNIT_POWER_UPDATE', 'OnUnitPowerUpdate_ActionCache')

    -- Classic-only events
    if DataToColor:IsClassicPreCata() then
        DataToColor:SafeRegisterEvent('UNIT_HAPPINESS', 'OnPetHappiness_BitCache')
    end
end

-- Initialize error message lookup tables
-- This must be called after global strings are available (PLAYER_LOGIN or equivalent)
function DataToColor:InitializeErrorLists()
    for i = 1, #ignoreErrorList do
        local text = _G[ignoreErrorList[i]]
        if text then
            ignoreErrorListMessages[text] = i
        end
    end

    for i = 1, #errorList do
        local text = _G[errorList[i]]
        if text then
            errorListMessages[text] = i
        end
    end

    for key, value in pairs(spellFailedErrors) do
        local text = _G[key]
        if text then
            errorListMessages[text] = value
        end
    end
end

-- Called by PLAYER_LOGIN event when it exists
function DataToColor:OnPlayerLogin()
    DataToColor:InitializeErrorLists()

    local version = GetAddOnMetadata('DataToColor', 'Version')
    DataToColor:Print("Welcome. Using " .. version)

    -- Unregister to avoid being called again
    pcall(function()
        DataToColor:UnregisterEvent("PLAYER_LOGIN")
    end)
end

function DataToColor:OnUIErrorMessage(...)
    local message = select(-1, ...)

    if ignoreErrorListMessages[message] then
        UIErrorsFrame:AddMessage(message, 0.7, 0.7, 0.7) -- show as grey message
        return
    end

    local code = errorListMessages[message] or 0
    if code > 0 then
        DataToColor.uiErrorMessage = code
        DataToColor.uiErrorMessageTime = DataToColor.globalTime
        --UIErrorsFrame:AddMessage(code .. " " .. message, 0, 1, 0) -- show as green message
        UIErrorsFrame:AddMessage(message, 0, 1, 0) -- show as green message
        return
    else
        for i, v in pairs(specialErrorS) do
            if string.find(message, i) then
                DataToColor.uiErrorMessage = v
                DataToColor.uiErrorMessageTime = DataToColor.globalTime
                UIErrorsFrame:AddMessage(message, 0, 1, 0) -- show as green message
                return
            end
        end
    end

    UIErrorsFrame:AddMessage(message, 0, 0, 1) -- show as blue message (unknown message)
end

local watchedSpells = {
    [DataToColor.C.Spell.AutoShotId] = function()
        --DataToColor:Print("Auto Shot detected")
        DataToColor.lastAutoShot = DataToColor.globalTime
    end
}

local swing_reset_spells = {
    --[[ Maul ]]
    [132136] = true,
    --[[ Raptor Strike ]]
    [132223] = true,
    --[[ Cleave ]]
    [132338] = true,
    --[[ Heroic Strike ]]
    [132282] = true,
    --[[ Slam ]]
    [132340] = true,
    --[[ Runic Strike]]
    [237518] = true
}

local miss_type = {
    ["ABSORB"] = 1,
    ["BLOCK"] = 2,
    ["DEFLECT"] = 3,
    ["DODGE"] = 4,
    ["EVADE"] = 5,
    ["IMMUNE"] = 6,
    ["MISS"] = 7,
    ["PARRY"] = 8,
    ["REFLECT"] = 9,
    ["RESIST"] = 10
}

function DataToColor:UnfilteredCombatEvent(event, ...)
    if CombatLogGetCurrentEventInfo then
        return DataToColor:OnCombatEvent(CombatLogGetCurrentEventInfo())
    end
    -- 4.3.4 and earlier
    return DataToColor:OnCombatEvent(...)
end

local COMBATLOG_OBJECT_TYPE_NPC = COMBATLOG_OBJECT_TYPE_NPC
local COMBATLOG_OBJECT_TYPE_PET = COMBATLOG_OBJECT_TYPE_PET
local COMBATLOG_OBJECT_TYPE_GUARDIAN = COMBATLOG_OBJECT_TYPE_GUARDIAN
local COMBATLOG_OBJECT_TYPE_PLAYER_OR_PET = COMBATLOG_OBJECT_TYPE_PLAYER + COMBATLOG_OBJECT_TYPE_PET
local COMBATLOG_OBJECT_REACTION_HOSTILE = COMBATLOG_OBJECT_REACTION_HOSTILE


local playerDamageTakenEvents = {
    SWING_DAMAGE = true,
    SPELL_DAMAGE = true
}

local playerSpellCastSuccess = {
    SPELL_CAST_SUCCESS = true
}

local playerSpellCastStarted = {
    SPELL_CAST_START = true
}

local playerSpellCastFinished = {
    SPELL_CAST_SUCCESS = true,
    SPELL_CAST_FAILED = true
}

local playerSpellFailed = {
    SPELL_CAST_FAILED = true
}

local playerDamageDone = {
    SWING_DAMAGE = true,
    RANGE_DAMAGE = true,
    SPELL_DAMAGE = true
}

local playerDamageMiss = {
    SWING_MISSED = true,
    RANGE_MISSED = true,
    SPELL_MISSED = true
}

local playerMeleeSwing = {
    SWING_DAMAGE = true,
    SWING_MISSED = true
}

local playerSummon = {
    SPELL_SUMMON = true
}

local auraApplied = {
    SPELL_AURA_APPLIED = true
}

local unitDied = {
    UNIT_DIED = true
}

local cleuFired = false

function DataToColor:OnCombatEvent(...)
    cleuFired = true
    local _, subEvent, _, sourceGUID, sourceName, sourceFlags, _, destGUID, destName, destFlags, _, spellId, spellName, _ = ...
    -- Forever 1.60.1: judge each field on its own (DBM style) instead of dropping the whole row
    -- when any single field is secret. Only an unreadable event name makes the row useless.
    local IsSecret = DataToColor.IsSecret
    if subEvent == nil or IsSecret(subEvent) then
        return
    end
    if sourceGUID == nil or IsSecret(sourceGUID) then sourceGUID = "" end
    if destGUID == nil or IsSecret(destGUID) then destGUID = "" end
    if IsSecret(sourceName) then sourceName = nil end
    if IsSecret(destName) then destName = nil end
    if sourceFlags == nil or IsSecret(sourceFlags) then sourceFlags = 0 end
    if destFlags == nil or IsSecret(destFlags) then destFlags = 0 end
    if IsSecret(spellId) then spellId = 0 end
    --print(...)

    if (playerDamageTakenEvents[subEvent] or playerDamageMiss[subEvent]) and
        band(destFlags, COMBATLOG_OBJECT_TYPE_PLAYER_OR_PET) and
        strlen(sourceGUID) > 0 and
        (destGUID == DataToColor.playerGUID or
        destGUID == DataToColor.petGUID or
        DataToColor.playerPetSummons[destGUID]) then
        --DataToColor:Print("Damage Taken ", sourceGUID)

        local targetGuid = UnitGUID(DataToColor.C.unitTarget)
        if targetGuid == sourceGUID and not DataToColor:UnitIsTapDenied(DataToColor.C.unitTarget) and DataToColor.eligibleKillCredit[sourceGUID] == nil then
            DataToColor.eligibleKillCredit[sourceGUID] = true
            --DataToColor:Print("Kill Credit added(take): ", sourceGUID)
        end

        DataToColor.CombatDamageTakenQueue:push(DataToColor:getGuidFromUUID(sourceGUID))
    end

    if sourceGUID == DataToColor.playerGUID then
        if playerSpellCastSuccess[subEvent] then

            -- Fix SoM
            if spellId == 0 or spellId == nil then
                spellId = som_spellId
            end

            if watchedSpells[spellId] then watchedSpells[spellId]() end

            local _, _, icon = GetSpellInfo(spellId)
            if swing_reset_spells[icon] then
                --DataToColor:Print("Special Melee Swing detected ", spellId)
                DataToColor.lastMainHandMeleeSwing = DataToColor.globalTime
            end
        end

        if playerSpellCastStarted[subEvent] then
            DataToColor.lastCastEvent = CAST_START
            DataToColor.uiErrorMessageTime = DataToColor.globalTime

            -- Fix SoM
            if spellId == 0 or spellId == nil then
                spellId = som_spellId
            end

            DataToColor.lastCastSpellId = spellId

            local _, gcdMS = GetSpellBaseCooldown(spellId)
            gcdMS = gcdMS or 0
            DataToColor.lastCastGCD = gcdMS
            --DataToColor:Print(subEvent, " ", spellId, " ", gcdMS)
        end

        if playerSpellCastFinished[subEvent] then

            -- Fix Som
            if spellId == 0 or spellId == nil then
                spellId = som_spellId
            end

            DataToColor.lastCastSpellId = spellId

            if playerSpellFailed[subEvent] then
                --local lastCastEvent = DataToColor.lastCastEvent
                local failedMessage = select(15, ...)
                if DataToColor.IsSecret(failedMessage) then failedMessage = nil end
                DataToColor.lastCastEvent = (failedMessage and errorListMessages[failedMessage]) or 0
                DataToColor.uiErrorMessage = DataToColor.lastCastEvent
                DataToColor.uiErrorMessageTime = DataToColor.globalTime
                PushCastEvent(spellId, DataToColor.lastCastEvent)
                --DataToColor:Print(subEvent, " ", lastCastEvent, " -> ", DataToColor.lastCastEvent, " ", failedMessage, " ", spellId)
            else
                DataToColor.lastCastEvent = CAST_SUCCESS
                --DataToColor:Print(subEvent, " ", spellId)
                DataToColor.uiErrorMessageTime = DataToColor.globalTime

                local hasGCD = true

                local _, gcdMS = GetSpellBaseCooldown(spellId)
                if gcdMS == 0 then
                    hasGCD = false
                end

                local castTime = GetSpellCastTime(spellId)

                if castTime > 0 then
                    hasGCD = false
                end

                if spellId == DataToColor.C.Spell.ShootId then
                    hasGCD = true
                end

                if hasGCD then
                    if spellId == DataToColor.C.Spell.ShootId then
                        castTime = floor(UnitRangedDamage(DataToColor.C.unitPlayer) * 1000) or 0
                    else
                        castTime = gcdMS
                    end

                    DataToColor.gcdExpirationTime = GetTime() + ((castTime or 0) / 1000)
                    DataToColor.lastCastGCD = castTime or 0
                    --DataToColor:Print(subEvent, " ", spellName, " ", spellId, " ", castTime)
                else
                    --DataToColor:Print(subEvent, " ", spellName, " ", spellId, " has no GCD")
                    DataToColor.lastCastGCD = 0
                end
            end
        end

        -- matches SWING_ RANGE_ SPELL_ but not SPELL_PERIODIC
        if (playerDamageDone[subEvent] or playerDamageMiss[subEvent]) and destGUID ~= "" then
            --DataToColor:Print(subEvent, " ", destGUID)

            local targetGuid = UnitGUID(DataToColor.C.unitTarget)
            if targetGuid == destGUID and not DataToColor:UnitIsTapDenied(DataToColor.C.unitTarget) and DataToColor.eligibleKillCredit[destGUID] == nil then
                DataToColor.eligibleKillCredit[destGUID] = true
                --DataToColor:Print("Kill Credit added(done): ", destGUID)
            end

            DataToColor.CombatDamageDoneQueue:push(DataToColor:getGuidFromUUID(destGUID))
            DataToColor.lastDamageDoneTime = DataToColor.globalTime

            if playerDamageMiss[subEvent] then
                local missType = select(-2, ...)
                if type(missType) == "boolean" then -- some spells has 3 args like Charge Stun
                    missType = select(-3, ...)
                end
                if not DataToColor.IsSecret(missType) and missType ~= nil then
                    DataToColor.CombatMissTypeQueue:push(miss_type[missType])
                end
                --DataToColor:Print(subEvent, " ", missType, " ", miss_type[missType])
            end
        end

        if playerMeleeSwing[subEvent] then
            local _, _, _, _, _, _, _, _, _, isOffHand = select(12, ...)
            if DataToColor.IsSecret(isOffHand) then isOffHand = false end
            if not isOffHand then
                --DataToColor:Print("Normal Main Hand Melee Swing detected")
                DataToColor.lastMainHandMeleeSwing = DataToColor.globalTime
            end
        end

        if playerSummon[subEvent] and destGUID ~= "" then
            local guid = DataToColor:getGuidFromUUID(destGUID)
            DataToColor.playerPetSummons[guid] = true
            DataToColor.playerPetSummons[destGUID] = true
            --DataToColor:Print("Summoned Pet added: ", destGUID)
        end
    end

    -- Track when hostile NPCs summon creatures (totems, pets, etc.)
    -- Method 1: SPELL_SUMMON from hostile NPC (works in some client versions)
    if playerSummon[subEvent] and destGUID ~= "" and
        band(sourceFlags, COMBATLOG_OBJECT_REACTION_HOSTILE) > 0 and
        band(sourceFlags, COMBATLOG_OBJECT_TYPE_NPC) > 0 then
        -- destGUID is the summoned creature (totem), destName from destructuring
        DataToColor.EnemySummonQueue:push(DataToColor:getGuidFromUUID(destGUID))
        if destName then
            DataToColor:PushTotemName(destName)
            --DataToColor:Print("Enemy summon detected: ", destName, " GUID: ", destGUID)
        end
    end

    -- Method 2: SPELL_AURA_APPLIED from hostile Guardian to player (Classic 1.14.x)
    -- In Classic, NPC totems appear as "Guardian" type (0x2000) and apply auras to the player
    if auraApplied[subEvent] and sourceGUID ~= "" and
        band(sourceFlags, COMBATLOG_OBJECT_REACTION_HOSTILE) > 0 and
        band(sourceFlags, COMBATLOG_OBJECT_TYPE_GUARDIAN) > 0 and
        destGUID == DataToColor.playerGUID then
        -- sourceGUID is the totem that applied the debuff, sourceName from destructuring
        DataToColor.EnemySummonQueue:push(DataToColor:getGuidFromUUID(sourceGUID))
        if sourceName then
            DataToColor:PushTotemName(sourceName)
            --DataToColor:Print("Enemy totem detected: ", sourceName, " GUID: ", sourceGUID)
        end
    end

    -- petGUID first, the way the damage taken branch above already does it.
    -- playerPetSummons is only ever filled by a SPELL_SUMMON row seen live, and it
    -- is emptied on every reinit, so a pet that was already out when the addon
    -- loaded - login, /reload, a loading screen - is not in it and every point of
    -- its damage used to be dropped here.
    if sourceGUID == DataToColor.petGUID or
        DataToColor.playerPetSummons[sourceGUID] then
        if playerDamageDone[subEvent] and destGUID ~= "" then
            -- Same kill credit rule as the player's own damage above. Without it a
            -- mob the pet killed on its own is never queued by unitDied, so the
            -- corpse is never reported as lootable.
            local targetGuid = UnitGUID(DataToColor.C.unitTarget)
            if targetGuid == destGUID and not DataToColor:UnitIsTapDenied(DataToColor.C.unitTarget) and DataToColor.eligibleKillCredit[destGUID] == nil then
                DataToColor.eligibleKillCredit[destGUID] = true
                --DataToColor:Print("Kill Credit added(pet): ", destGUID)
            end

            DataToColor.CombatDamageDoneQueue:push(DataToColor:getGuidFromUUID(destGUID))
        end
    end

    if unitDied[subEvent] and destGUID ~= "" then
        if band(destFlags, COMBATLOG_OBJECT_TYPE_NPC) > 0 and DataToColor.eligibleKillCredit[destGUID] then
            if DataToColor.ForeverReportKill then
                DataToColor:ForeverReportKill(DataToColor:getGuidFromUUID(destGUID), true)
            else
                DataToColor.CombatCreatureDiedQueue:push(DataToColor:getGuidFromUUID(destGUID))
                DataToColor.lastLoot = DataToColor.C.Loot.Corpse
                DataToColor.sessionKillCount = DataToColor.sessionKillCount + 1
            end
            --DataToColor:Print(subEvent, " ", destGUID, " ", DataToColor:getGuidFromUUID(destGUID))
            DataToColor.eligibleKillCredit[destGUID] = nil
        elseif destGUID == DataToColor.playerGUID then
            DataToColor.CombatCreatureDiedQueue:push(16777215)
            --DataToColor:Print(subEvent, " player Death ", destGUID, " 16777215")
        elseif DataToColor.playerPetSummons[destGUID] then
            local guid = DataToColor:getGuidFromUUID(destGUID)
            DataToColor.playerPetSummons[guid] = nil
            DataToColor.playerPetSummons[destGUID] = nil
            --DataToColor:Print("Summoned Pet removed: ", destGUID)
        else
            --DataToColor:Print(subEvent, " ignored ", destGUID)
        end
    end
end

-- 2.5.6 appended a fourth argument to UNIT_SPELLCAST_SUCCEEDED and _FAILED, nil in
-- every sample, so select(-1) reads that instead of the id. The nil does not fault at
-- the event - PushCastEvent coerces it - it faults a frame later in the pixel loop,
-- which is why the report reads as an occasional rshift error.
--
-- Measured payloads, excluding the event AceEvent passes as the first vararg:
--   4.3.4   unit, name, rank, lineID, spellID
--   1.14.2  unit, castGUID, spellID
--   2.5.3   unit, castGUID, spellID
--   2.5.6   unit, castGUID, spellID, nil
--
-- The id is the last numeric argument on all four, so read it by shape rather than by
-- client: a fixed index cannot serve both layouts, and 2.5.3 and 2.5.6 disagree while
-- sharing WOW_PROJECT_ID 5. UNIT_SPELLCAST_SENT carries no id on 4.3.4 and yields its
-- lineID here, which is what select(-1) has always returned there.
local function CastEventSpellId(...)
    for i = select("#", ...), 1, -1 do
        local v = select(i, ...)
        if type(v) == "number" then return v end
    end
    return 0
end

function DataToColor:OnUnitSpellCastSent(...)
    --print(...)
    local unit = select(2, ...)
    local spellId = CastEventSpellId(...)
    if unit ~= DataToColor.C.unitPlayer then return end

    DataToColor.lastCastEvent = CAST_SENT
    DataToColor.uiErrorMessageTime = DataToColor.globalTime
    DataToColor.lastCastSpellId = spellId
    PushCastEvent(spellId, EVENT_CODE_CAST_SENT)
end

local BATTLE_SHOUT_IDS = {
    [6673] = true, [5242] = true, [6192] = true,
    [11549] = true, [11550] = true, [11551] = true, [25289] = true,
}

function DataToColor:OnUnitSpellCastSucceeded(...)
    --print(...)
    local unit = select(2, ...)
    local spellId = CastEventSpellId(...)
    if unit ~= DataToColor.C.unitPlayer then return end

    if spellId and BATTLE_SHOUT_IDS[spellId] then
        DataToColor.selfBattleShoutUntil = GetTime() + 165
    end

    DataToColor.lastCastEvent = CAST_SUCCESS
    DataToColor.uiErrorMessageTime = DataToColor.globalTime
    DataToColor.lastCastSpellId = spellId
    PushCastEvent(spellId, EVENT_CODE_CAST_SUCCESS)
    DataToColor:InvalidateActionUseableCache()
end

function DataToColor:OnUnitSpellCastFailed(...)
    --print(...)
    local unit = select(2, ...)
    local spellId = CastEventSpellId(...)
    if unit ~= DataToColor.C.unitPlayer then return end

    DataToColor.lastCastEvent = DataToColor.uiErrorMessage
    DataToColor.uiErrorMessageTime = DataToColor.globalTime
    DataToColor.lastCastSpellId = spellId
    PushCastEvent(spellId, DataToColor.uiErrorMessage)
end

function DataToColor:OnUnitSpellCastChannelStart(event, unit, castGUID, spellID)
    if unit ~= DataToColor.C.unitPlayer then return end
    DataToColor.channeling = true
end

function DataToColor:OnUnitSpellCastChannelStop(event, unit, castGUID, spellID)
    if unit ~= DataToColor.C.unitPlayer then return end
    DataToColor.channeling = false
end

function DataToColor:SoM_OnCastSuccess(event, unitTarget, castGuid, spellId)
    if unitTarget ~= DataToColor.C.unitPlayer then return end
    som_spellId = spellId or 0
    if DataToColor.IsForever and DataToColor.IsForever() then
        self:OnUnitSpellCastSucceeded(event, unitTarget, castGuid, spellId)
    end
end

function DataToColor:SoM_OnCastStart(event, unitTarget, castGuid, spellId)
    if unitTarget ~= DataToColor.C.unitPlayer then return end
    som_spellId = spellId or 0
    PushCastEvent(spellId, EVENT_CODE_CAST_START)
end

function DataToColor:SoM_OnCastFailed(event, unitTarget, castGuid, spellId)
    if unitTarget ~= DataToColor.C.unitPlayer then return end
    som_spellId = spellId or 0
end

function DataToColor:OnLootReady(autoloot)
    if not DataToColor.lootWindowActiveForSeq then
        DataToColor.lootWindowActiveForSeq = true
        DataToColor.lootOpenSeq = ((DataToColor.lootOpenSeq or 0) + 1) % 16000
        if DataToColor.lootOpenSeq == 0 then
            DataToColor.lootOpenSeq = 1
        end
    end
    DataToColor.lastLoot = DataToColor.C.Loot.Ready
    -- FasterLooting / SpeedyAutoLoot community pattern: immediately take all loot slots on LOOT_READY
    if not (IsShiftKeyDown and IsShiftKeyDown()) and GetNumLootItems and LootSlot then
        local n = GetNumLootItems() or 0
        for i = n, 1, -1 do
            pcall(LootSlot, i)
            if ConfirmLootSlot then pcall(ConfirmLootSlot, i) end
        end
    end
end

function DataToColor:OnLootClosed(event)
    DataToColor.lootWindowActiveForSeq = false
    DataToColor.lastLoot = DataToColor.C.Loot.Closed
    DataToColor.lastLootResetStart = DataToColor.globalTime
    --DataToColor:Print("OnLootClosed:"..DataToColor.lastLoot)

    -- Update BitCache loot frame state
    if DataToColor.BitCache and DataToColor.BitCache.bits3 then
        DataToColor.BitCache.bits3.lootFrameShown = false
    end
end

function DataToColor:OnBagUpdate(event, containerID)
    if containerID >= 0 and containerID <= NUM_BAG_SLOTS then
        DataToColor.bagQueue:push(containerID)
        DataToColor:InitInventoryQueue(containerID)

        if containerID >= 1 then
            local invID = ContainerIDToInventoryID(containerID)
            --DataToColor:Print("OnBagUpdate "..containerID.." invID "..invID)
            DataToColor.equipmentQueue:push(invID)
        end
    end

    -- Update BitCache on bag close (recheck since other bags may still be open)
    if event == "BAG_CLOSED" and DataToColor.BitCache and DataToColor.BitCache.bits3 then
        DataToColor.BitCache.bits3.anyBagOpen = DataToColor:AnyBagOpen()
    end
    --DataToColor:Print("OnBagUpdate "..containerID)
end

function DataToColor:OnMerchantShow(event)
    DataToColor.merchantOpen = true
    DataToColor.gossipQueue:push(MERCHANT_SHOW_V)
end

function DataToColor:OnMerchantClosed(event)
    DataToColor.merchantOpen = false
    DataToColor.gossipQueue:push(MERCHANT_CLOSED_V)
end

function DataToColor:OnPlayerTargetChanged(event)
    DataToColor.targetChanged = true

    -- Push target name via unified TextQueue (only for players, NPCs use CreatureDB)
    if UnitIsPlayer(DataToColor.C.unitTarget) then
        local targetName = UnitName(DataToColor.C.unitTarget)
        if targetName then
            DataToColor:PushTargetName(targetName)
        end
    end

    -- Update BitCache target state
    if DataToColor.BitCache and DataToColor.BitCache.updateTarget then
        DataToColor.BitCache.updateTarget()
        DataToColor.BitCache.updateTargetTarget()
    end

    -- Update AuraCache for target
    if DataToColor.AuraCache and DataToColor.AuraCache.refresh then
        DataToColor.AuraCache.refresh("target")
    end
end

function DataToColor:OnPlayerEquipmentChanged(event, equipmentSlot, hasCurrent)
    DataToColor.equipmentQueue:push(equipmentSlot)

    -- Swapping gear changes durability without raising UPDATE_INVENTORY_DURABILITY,
    -- so cells 54 and 116 have to be recomputed from here.
    DataToColor:InvalidateDurabilityCache()
    --local c = hasCurrent and 1 or 0
    --DataToColor:Print("OnPlayerEquipmentChanged "..equipmentSlot.." -> "..c)
end

--[[
function DataToColor:OnGossipShow(event)
    local options = GetGossipOptions()
    if not options then
        return
    end

    DataToColor.gossipQueue:push(GOSSIP_START)

    local count = #options
    for i, v in pairs(options) do
        local hash = 10000 * count + 100 * i + DataToColor.C.GossipIcon[v.icon]
        --DataToColor:Print(i .. " " .. v.icon .. " " .. DataToColor.C.GossipIcon[v.icon] .. " " .. v.name .. " " .. hash)
        DataToColor.gossipQueue:push(hash)
    end
    DataToColor.gossipQueue:push(GOSSIP_END)
end
]]--

function DataToColor:OnSpellsChanged(event)
    -- Rebuild the spellbook map first so anything below (range cache,
    -- cast-time queue) resolves spell IDs/textures against fresh data.
    -- Without this the icon->id map can be stale if the addon loaded
    -- before SPELLS_CHANGED has fully synced — symptom: Warlock spell
    -- range bit never sets, both Pull and Combat goals fail until /reload.
    -- PopulateSpellBookInfo also calls PopulateSpellInRangeNames at the end.
    DataToColor:PopulateSpellBookInfo()
    DataToColor:InitTalentQueue()
    DataToColor:InitSpellBookQueue()
    -- Talents/glyphs/spec changes land here and can move a spell's cost.
    -- No-op unless the client needs the tooltip scraper (4.3.4 / 5.4.8).
    DataToColor.InvalidateSpellPowerCostCache()
    DataToColor:InitActionBarCostQueue()
    DataToColor:InitActionBarCastTimeQueue()
    DataToColor:InvalidateCurrentActionCache()
    DataToColor:InvalidateActionUseableCache()
end

function DataToColor:OnNeutralFactionSelect(event)
    -- Refreshes CHARACTER_FACTION_ID and with it cell 46.
    DataToColor:DetectPlayerCharacter()
end

function DataToColor:ActionbarSlotChanged(event, slot)
    if slot and slot <= DataToColor.C.MAX_ACTIONBAR_SLOT then
        if HasAction(slot) then
            DataToColor:populateActionbarCost(slot)
        end
        -- Always publish cast time (0 when slot is empty) so the bot clears stale state on removal.
        DataToColor:populateActionbarCastTime(slot)
        -- Check for texture change (works for both add and remove)
        DataToColor:CheckActionBarTextureChange(slot)
    end
    DataToColor:InvalidateCurrentActionCache()
    DataToColor:InvalidateActionUseableCache()
end

function DataToColor:CorpseInRangeEvent(event)
    DataToColor.corpseInRange = 2
end

function DataToColor:CorpseOutOfRangeEvent(event)
    DataToColor.corpseInRange = 0
end

function DataToColor:ChatMessageOpeningEvent(event, ...)
    local _, playerName, _, _, playerName2 = ...
    local function isempty(s)
        return s == nil or s == ''
    end

    if isempty(playerName) and isempty(playerName2) then
        DataToColor.lastCastEvent = CAST_SUCCESS
        DataToColor.uiErrorMessage = CAST_SUCCESS
        DataToColor.uiErrorMessageTime = DataToColor.globalTime
    end
end

function DataToColor:OnPetChanged(event, unit)
    if unit == DataToColor.C.unitPlayer then
        DataToColor.petGUID = UnitGUID(DataToColor.C.unitPet)
        DataToColor:InvalidatePetNameCache()
    end

    -- Update BitCache pet state
    if DataToColor.BitCache and DataToColor.BitCache.updatePet then
        DataToColor.BitCache.updatePet()
    end

    -- Update AuraCache for pet
    if DataToColor.AuraCache and DataToColor.AuraCache.refresh then
        DataToColor.AuraCache.refresh("pet")
    end
end

function DataToColor:OnZoneChanged(event)
    DataToColor.map = C_Map.GetBestMapForUnit(DataToColor.C.unitPlayer)
end

function DataToColor:OnLeftCombat()
    if DataToColor.SetRegenCombat then DataToColor:SetRegenCombat(false) end
    -- Update BitCache combat state (player left combat)
    if DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.playerInCombat = false
    end
    DataToColor:InvalidateActionUseableCache()
end

function DataToColor:AutoFollowBegin()
    DataToColor.autoFollow = true
end

function DataToColor:AutoFollowEnd()
    DataToColor.autoFollow = false
end

function DataToColor:PlayerStartedMoving()
    DataToColor.moving = true
end

function DataToColor:PlayerStoppedMoving()
    DataToColor.moving = false
end

function DataToColor:OnBindingsChanged()
    -- Check for changed bindings and push only the differences
    DataToColor:CheckBindingChanges()
end

function DataToColor:OnMessageWhisper(event, msg, author)
    DataToColor:PushChatMessage(DataToColor.TextCommand.ChatWhisper, author, msg)
end

function DataToColor:OnMessageSay(event, msg, author)
    DataToColor:PushChatMessage(DataToColor.TextCommand.ChatSay, author, msg)
end

function DataToColor:OnMessageYell(event, msg, author)
    DataToColor:PushChatMessage(DataToColor.TextCommand.ChatYell, author, msg)
end

function DataToColor:OnMessageEmote(event, msg, author)
    DataToColor:PushChatMessage(DataToColor.TextCommand.ChatEmote, author, msg)
end

function DataToColor:OnMessageParty(event, msg, author)
    DataToColor:PushChatMessage(DataToColor.TextCommand.ChatParty, author, msg)
end

function DataToColor:OnShapeshiftChanged(event)
    DataToColor:InvalidateShapeshiftCache()
end

function DataToColor:OnPlayerSoftInteractChanged(event, old, new)
    DataToColor.softInteractGuid = new
    --print(event, old, "vs", new, DataToColor:getGuidFromUUID(new), DataToColor:getNpcIdFromUUID(new))

    -- Update BitCache soft interact state
    if DataToColor.BitCache and DataToColor.BitCache.updateSoftInteract then
        DataToColor.BitCache.updateSoftInteract()
    end

    -- Update AuraCache for soft interact target
    if DataToColor.AuraCache and DataToColor.AuraCache.refresh then
        DataToColor.AuraCache.refresh("softinteract")
    end
end

local CORPSE_RETRIEVAL_DISTANCE = 40

-----------------------------------------------------------------------------
-- Begin Event Section -- -- Begin Event Section -- -- Begin Event Section --
-- Begin Event Section -- -- Begin Event Section -- -- Begin Event Section --
-- Begin Event Section -- -- Begin Event Section -- -- Begin Event Section --
-- Begin Event Section -- -- Begin Event Section -- -- Begin Event Section --
-----------------------------------------------------------------------------
function DataToColor:HandlePlayerInteractionEvents()
    -- Handles group accept/decline
    if DataToColor.DATA_CONFIG.ACCEPT_PARTY_REQUESTS or DataToColor.DATA_CONFIG.DECLINE_PARTY_REQUESTS then
        DataToColor:HandlePartyInvite()
    end
    -- Handles item repairs when talking to item repair NPC
    if DataToColor.DATA_CONFIG.AUTO_REPAIR_ITEMS then
        DataToColor:RepairItems()
    end
    -- Resurrect player
    if DataToColor.DATA_CONFIG.AUTO_RESURRECT then
        DataToColor:ResurrectPlayer()
    end
end

-- Declines/Accepts Party Invites.
function DataToColor:HandlePartyInvite()
    if DataToColor.globalTime % 500 == 1 then
        -- Declines party invite if configured to decline
        if DataToColor.DATA_CONFIG.DECLINE_PARTY_REQUESTS then
            DeclineGroup()
        else if DataToColor.DATA_CONFIG.ACCEPT_PARTY_REQUESTS then
                AcceptGroup()
            end
        end
        -- Hides the party invite pop-up regardless of whether we accept it or not
        StaticPopup_Hide("PARTY_INVITE")
    end
end

-- Repairs items if they are broken
function DataToColor:RepairItems()
    if DataToColor.globalTime % 25 == 1 then
        local cost = GetRepairAllCost()
        if CanMerchantRepair() and cost > 0 and GetMoney() >= cost then
            RepairAllItems()
        end
    end
end

-- Step119 (fafa 2026-12-01): industry-standard auto spirit release & safe-edge corpse recovery.
-- Hold Shift to temporarily pause manual override; retrieves corpse right at CORPSE_IN_RANGE (~30-35 yd).
function DataToColor:ResurrectPlayer()
    if not UnitIsDeadOrGhost("player") then
        if DataToColor.corpseInRange ~= 0 then
            DataToColor.corpseInRange = 0
        end
        return
    end
    if DataToColor.globalTime % 25 ~= 1 then
        return
    end
    if IsShiftKeyDown and IsShiftKeyDown() then
        return
    end
    -- Accept friendly resurrection popup first if present
    if StaticPopup1 and StaticPopup1:IsShown() and
        (StaticPopup1.which == "RESURRECT" or StaticPopup1.which == "RESURRECT_NO_SICKNESS") then
        if AcceptResurrect then
            pcall(AcceptResurrect)
        end
        return
    end
    if not UnitIsGhost("player") then
        pcall(RepopMe)
        return
    end
    local popupRecover = StaticPopup1 and StaticPopup1:IsShown() and StaticPopup1.which == "RECOVER_CORPSE"
    if DataToColor.corpseInRange == 2 or popupRecover then
        local delay = GetCorpseRecoveryDelay and (GetCorpseRecoveryDelay() or 0) or 0
        if delay <= 0 then
            pcall(RetrieveCorpse)
        end
    end
end

-------------------------------------------------------------------------------
-- BitCache Event Handlers
-- These delegate to BitCache update functions to keep event registration centralized
-------------------------------------------------------------------------------

function DataToColor:OnUnitTarget_BitCache(event, unit)
    if DataToColor.BitCache and DataToColor.BitCache.updateTargetTarget then
        if unit == "target" then
            DataToColor.BitCache.updateTargetTarget()
        elseif unit == "focus" or unit == DataToColor.C.unitFocus then
            DataToColor.BitCache.updateFocus()
        elseif unit == "pet" then
            DataToColor.BitCache.updatePet()
        end
    end
end

function DataToColor:OnMouseoverChanged_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.updateMouseover then
        DataToColor.BitCache.updateMouseover()
    end
    if DataToColor.AuraCache and DataToColor.AuraCache.refresh then
        DataToColor.AuraCache.refresh("mouseover")
    end
end

function DataToColor:OnFocusChanged_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.updateFocus then
        DataToColor.BitCache.updateFocus()
    end
    if DataToColor.AuraCache and DataToColor.AuraCache.refresh then
        DataToColor.AuraCache.refresh(DataToColor.C.unitFocus)
    end
end

--------------------------------------------------------------------------------
-- Forever 1.60.1 fallbacks (patterns borrowed from GearInsight_Forever / TopRowColor / DBM)
--  * combat state: PLAYER_REGEN_DISABLED/ENABLED event state OR secret-safe API reads
--  * kill credit: a tracked, live, attackable target that turns dead, or XP gained
--    shortly after fighting it. Deduplicated so CLEU UNIT_DIED (when readable) and the
--    fallbacks never double count the same corpse.
--------------------------------------------------------------------------------
local regenCombat = false
local rawRegenCombat = false
local rawRegenFired = false
local aceRegenFired = false
local unitCombatFired = false
local lastUnitCombatTime = 0
local fkTrackedPacked, fkTrackedTime = 0, 0
local fkReported, fkReportedCount = {}, 0
local fkLastXP, fkLastLevel = nil, nil

-- Forever 1.60.1 raw event frame (same pattern as GearInsight_Forever / CombatIndicator,
-- independent of AceEvent / IsEventSupported).
local foreverCombatFrame = CreateFrame("Frame")
pcall(foreverCombatFrame.RegisterEvent, foreverCombatFrame, "PLAYER_REGEN_DISABLED")
pcall(foreverCombatFrame.RegisterEvent, foreverCombatFrame, "PLAYER_REGEN_ENABLED")
pcall(foreverCombatFrame.RegisterEvent, foreverCombatFrame, "UNIT_COMBAT")
foreverCombatFrame:SetScript("OnEvent", function(_, ev, unit, action)
    if ev == "PLAYER_REGEN_DISABLED" then
        rawRegenCombat = true
        rawRegenFired = true
        if DataToColor.BitCache and DataToColor.BitCache.bits1 then
            DataToColor.BitCache.bits1.playerInCombat = true
        end
    elseif ev == "PLAYER_REGEN_ENABLED" then
        rawRegenCombat = false
        regenCombat = false
        lastUnitCombatTime = 0
        if DataToColor.BitCache and DataToColor.BitCache.bits1 then
            DataToColor.BitCache.bits1.playerInCombat = false
        end
    elseif ev == "UNIT_COMBAT" then
        if unit == "player" or unit == "target" then
            unitCombatFired = true
            lastUnitCombatTime = GetTime()
            if unit == "target" then
                DataToColor.lastMainHandMeleeSwing = DataToColor.globalTime
            end
        end
    end
end)

local fkCombatAttackers = {}
local fkLastAttackerPoll = 0
local fkLastMultiRefresh = 0

function DataToColor:SetRegenCombat(v)
    regenCombat = v and true or false
    if v then
        aceRegenFired = true
    else
        rawRegenCombat = false
        lastUnitCombatTime = 0
        fkCombatAttackers = {}
        fkLastMultiRefresh = 0
    end
end

function DataToColor:PlayerInCombatSafe()
    if regenCombat or rawRegenCombat then return true end
    if DataToColor.SafeFlag(UnitAffectingCombat, DataToColor.C.unitPlayer) then return true end
    if DataToColor.SafeFlag(InCombatLockdown) then return true end
    if DataToColor.IsForever and DataToColor.IsForever() and lastUnitCombatTime > 0 then
        if GetTime() - lastUnitCombatTime < 3.5 then
            if DataToColor.SafeFlag(UnitExists, DataToColor.C.unitTarget) == true and
                DataToColor.SafeFlag(UnitIsDead, DataToColor.C.unitTarget) == false and
                DataToColor.SafeFlag(UnitCanAttack, DataToColor.C.unitPlayer, DataToColor.C.unitTarget) == true then
                return true
            end
        end
    end
    return false
end

local function UpdateForeverDiagTrigger()
    local t = DataToColor.customTrigger1
    if not t then return end
    local okUac, rawUac = pcall(UnitAffectingCombat, DataToColor.C.unitPlayer)
    local okIcl, rawIcl = pcall(InCombatLockdown)
    local uacSecret = okUac and DataToColor.IsSecret(rawUac)
    local iclSecret = okIcl and DataToColor.IsSecret(rawIcl)
    local uacTrue = okUac and not uacSecret and (rawUac == true or rawUac == 1)
    local iclTrue = okIcl and not iclSecret and (rawIcl == true or rawIcl == 1)
    local targetCombat = DataToColor.SafeFlag(UnitAffectingCombat, DataToColor.C.unitTarget) == true
    local bit14 = DataToColor.BitCache and DataToColor.BitCache.bits1 and DataToColor.BitCache.bits1.playerInCombat

    -- Query.lua CustomTrigger computes t[0] + sum((t[i] or 0)^i), so bit i uses 2 (except bit 0 uses 1).
    -- Bits 0..7: Forever combat diagnostics; Bits 8..14: 7-bit integer ThreatScore (0..127, 10 = 1.0 same-level mob).
    t[0] = 1                                       -- bit 0 (1): new Lua loaded
    t[1] = rawRegenFired and 2 or 0                -- bit 1 (2): raw PLAYER_REGEN_DISABLED ever fired
    t[2] = aceRegenFired and 2 or 0                -- bit 2 (4): Ace OnEnteredCombat ever fired
    t[3] = rawRegenCombat and 2 or 0               -- bit 3 (8): rawRegenCombat currently true
    t[4] = uacTrue and 2 or 0                      -- bit 4 (16): UnitAffectingCombat("player") == true
    t[5] = uacSecret and 2 or 0                    -- bit 5 (32): UnitAffectingCombat("player") is secret
    t[6] = iclTrue and 2 or 0                      -- bit 6 (64): InCombatLockdown() == true
    t[7] = iclSecret and 2 or 0                    -- bit 7 (128): InCombatLockdown() is secret
end

local function SetForeverThreatScore(score)
    local t = DataToColor.customTrigger1
    if not t then return end
    local v = math.floor((tonumber(score) or 0) + 0.5)
    if v < 0 then v = 0 elseif v > 127 then v = 127 end
    for b = 0, 6 do
        local bitSet = (math.floor(v / (2 ^ b)) % 2) == 1
        t[8 + b] = bitSet and 2 or 0
    end
end

-- Cell 74 upper bits 15..23: live open-API environment telemetry (IsResting + out-of-combat C_NamePlate counts)
local function SetForeverEnvBits(isResting, hostileCnt, neutralCnt)
    local t = DataToColor.customTrigger1
    if not t then return end
    t[15] = isResting and 2 or 0
    local h = math.floor(tonumber(hostileCnt) or 0)
    if h < 0 then h = 0 elseif h > 15 then h = 15 end
    for b = 0, 3 do
        local bitSet = (math.floor(h / (2 ^ b)) % 2) == 1
        t[16 + b] = bitSet and 2 or 0
    end
    local n = math.floor(tonumber(neutralCnt) or 0)
    if n < 0 then n = 0 elseif n > 15 then n = 15 end
    for b = 0, 3 do
        local bitSet = (math.floor(n / (2 ^ b)) % 2) == 1
        t[20 + b] = bitSet and 2 or 0
    end
end

local fkLastEnvPoll = 0
local function ForeverPollEnvNameplates()
    local now = GetTime and GetTime() or 0
    if (now - fkLastEnvPoll) < 0.25 then return end
    fkLastEnvPoll = now

    local isRest = false
    if type(IsResting) == "function" then
        local okR, valR = pcall(IsResting)
        if okR and valR == true then isRest = true end
    end

    local hostileCnt, neutralCnt, tappedCnt = 0, 0, 0
    local mobs = {}
    local uiW = (UIParent and UIParent.GetWidth and UIParent:GetWidth()) or 1920
    local uiH = (UIParent and UIParent.GetHeight and UIParent:GetHeight()) or 1080
    if uiW <= 0 then uiW = 1920 end
    if uiH <= 0 then uiH = 1080 end

    if C_NamePlate and type(C_NamePlate.GetNamePlates) == "function" then
        local okP, plates = pcall(C_NamePlate.GetNamePlates)
        if okP and type(plates) == "table" then
            for _, frame in ipairs(plates) do
                local u = frame and (frame.namePlateUnitToken or (frame.UnitFrame and frame.UnitFrame.unit))
                if type(u) == "string" and DataToColor.SafeFlag(UnitExists, u) == true then
                    local dead = DataToColor.SafeFlag(UnitIsDeadOrGhost, u) == true
                    local isPlayer = DataToColor.SafeFlag(UnitIsPlayer, u) == true
                    local canAtk = DataToColor.SafeFlag(UnitCanAttack, DataToColor.C.unitPlayer, u) == true
                    if not dead and not isPlayer and canAtk then
                        local tapped = DataToColor.SafeFlag(DataToColor.UnitIsTapDenied, DataToColor, u) == true
                        if tapped then
                            tappedCnt = tappedCnt + 1
                        else
                            local react = 4
                            if type(UnitReaction) == "function" then
                                local okRe, rv = pcall(UnitReaction, u, DataToColor.C.unitPlayer)
                                if okRe and type(rv) == "number" and not DataToColor.IsSecret(rv) then
                                    react = rv
                                end
                            end
                            local isHostile = react <= 2
                            if isHostile then
                                hostileCnt = hostileCnt + 1
                            else
                                neutralCnt = neutralCnt + 1
                            end
                            local npcId = 0
                            local okG, guid = pcall(UnitGUID, u)
                            if okG and type(guid) == "string" and not DataToColor.IsSecret(guid) then
                                local idStr = guid:match("^Creature%-%d+%-%d+%-%d+%-%d+%-(%d+)%-")
                                    or guid:match("-(%d+)-%x+$")
                                npcId = tonumber(idStr) or 0
                            end
                            local lvl = 0
                            local okL, rawL = pcall(UnitLevel, u)
                            if okL and type(rawL) == "number" and not DataToColor.IsSecret(rawL) then
                                lvl = rawL
                            end
                            local hpPct = 100
                            local okH, curH = pcall(UnitHealth, u)
                            local okM, maxH = pcall(UnitHealthMax, u)
                            if okH and okM and type(curH) == "number" and type(maxH) == "number"
                                and not DataToColor.IsSecret(curH) and not DataToColor.IsSecret(maxH) and maxH > 0 then
                                hpPct = math.floor((curH * 100) / maxH)
                            end
                            local distCode = 3
                            if DataToColor.SafeFlag(CheckInteractDistance, u, 3) == true then
                                distCode = 1
                            elseif DataToColor.SafeFlag(CheckInteractDistance, u, 4) == true then
                                distCode = 2
                            end
                            local sx, sy = 500, 500
                            if frame.GetCenter then
                                local okC, cx, cy = pcall(frame.GetCenter, frame)
                                if okC and type(cx) == "number" and type(cy) == "number" then
                                    sx = math.max(0, math.min(999, math.floor((cx / uiW) * 1000)))
                                    sy = math.max(0, math.min(999, math.floor((1 - (cy / uiH)) * 1000)))
                                end
                            end
                            mobs[#mobs + 1] = {
                                npcId = npcId, lvl = lvl, hpPct = hpPct,
                                hostile = isHostile, dist = distCode, sx = sx, sy = sy
                            }
                        end
                    end
                end
            end
        end
    end

    SetForeverEnvBits(isRest, hostileCnt, neutralCnt)

    table.sort(mobs, function(a, b)
        if a.dist ~= b.dist then return a.dist < b.dist end
        if a.hostile ~= b.hostile then return a.hostile end
        return a.hpPct < b.hpPct
    end)
    local parts = {}
    local lim = math.min(#mobs, 8)
    for i = 1, lim do
        local m = mobs[i]
        parts[#parts + 1] = tostring(m.npcId) .. ":" .. tostring(m.lvl) .. ":" .. tostring(m.hpPct)
            .. ":" .. (m.hostile and "H" or "N") .. ":" .. tostring(m.dist)
            .. ":" .. tostring(m.sx) .. ":" .. tostring(m.sy)
    end
    DataToColor.foreverEnvSummary = (isRest and "1" or "0") .. "," .. tostring(hostileCnt)
        .. "," .. tostring(neutralCnt) .. "," .. tostring(tappedCnt)
        .. "," .. table.concat(parts, "|")
end

local function ComputeUnitThreatWeight(u, playerLevel)
    local mLvl = nil
    if type(UnitLevel) == "function" then
        local okL, rawL = pcall(UnitLevel, u)
        if okL and type(rawL) == "number" and not DataToColor.IsSecret(rawL) then
            mLvl = rawL
        end
    end
    local w
    if mLvl == nil then
        w = 10.0 -- fail-safe: assume same level if unknown
    elseif mLvl < 0 then
        w = 30.0 -- skull / boss
    else
        local diff = mLvl - playerLevel
        if diff >= 2 then
            w = 22.0
        elseif diff == 1 then
            w = 15.0
        elseif diff == 0 then
            w = 10.0
        elseif diff == -1 then
            w = 6.0
        elseif diff == -2 then
            w = 4.0
        else
            w = 2.5
        end
    end
    if type(UnitClassification) == "function" then
        local okC, cls = pcall(UnitClassification, u)
        if okC and type(cls) == "string" and not DataToColor.IsSecret(cls) then
            if cls == "worldboss" then
                w = w * 5.0
            elseif cls == "elite" or cls == "rareelite" then
                w = w * 2.5
            end
        end
    end
    return w
end

function DataToColor:ForeverReportKill(packed, confirmed)
    if type(packed) ~= "number" or packed <= 0 then return end
    local now = GetTime()
    local last = fkReported[packed]
    if last and now - last < 30 then return end
    if fkReportedCount > 100 then
        fkReported, fkReportedCount = {}, 0
    end
    fkReported[packed] = now
    fkReportedCount = fkReportedCount + 1
    if packed == fkTrackedPacked then
        fkTrackedPacked, fkTrackedTime = 0, 0
    end
    DataToColor.CombatDamageDoneQueue:push(packed)
    DataToColor.CombatCreatureDiedQueue:push(packed)
    DataToColor.lastLoot = DataToColor.C.Loot.Corpse
    DataToColor.sessionKillCount = (DataToColor.sessionKillCount or 0) + 1
end

local function ForeverPollCombatAttackers()
    if not DataToColor:PlayerInCombatSafe() then
        SetForeverThreatScore(0)
        return
    end
    local now = GetTime()
    if now - fkLastAttackerPoll < 0.25 then return end
    fkLastAttackerPoll = now

    local playerLevel = 1
    if type(UnitLevel) == "function" then
        local okPL, pl = pcall(UnitLevel, DataToColor.C.unitPlayer)
        if okPL and type(pl) == "number" and not DataToColor.IsSecret(pl) and pl > 0 then
            playerLevel = pl
        end
    end

    local liveNow = {}
    local liveCount = 0
    local totalThreat = 0.0

    local function checkUnit(u)
        if DataToColor.SafeFlag(UnitExists, u) ~= true then return end
        if DataToColor.SafeFlag(UnitIsPlayer, u) == true then return end
        if DataToColor.SafeFlag(UnitCanAttack, DataToColor.C.unitPlayer, u) ~= true then return end
        local guid = UnitGUID(u)
        if not guid or DataToColor.IsSecret(guid) then return end
        local packed = DataToColor:getGuidFromUUID(guid)
        if type(packed) ~= "number" or packed <= 0 then return end

        local isDead = DataToColor.SafeFlag(UnitIsDead, u)
        if isDead == true then
            if fkCombatAttackers[packed] then
                fkCombatAttackers[packed] = nil
                DataToColor:ForeverReportKill(packed, false)
            end
            return
        end

        if DataToColor.SafeFlag(UnitAffectingCombat, u) == true then
            local targetingMe = DataToColor.SafeFlag(UnitIsUnit, u .. "target", DataToColor.C.unitPlayer) == true
            local closeHostile = DataToColor.SafeFlag(CheckInteractDistance, u, 3) == true
            local threatHigh = false
            if type(UnitThreatSituation) == "function" then
                local okT, ts = pcall(UnitThreatSituation, DataToColor.C.unitPlayer, u)
                if okT and type(ts) == "number" and not DataToColor.IsSecret(ts) and ts >= 2 then
                    threatHigh = true
                end
            end
            if targetingMe or closeHostile or threatHigh then
                if not liveNow[packed] then
                    liveNow[packed] = true
                    liveCount = liveCount + 1
                    totalThreat = totalThreat + ComputeUnitThreatWeight(u, playerLevel)
                end
                if not fkCombatAttackers[packed] then
                    fkCombatAttackers[packed] = true
                    DataToColor.CombatDamageTakenQueue:push(packed)
                end
            end
        end
    end

    checkUnit(DataToColor.C.unitTarget)
    if C_NamePlate and type(C_NamePlate.GetNamePlates) == "function" then
        local ok, plates = pcall(C_NamePlate.GetNamePlates)
        if ok and type(plates) == "table" then
            for _, frame in ipairs(plates) do
                local u = frame and (frame.namePlateUnitToken or (frame.UnitFrame and frame.UnitFrame.unit))
                if type(u) == "string" then
                    checkUnit(u)
                end
            end
        end
    end

    SetForeverThreatScore(totalThreat)

    -- Self-heal C# CombatLog.DamageTaken (HashSet) if a frame was dropped or bot resumed mid-combat
    if liveCount >= 2 and (now - fkLastMultiRefresh) >= 1.0 then
        fkLastMultiRefresh = now
        for packed in pairs(liveNow) do
            DataToColor.CombatDamageTakenQueue:push(packed)
        end
    end
end

-- Called every frame from BitCache UpdatePolledValues (wrapped in pcall there).
function DataToColor:ForeverKillPoll()
    if not DataToColor.IsForever() then return end
    UpdateForeverDiagTrigger()
    ForeverPollCombatAttackers()
    ForeverPollEnvNameplates()
    local unit = DataToColor.C.unitTarget
    if DataToColor.SafeFlag(UnitExists, unit) ~= true then return end
    local guid = UnitGUID(unit)
    if not guid or DataToColor.IsSecret(guid) then return end
    if DataToColor.SafeFlag(UnitIsPlayer, unit) == true then return end
    local packed = DataToColor:getGuidFromUUID(guid)
    if type(packed) ~= "number" or packed <= 0 then return end

    local dead = DataToColor.SafeFlag(UnitIsDead, unit)
    if dead ~= nil and DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.targetIsDead = dead
    end

    if dead == true then
        if packed == fkTrackedPacked and
            DataToColor.SafeFlag(DataToColor.UnitIsTapDenied, DataToColor, unit) ~= true then
            DataToColor:ForeverReportKill(packed, false)
        end
    elseif dead == false and DataToColor.SafeFlag(UnitCanAttack, DataToColor.C.unitPlayer, unit) == true then
        fkTrackedPacked = packed
        fkTrackedTime = GetTime()
    end
end

function DataToColor:OnForeverXPUpdate(event, unit)
    if unit and unit ~= DataToColor.C.unitPlayer then return end
    local okXP, xp = pcall(UnitXP, DataToColor.C.unitPlayer)
    local okLv, lv = pcall(UnitLevel, DataToColor.C.unitPlayer)
    if not okXP or DataToColor.IsSecret(xp) or type(xp) ~= "number" then return end
    if not okLv or DataToColor.IsSecret(lv) or type(lv) ~= "number" then lv = fkLastLevel end
    local gained = fkLastXP ~= nil and (xp > fkLastXP or (lv and fkLastLevel and lv > fkLastLevel))
    fkLastXP, fkLastLevel = xp, lv
    if gained and fkTrackedPacked > 0 and GetTime() - fkTrackedTime < 15 then
        DataToColor:ForeverReportKill(fkTrackedPacked, false)
    end
end

function DataToColor:OnEnteredCombat(event)
    DataToColor:SetRegenCombat(true)
    if DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.playerInCombat = true
    end
    -- 1.60.1 (Forever) fallback: COMBAT_LOG_EVENT_UNFILTERED may be secret/omitted,
    -- so signal CombatDamageTakenQueue on combat entry so FindThreat / Combat goals activate.
    if DataToColor.IsForever and DataToColor.IsForever() then
        local targetGuid = UnitGUID(DataToColor.C.unitTarget)
        local packed = 1
        if targetGuid and not DataToColor.IsSecret(targetGuid) then
            local p = DataToColor:getGuidFromUUID(targetGuid)
            if p and p > 0 then packed = p end
        end
        DataToColor.CombatDamageTakenQueue:push(packed)
    end
    DataToColor:InvalidateActionUseableCache()
end

function DataToColor:OnUnitFlags_BitCache(event, unit)
    if not DataToColor.BitCache or not DataToColor.BitCache.bits1 then return end
    if unit == "target" then
        DataToColor.BitCache.bits1.targetInCombat = UnitAffectingCombat(unit) or false
        local wasDead = DataToColor.BitCache.bits1.targetIsDead
        local isDead = UnitIsDead(unit) or false
        DataToColor.BitCache.bits1.targetIsDead = isDead
        if DataToColor.IsForever and DataToColor.IsForever() and isDead and not wasDead then
            local targetGuid = UnitGUID(unit)
            if targetGuid and not DataToColor.IsSecret(targetGuid) and not DataToColor:UnitIsTapDenied(unit) then
                local packed = DataToColor:getGuidFromUUID(targetGuid)
                if packed and packed > 0 and packed == fkTrackedPacked then
                    DataToColor:ForeverReportKill(packed, false)
                end
            end
        end
    elseif unit == "focus" or unit == DataToColor.C.unitFocus then
        DataToColor.BitCache.bits2.focusInCombat = UnitAffectingCombat(unit) or false
    elseif unit == "focustarget" or unit == DataToColor.C.unitFocusTarget then
        DataToColor.BitCache.bits2.focusTargetInCombat = UnitAffectingCombat(unit) or false
    end
end

function DataToColor:OnGroupRosterUpdate_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.updateFocus then
        DataToColor.BitCache.updateFocus()
    end
end

function DataToColor:OnPlayerDead_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.playerIsDeadOrGhost = true
    end
end

function DataToColor:OnPlayerAlive_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.playerIsDeadOrGhost = UnitIsDeadOrGhost("player") or false
    end
end

function DataToColor:OnPlayerUnghost_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.playerIsDeadOrGhost = UnitIsDeadOrGhost("player") or false
    end
end

function DataToColor:OnUnitHealth_BitCache(event, unit)
    if not DataToColor.BitCache or not DataToColor.BitCache.bits1 then return end
    if unit == "target" then
        local wasDead = DataToColor.BitCache.bits1.targetIsDead
        local isDead = UnitIsDead(unit) or false
        DataToColor.BitCache.bits1.targetIsDead = isDead
        -- 1.60.1 (Forever) fallback: COMBAT_LOG_EVENT_UNFILTERED may be secret/omitted,
        -- so record kill credit + corpse GUID when a live, non-tap-denied target dies.
        if DataToColor.IsForever and DataToColor.IsForever() and isDead and not wasDead then
            local targetGuid = UnitGUID(unit)
            if targetGuid and not DataToColor.IsSecret(targetGuid) and not DataToColor:UnitIsTapDenied(unit) then
                local packed = DataToColor:getGuidFromUUID(targetGuid)
                if packed and packed > 0 and packed == fkTrackedPacked then
                    DataToColor:ForeverReportKill(packed, false)
                end
            end
        end
    elseif unit == "pet" then
        DataToColor.BitCache.updatePet()
    end
end

function DataToColor:OnPetBarUpdate_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.updatePet then
        DataToColor.BitCache.updatePet()
    end
end

function DataToColor:OnMountChanged_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.isMounted = IsMounted() or false
    end
end

function DataToColor:OnControlChanged_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.onTaxi = UnitOnTaxi("player") or false
    end
end

function DataToColor:OnStealthChanged_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits2 then
        DataToColor.BitCache.bits2.isStealthed = IsStealthed() or false
    end
end

function DataToColor:OnInventoryChanged_BitCache(event, unit)
    if unit == "player" and DataToColor.BitCache then
        if DataToColor.BitCache.updateWeaponEnchant then
            DataToColor.BitCache.updateWeaponEnchant()
        end
        if DataToColor.BitCache.updateEquipment then
            DataToColor.BitCache.updateEquipment()
        end
    end
end

function DataToColor:OnDurabilityChanged_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.updateEquipment then
        DataToColor.BitCache.updateEquipment()
    end
    DataToColor:InvalidateDurabilityCache()
end

function DataToColor:OnTalentChanged_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.hasUnspentTalents = UnitCharacterPoints("player") > 0
    end
end

function DataToColor:OnSpellStateChanged_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.updateSpellState then
        DataToColor.BitCache.updateSpellState()
    end
    DataToColor:InvalidateCurrentActionCache()
end

function DataToColor:OnMirrorTimer_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.updateMirrorTimer then
        DataToColor.BitCache.updateMirrorTimer()
    end
end

function DataToColor:OnLootOpened_BitCache(event, autoLoot)
    if not DataToColor.lootWindowActiveForSeq then
        DataToColor.lootWindowActiveForSeq = true
        DataToColor.lootOpenSeq = ((DataToColor.lootOpenSeq or 0) + 1) % 16000
        if DataToColor.lootOpenSeq == 0 then
            DataToColor.lootOpenSeq = 1
        end
    end
    if DataToColor.BitCache and DataToColor.BitCache.bits3 then
        DataToColor.BitCache.bits3.lootFrameShown = true
    end

    -- LOOT_OPENED reports whether the client quick-looted this corpse, which is
    -- not the same as the autoLootDefault CVar the addon sets: the Auto Loot Key
    -- modifier (AUTOLOOTTOGGLE) INVERTS it while held, so an Interact binding
    -- carrying that modifier - Alt-Home against an Alt toggle - asks for manual
    -- loot on every corpse while right-clicking the same corpse quick-loots.
    -- Nothing then takes the items and LootGoal times out waiting for the window
    -- to close. Fixing the binding is the real answer; this keeps a misconfigured
    -- one merely slow instead of stalling the bot on every kill.
    local function SweepLootSlots()
        if not (DataToColor.BitCache and DataToColor.BitCache.bits3 and DataToColor.BitCache.bits3.lootFrameShown) then
            return
        end
        local n = (GetNumLootItems and GetNumLootItems()) or 0
        if n <= 0 then return end
        for i = n, 1, -1 do
            pcall(LootSlot, i)
            if ConfirmLootSlot then pcall(ConfirmLootSlot, i) end
        end
    end

    if autoLoot == 1 or autoLoot == true then
        -- Forever 1.60.1 safety sweep: even with autoLoot=true, occasionally a slot lingers open;
        -- sweep twice, then close any unlootable duplicate Unique item at 0.85s so LootGoal never stalls 3.3s.
        if C_Timer and C_Timer.After then
            C_Timer.After(0.22, SweepLootSlots)
            C_Timer.After(0.55, SweepLootSlots)
            C_Timer.After(0.85, function()
                if DataToColor.BitCache and DataToColor.BitCache.bits3 and DataToColor.BitCache.bits3.lootFrameShown then
                    SweepLootSlots()
                    if CloseLoot then pcall(CloseLoot) end
                end
            end)
        end
        return
    end

    -- Backwards: LootSlot shifts the remaining slots down.
    for i = GetNumLootItems(), 1, -1 do
        pcall(LootSlot, i)
        if ConfirmLootSlot then pcall(ConfirmLootSlot, i) end
    end
end

function DataToColor:OnPetHappiness_BitCache(event, unit)
    if unit == "pet" and DataToColor.BitCache and DataToColor.BitCache.bits1 then
        DataToColor.BitCache.bits1.petIsHappy = GetPetHappiness() == 3
    end
end

function DataToColor:OnMailShow_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits3 then
        DataToColor.BitCache.bits3.mailFrameShown = true
    end
end

function DataToColor:OnMailClosed_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits3 then
        DataToColor.BitCache.bits3.mailFrameShown = false
    end
end

-- Tracked off the events rather than an OnShow hook: Blizzard_TrainerUI is loaded on
-- demand, so ClassTrainerFrame does not exist yet when HookFrameVisibility runs.
function DataToColor:OnTrainerShow_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits3 then
        DataToColor.BitCache.bits3.trainerFrameShown = true
    end
end

function DataToColor:OnTrainerClosed_BitCache(event)
    if DataToColor.BitCache and DataToColor.BitCache.bits3 then
        DataToColor.BitCache.bits3.trainerFrameShown = false
    end
end

function DataToColor:OnBagOpen_BitCache(event, containerID)
    if DataToColor.BitCache and DataToColor.BitCache.bits3 then
        DataToColor.BitCache.bits3.anyBagOpen = true
    end
end

-------------------------------------------------------------------------------
-- Action Cache Event Handlers
-------------------------------------------------------------------------------

function DataToColor:OnActionbarUsabilityChanged(event)
    DataToColor:InvalidateActionUseableCache()
end

function DataToColor:OnUnitPowerUpdate_ActionCache(event, unit)
    if unit == DataToColor.C.unitPlayer then
        DataToColor:InvalidateActionUseableCache()
    end
end
