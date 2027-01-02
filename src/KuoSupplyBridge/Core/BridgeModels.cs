using Meitou.Modding;

namespace KuoSupplyBridge.Core;

/// <summary>
/// Server-wide settings for KuoSupplyBridge, editable via host/admin on dedicated servers.
/// </summary>
public sealed class BridgeSettings
{
    [Setting("Bridge active", Server = true, Hint = "Connects KUO: Standalone wars, sieges, and raids to PZA's Supply Lines economy.")]
    public bool Enabled { get; set; } = true;

    [Setting("Charge march mobilization", Server = true, Hint = "Deducts staging town cats, food, and arms when KUO launches a siege or raid.")]
    public bool ChargeMobilization { get; set; } = true;

    [Setting("Drain besieged towns", Server = true, Hint = "Marks KUO-besieged towns as besieged in Supply Lines and drains food, arms, and meds each hour.")]
    public bool DrainBesiegedTowns { get; set; } = true;

    [Setting("Transfer raid & conquest plunder", Server = true, Hint = "Applies Supply Lines raid shock (spawning loot caravans home) on winning KUO raids and conquests.")]
    public bool TransferRaidPlunder { get; set; } = true;

    [Setting("Scale armies by supply health", Server = true, Hint = "Scales KUO army levy caps using each nation's average Supply Lines food and prosperity score.")]
    public bool ScaleArmiesBySupply { get; set; } = true;

    [Setting("Log war events to Supply Ledger", Server = true, Hint = "Publishes KUO marches, raids, siege drains, plunder, and conquests to Shift+U Supply Ledger news.")]
    public bool LogEventsToLedger { get; set; } = true;

    [Setting("Mobilization cats per man", Server = true, Min = 0, Max = 1000, Step = 25, Hint = "Treasury cats deducted from the staging town per soldier marched.")]
    public int MobilizationCatsPerMan { get; set; } = 150;

    [Setting("Mobilization food per man", Server = true, Min = 0, Max = 2, Step = 0.05, Hint = "Supply Lines food units drawn from the staging town per soldier marched.")]
    public double MobilizationFoodPerMan { get; set; } = 0.15;

    [Setting("Mobilization arms per man", Server = true, Min = 0, Max = 2, Step = 0.05, Hint = "Supply Lines arms units drawn from the staging town per soldier marched.")]
    public double MobilizationArmsPerMan { get; set; } = 0.10;

    [Setting("Siege hourly drain scale", Server = true, Min = 0, Max = 5, Step = 0.25, Hint = "Multiplier on hourly food, arms, and meds drained from towns under active KUO siege.")]
    public double SiegeHourlyDrainScale { get; set; } = 1.0;

    [Setting("Raid loss fraction", Server = true, Min = 0, Max = 0.6, Step = 0.05, Hint = "Fraction of stockpile struck on a successful KUO raid (half walks home as loot when SupplyWorld is linked).")]
    public double RaidLossFraction { get; set; } = 0.20;

    [Setting("Conquest loss fraction", Server = true, Min = 0, Max = 0.6, Step = 0.05, Hint = "Fraction of stockpile lost/looted when a KUO siege conquers a town.")]
    public double ConquestLossFraction { get; set; } = 0.15;

    [Setting("Min army supply multiplier", Server = true, Min = 0.25, Max = 1.0, Step = 0.05, Hint = "Floor applied to KUO army size for starving/impoverished nations.")]
    public double MinArmySupplyMultiplier { get; set; } = 0.50;

    [Setting("Max army supply multiplier", Server = true, Min = 1.0, Max = 1.5, Step = 0.05, Hint = "Ceiling applied to KUO army size for well-fed, prosperous nations.")]
    public double MaxArmySupplyMultiplier { get; set; } = 1.15;

    [Setting("Decay road risk hourly", Server = true, Hint = "Decrements Supply Lines HostileBandsNear by 1 per hour when Dustlife is absent so roads recover after KUO sieges end.")]
    public bool DecayRoadRisk { get; set; } = true;

    [Setting("Starvation war exhaustion", Server = true, Hint = "Applies daily KUO war attrition (Warfare.AddLoss) to warring nations whose average Supply Lines Fed drops below the famine threshold.")]
    public bool FamineWarExhaustion { get; set; } = true;

    [Setting("Famine attrition threshold", Server = true, Min = 0.1, Max = 0.8, Step = 0.05, Hint = "Average Fed share below which a warring nation suffers daily KUO war exhaustion.")]
    public double FamineAttritionThreshold { get; set; } = 0.45;

    [Setting("Famine max men lost/day", Server = true, Min = 0, Max = 25, Step = 1, Hint = "Maximum KUO strength-men lost per day at Fed = 0 for a starving warring nation.")]
    public double FamineAttritionMaxMenPerDay { get; set; } = 6.0;

    [Setting("Disrupt supply on ambushes", Server = true, Hint = "Raises road hazard and drains food/arms in towns hit by KUO off-screen caravan ambushes.")]
    public bool AmbushSupplyDisruption { get; set; } = true;

    [Setting("Ambush food drained", Server = true, Min = 0, Max = 10, Step = 0.25, Hint = "Supply Lines food units lost at the targeted town per KUO caravan ambush.")]
    public double AmbushFoodDrain { get; set; } = 1.5;

    [Setting("Ambush arms drained", Server = true, Min = 0, Max = 10, Step = 0.25, Hint = "Supply Lines arms units lost at the targeted town per KUO caravan ambush.")]
    public double AmbushArmsDrain { get; set; } = 0.75;

    [Setting("Report wars to TWR", Server = true, Hint = "Publishes KUO raids, sieges, conquests, repelled sieges, and ambushes to The Wasteland Remembers bar gossip & Atlas news.")]
    public bool ReportToWastelandRemembers { get; set; } = true;

    [Setting("Dynamic wartime contracts", Server = true, Hint = "Posts reactive wartime relief, shortage, and assault-defense contracts to The Wasteland Remembers Jobs tab.")]
    public bool DynamicWarContracts { get; set; } = true;

    [Setting("Max active war contracts", Server = true, Min = 1, Max = 5, Step = 1, Hint = "Maximum simultaneous wartime contracts posted to TWR Jobs tab (TWR caps each mod at 5).")]
    public int MaxActiveContracts { get; set; } = 5;

    [Setting("Contract duration (days)", Server = true, Min = 1, Max = 14, Step = 1, Hint = "Game days before an uncompleted wartime contract expires.")]
    public int ContractDurationDays { get; set; } = 5;

    [Setting("Siege relief reward (cats)", Server = true, Min = 0, Max = 25000, Step = 500, Hint = "Cats paid to the player faction when relieving a besieged town's food stores.")]
    public int ContractReliefRewardCats { get; set; } = 3000;

    [Setting("Supply crisis reward (cats)", Server = true, Min = 0, Max = 25000, Step = 500, Hint = "Cats paid when resolving a wartime food shortage triggered by ambushes or war.")]
    public int ContractCrisisRewardCats { get; set; } = 2000;

    [Setting("Break assault reward (cats)", Server = true, Min = 0, Max = 25000, Step = 500, Hint = "Cats paid when helping defend a town until a KUO siege or raid breaks.")]
    public int ContractAssaultRewardCats { get; set; } = 4500;

    [Setting("Contract heat pardon", Server = true, Min = 0, Max = 25, Step = 1, Hint = "TWR town heat forgiven with the employer faction upon completing a wartime contract.")]
    public double ContractHeatPardon { get; set; } = 8.0;

    [Setting("Contract proximity radius", Server = true, Min = 100, Max = 1500, Step = 50, Hint = "World-unit radius around a contract town counting a player squad as participating (prevents free AFK payouts).")]
    public double ContractProximityRadius { get; set; } = 450.0;

    [Setting("Award KUO Career merit", Server = true, Hint = "Awards KUO: Standalone Career Merit with the defending nation upon completing player-involved wartime contracts.")]
    public bool AwardCareerMerit { get; set; } = true;

    [Setting("Break assault merit", Server = true, Min = 0, Max = 50, Step = 1, Hint = "KUO Career Merit earned for helping break an enemy siege or raid.")]
    public int CareerMeritBreakAssault { get; set; } = 15;

    [Setting("Supply/outlaw contract merit", Server = true, Min = 0, Max = 50, Step = 1, Hint = "KUO Career Merit earned for Siege Relief, Supply Crisis, or Clear Outlaw Camp contracts.")]
    public int CareerMeritSupply { get; set; } = 8;

    [Setting("Daily contract merit cap", Server = true, Min = 0, Max = 100, Step = 2, Hint = "Maximum KUO Career Merit earned from bridge contracts per game day.")]
    public int CareerMeritDailyCap { get; set; } = 24;

    [Setting("Attacker retaliation", Server = true, Hint = "Applies tiered TWR town heat and faction relation penalties with the attacking faction when you aid their enemy.")]
    public bool ContractAttackerRetaliation { get; set; } = true;

    [Setting("Break assault enemy heat", Server = true, Min = 0, Max = 30, Step = 1, Hint = "TWR town heat added with the attacking faction after breaking their assault.")]
    public double BreakAssaultEnemyHeat { get; set; } = 10.0;

    [Setting("Break assault enemy relation", Server = true, Min = -25, Max = 0, Step = 1, Hint = "Faction relation change with the attacking faction after breaking their assault.")]
    public double BreakAssaultEnemyRelation { get; set; } = -5.0;

    [Setting("Supply run enemy heat", Server = true, Min = 0, Max = 30, Step = 1, Hint = "TWR town heat added with the attacking faction after supplying their target.")]
    public double SupplyEnemyHeat { get; set; } = 5.0;

    [Setting("Supply run enemy relation", Server = true, Min = -25, Max = 0, Step = 1, Hint = "Faction relation change with the attacking faction after supplying their target.")]
    public double SupplyEnemyRelation { get; set; } = -2.0;

    [Setting("Outlaw camp supply loop", Server = true, Hint = "Active TWR outlaw camps raise nearby Supply Lines road risk and post Clear Outlaw Camp jobs.")]
    public bool OutlawCampLoop { get; set; } = true;

    [Setting("NPC outlaw camp strikes", Server = true, Hint = "Well-garrisoned towns or nearby KUO patrols may strike active outlaw camps (respecting TWR cooldowns) to reopen trade roads.")]
    public bool OutlawNpcStrikes { get; set; } = true;

    [Setting("Outlaw camp reward (cats)", Server = true, Min = 0, Max = 25000, Step = 500, Hint = "Cats paid to the player faction when clearing an outlaw camp contract.")]
    public int ContractOutlawRewardCats { get; set; } = 2500;

    [Setting("Bridge diplomacy & leader news", Server = true, Hint = "Forwards KUO war declarations, truces (auto-closing stale contracts), and leader deaths/captures into TWR news.")]
    public bool BridgeDiplomacyAndLeaders { get; set; } = true;

    [Setting("Bridge Service Record battles", Server = true, Hint = "Turns major PZA Service Record battle wins into TWR Moments, road-risk relief, and light KUO attrition.")]
    public bool BridgeServiceRecord { get; set; } = true;

    [Setting("Bridge Open Arms labour", Server = true, Hint = "Converts Open Arms slave work hours into Supply Lines labour stock and notes rebellions in TWR Squad History.")]
    public bool BridgeOpenArms { get; set; } = true;

    [Setting("Split multi-clan rewards", Server = true, Hint = "Splits wartime contract Cats evenly when multiple player clans participate in the same contract (turn off to pay each participating clan in full).")]
    public bool SplitMultiClanRewards { get; set; } = true;

    [Setting("Require active participation", Server = true, Hint = "Zero free money: SiegeRelief/SupplyCrisis require real food sold into the town (or Fiefdom food caravan), and BreakAssault/ClearOutlawCamp require actual combat hits or kills.")]
    public bool RequireActiveParticipation { get; set; } = true;

    [Setting("Min food units for relief", Server = true, Min = 1, Max = 50, Step = 1, Hint = "Minimum food units a clan must sell into a besieged or starving town to qualify for SiegeRelief/SupplyCrisis contract payout.")]
    public int MinFoodUnitsForRelief { get; set; } = 5;

    [Setting("Dynamic slave labour market", Server = true, Hint = "Links NPC Slave Shop sales and Fiefdom marked-slave caravan exports to Supply Lines Good.Labour stock and live supply/demand price multiplier.")]
    public bool BridgeSlaveLabour { get; set; } = true;

    [Setting("Labour per slave sold", Server = true, Min = 0.25, Max = 5.0, Step = 0.25, Hint = "Supply Lines 'labour' stock added on slave sale (and subtracted on slave purchase to block buy/resell loops).")]
    public double LabourPerSlaveSold { get; set; } = 1.0;

    [Setting("Slave price min multiplier", Server = true, Min = 0.20, Max = 1.00, Step = 0.05, Hint = "Lowest slave sale price multiplier when a town is flooded with labour.")]
    public double SlavePriceMinMult { get; set; } = 0.50;

    [Setting("Slave price max multiplier", Server = true, Min = 1.00, Max = 3.00, Step = 0.10, Hint = "Highest slave sale price multiplier when a town is starved for labour.")]
    public double SlavePriceMaxMult { get; set; } = 2.00;

    [Setting("Max slaves per caravan trip", Server = true, Min = 1, Max = 16, Step = 1, Hint = "Maximum captives explicitly marked 'Mark for Sale' exported per Fiefdom caravan arrival at a Slaver NPC town.")]
    public int MaxSlavesPerCaravanTrip { get; set; } = 4;

    [Setting("Bridge Fiefdom caravan goods", Server = true, Hint = "Feeds outgoing Fiefdom caravan sales (food, materials, iron, arms, contraband) into Supply Lines with live scarcity/glut pricing, and drains NPC town stock when Fiefdom caravans buy desired goods.")]
    public bool BridgeFiefdomCaravanGoods { get; set; } = true;

    [Setting("Fiefdom caravan price min mult", Server = true, Min = 0.20, Max = 1.00, Step = 0.05, Hint = "Lowest payout multiplier when a Fiefdom caravan dumps goods into a flooded town (prevents infinite money loops).")]
    public double FiefdomCaravanPriceMinMult { get; set; } = 0.40;

    [Setting("Fiefdom caravan price max mult", Server = true, Min = 1.00, Max = 3.00, Step = 0.10, Hint = "Highest payout multiplier when a Fiefdom caravan supplies a starved town.")]
    public double FiefdomCaravanPriceMaxMult { get; set; } = 2.00;

    [Setting("Mobilization materials per man", Server = true, Min = 0, Max = 2, Step = 0.02, Hint = "Supply Lines materials units drawn from the staging town per soldier marched.")]
    public double MobilizationMaterialsPerMan { get; set; } = 0.06;

    [Setting("Ambush materials drained", Server = true, Min = 0, Max = 10, Step = 0.25, Hint = "Supply Lines materials units lost at the targeted town per KUO caravan ambush.")]
    public double AmbushMaterialsDrain { get; set; } = 0.75;

    [Setting("Wartime daily supply drain", Server = true, Hint = "Actively warring nations burn daily arms, materials, and iron upkeep across their live towns so wartime economies do not max out.")]
    public bool WartimeDailySupplyDrain { get; set; } = true;

    [Setting("Wartime daily arms drain", Server = true, Min = 0, Max = 10, Step = 0.25, Hint = "Daily Supply Lines arms drained per active non-player town owned by a warring nation.")]
    public double WartimeDailyArmsDrain { get; set; } = 1.5;

    [Setting("Wartime daily materials drain", Server = true, Min = 0, Max = 10, Step = 0.25, Hint = "Daily Supply Lines materials drained per active non-player town owned by a warring nation.")]
    public double WartimeDailyMaterialsDrain { get; set; } = 1.0;

    [Setting("Wartime daily iron drain", Server = true, Min = 0, Max = 10, Step = 0.25, Hint = "Daily Supply Lines iron drained per active non-player town owned by a warring nation.")]
    public double WartimeDailyIronDrain { get; set; } = 1.0;

    [Setting("Low-prosperity war exhaustion", Server = true, Hint = "Applies daily KUO war attrition (Warfare.AddLoss) to warring nations whose average Supply Lines prosperity score (food, materials, iron, arms) drops below threshold.")]
    public bool LowProsperityWarExhaustion { get; set; } = true;

    [Setting("Low-prosperity threshold", Server = true, Min = 0.1, Max = 0.8, Step = 0.05, Hint = "Average ProsperityScore below which a warring nation suffers daily supply-shortage war exhaustion.")]
    public double LowProsperityAttritionThreshold { get; set; } = 0.45;

    [Setting("Low-prosperity max men/day", Server = true, Min = 0, Max = 25, Step = 1, Hint = "Maximum KUO strength-men lost per day at ProsperityScore = 0 for a supply-starved warring nation.")]
    public double LowProsperityMaxMenPerDay { get; set; } = 4.0;

    [Setting("Log daily summary", Server = true, Hint = "Writes a concise daily bridge telemetry line to the server log.")]
    public bool DailyLog { get; set; } = true;
}

public enum BridgeOpKind : byte
{
    Siege = 0,
    Raid = 1,
    Support = 2,
    Relief = 3,
}

public enum WarContractKind : byte
{
    SiegeRelief = 0,
    SupplyCrisis = 1,
    BreakAssault = 2,
    ClearOutlawCamp = 3,
}

public sealed record WarContract(
    string Id,
    WarContractKind Kind,
    string TownNodeId,
    string TownName,
    string DefenderFaction,
    string AttackerFaction,
    string AssaultKey,
    int StartDay,
    int ExpiryDay,
    double TargetFed,
    int RewardCats,
    bool PlayerInvolved,
    IReadOnlyList<int>? ParticipatingFactions = null);

public sealed record AssaultSnapshot(
    string Nation,
    string Faction,
    int Id,
    string TownRecordId,
    string TownNodeId,
    string EnemyNation,
    int StartDay,
    double StartHours,
    double AtTarget,
    BridgeOpKind Kind,
    int Forces,
    int Men,
    string StagingRecordId,
    string StagingNodeId)
{
    public string Key => $"{Faction}|{Id}|{TownRecordId}|{StartDay}";
    public int EffectiveMen => Math.Max(1, Men > 0 ? Men : (Forces > 0 ? Forces : 30));
    public bool IsAtTarget => AtTarget >= 0;
}

public sealed record LedgerEntry(int Day, string TownRecordId, string FromNation, string ToNation, bool IsAssault);

public sealed record TownPressureSnapshot(string TownRecordId, string TownNodeId, int Points, int Day);

public sealed record WarPairSnapshot(string NationA, string NationB);

public sealed record ChronicleNewsSnapshot(int Day, int Hour, byte Kind, string Text, int Site, string SiteNodeId);

public sealed record OutlawCampSnapshot(
    string Name,
    string Faction,
    string Status,
    string Mood,
    double Bounty,
    bool HasCamp,
    float CampX,
    float CampZ,
    bool Known);

public sealed record BattleReportSnapshot(
    int Number,
    double StartHours,
    double EndHours,
    int Day,
    string Enemy,
    string Place,
    string PlaceOwner,
    string Outcome,
    bool Raid,
    int EnemyCount,
    int EnemyDown,
    int OursCount,
    int OursDown,
    string Title);

public sealed record OpenArmsSnapshot(
    double TotalWorkHoursToday,
    int ActiveOutposts,
    int HeldCaptives,
    int RestlessCaptives,
    int ActiveRebels,
    long Day,
    IReadOnlyDictionary<string, double>? WorkHoursByTown = null);

public sealed record TrackedAssault(
    string Key,
    string Nation,
    string Faction,
    string TownRecordId,
    string TownNodeId,
    string StagingNodeId,
    BridgeOpKind Kind,
    bool MarkedBesieged);

public sealed record SupplyNodeSnapshot(
    string NodeId,
    string HolderFaction,
    bool Active,
    bool IsPlayerBase,
    double Fed,
    double ProsperityScore,
    int Residents,
    int Guards,
    string Name = "",
    bool Besieged = false,
    string CountedFrom = "",
    float X = 0f,
    float Z = 0f);

public sealed record SlaverRateEntry(string NodeId, string TownName, double Multiplier);

public sealed record BridgeConfigSnapshot(
    bool Enabled,
    bool ChargeMobilization,
    bool DrainBesiegedTowns,
    bool TransferRaidPlunder,
    bool ScaleArmiesBySupply,
    bool LogEventsToLedger,
    int MobilizationCatsPerMan,
    double MobilizationFoodPerMan,
    double MobilizationArmsPerMan,
    double SiegeHourlyDrainScale,
    double RaidLossFraction,
    double ConquestLossFraction,
    double MinArmySupplyMultiplier,
    double MaxArmySupplyMultiplier,
    bool DecayRoadRisk = true,
    bool FamineWarExhaustion = true,
    double FamineAttritionThreshold = 0.45,
    double FamineAttritionMaxMenPerDay = 6.0,
    bool AmbushSupplyDisruption = true,
    double AmbushFoodDrain = 1.5,
    double AmbushArmsDrain = 0.75,
    bool ReportToWastelandRemembers = true,
    bool DynamicWarContracts = true,
    int MaxActiveContracts = 5,
    int ContractDurationDays = 5,
    int ContractReliefRewardCats = 3000,
    int ContractCrisisRewardCats = 2000,
    int ContractAssaultRewardCats = 4500,
    double ContractHeatPardon = 8.0,
    double ContractProximityRadius = 450.0,
    bool AwardCareerMerit = true,
    int CareerMeritBreakAssault = 15,
    int CareerMeritSupply = 8,
    int CareerMeritDailyCap = 24,
    bool ContractAttackerRetaliation = true,
    double BreakAssaultEnemyHeat = 10.0,
    double BreakAssaultEnemyRelation = -5.0,
    double SupplyEnemyHeat = 5.0,
    double SupplyEnemyRelation = -2.0,
    bool OutlawCampLoop = true,
    bool OutlawNpcStrikes = true,
    int ContractOutlawRewardCats = 2500,
    bool BridgeDiplomacyAndLeaders = true,
    bool BridgeServiceRecord = true,
    bool BridgeOpenArms = true,
    bool SplitMultiClanRewards = true,
    bool RequireActiveParticipation = true,
    int MinFoodUnitsForRelief = 5,
    bool BridgeSlaveLabour = true,
    double LabourPerSlaveSold = 1.0,
    double SlavePriceMinMult = 0.50,
    double SlavePriceMaxMult = 2.00,
    int MaxSlavesPerCaravanTrip = 4,
    bool BridgeFiefdomCaravanGoods = true,
    double FiefdomCaravanPriceMinMult = 0.40,
    double FiefdomCaravanPriceMaxMult = 2.00,
    double MobilizationMaterialsPerMan = 0.06,
    double AmbushMaterialsDrain = 0.75,
    bool WartimeDailySupplyDrain = true,
    double WartimeDailyArmsDrain = 1.5,
    double WartimeDailyMaterialsDrain = 1.0,
    double WartimeDailyIronDrain = 1.0,
    bool LowProsperityWarExhaustion = true,
    double LowProsperityAttritionThreshold = 0.45,
    double LowProsperityMaxMenPerDay = 4.0)
{
    public static BridgeConfigSnapshot From(BridgeSettings s) => new(
        s.Enabled,
        s.ChargeMobilization,
        s.DrainBesiegedTowns,
        s.TransferRaidPlunder,
        s.ScaleArmiesBySupply,
        s.LogEventsToLedger,
        Math.Clamp(s.MobilizationCatsPerMan, 0, 1000),
        Math.Clamp(s.MobilizationFoodPerMan, 0, 2),
        Math.Clamp(s.MobilizationArmsPerMan, 0, 2),
        Math.Clamp(s.SiegeHourlyDrainScale, 0, 5),
        Math.Clamp(s.RaidLossFraction, 0, 0.6),
        Math.Clamp(s.ConquestLossFraction, 0, 0.6),
        Math.Clamp(s.MinArmySupplyMultiplier, 0.25, 1.0),
        Math.Clamp(s.MaxArmySupplyMultiplier, 1.0, 1.5),
        s.DecayRoadRisk,
        s.FamineWarExhaustion,
        Math.Clamp(s.FamineAttritionThreshold, 0.1, 0.8),
        Math.Clamp(s.FamineAttritionMaxMenPerDay, 0, 25),
        s.AmbushSupplyDisruption,
        Math.Clamp(s.AmbushFoodDrain, 0, 10),
        Math.Clamp(s.AmbushArmsDrain, 0, 10),
        s.ReportToWastelandRemembers,
        s.DynamicWarContracts,
        Math.Clamp(s.MaxActiveContracts, 1, 5),
        Math.Clamp(s.ContractDurationDays, 1, 14),
        Math.Clamp(s.ContractReliefRewardCats, 0, 25000),
        Math.Clamp(s.ContractCrisisRewardCats, 0, 25000),
        Math.Clamp(s.ContractAssaultRewardCats, 0, 25000),
        Math.Clamp(s.ContractHeatPardon, 0, 25),
        Math.Clamp(s.ContractProximityRadius, 100, 1500),
        s.AwardCareerMerit,
        Math.Clamp(s.CareerMeritBreakAssault, 0, 50),
        Math.Clamp(s.CareerMeritSupply, 0, 50),
        Math.Clamp(s.CareerMeritDailyCap, 0, 100),
        s.ContractAttackerRetaliation,
        Math.Clamp(s.BreakAssaultEnemyHeat, 0, 30),
        Math.Clamp(s.BreakAssaultEnemyRelation, -25, 0),
        Math.Clamp(s.SupplyEnemyHeat, 0, 30),
        Math.Clamp(s.SupplyEnemyRelation, -25, 0),
        s.OutlawCampLoop,
        s.OutlawNpcStrikes,
        Math.Clamp(s.ContractOutlawRewardCats, 0, 25000),
        s.BridgeDiplomacyAndLeaders,
        s.BridgeServiceRecord,
        s.BridgeOpenArms,
        s.SplitMultiClanRewards,
        s.RequireActiveParticipation,
        Math.Clamp(s.MinFoodUnitsForRelief, 1, 50),
        s.BridgeSlaveLabour,
        Math.Clamp(s.LabourPerSlaveSold, 0.25, 5.0),
        Math.Clamp(s.SlavePriceMinMult, 0.20, 1.00),
        Math.Clamp(s.SlavePriceMaxMult, 1.00, 3.00),
        Math.Clamp(s.MaxSlavesPerCaravanTrip, 1, 16),
        s.BridgeFiefdomCaravanGoods,
        Math.Clamp(s.FiefdomCaravanPriceMinMult, 0.20, 1.00),
        Math.Clamp(s.FiefdomCaravanPriceMaxMult, 1.00, 3.00),
        Math.Clamp(s.MobilizationMaterialsPerMan, 0, 2),
        Math.Clamp(s.AmbushMaterialsDrain, 0, 10),
        s.WartimeDailySupplyDrain,
        Math.Clamp(s.WartimeDailyArmsDrain, 0, 10),
        Math.Clamp(s.WartimeDailyMaterialsDrain, 0, 10),
        Math.Clamp(s.WartimeDailyIronDrain, 0, 10),
        s.LowProsperityWarExhaustion,
        Math.Clamp(s.LowProsperityAttritionThreshold, 0.1, 0.8),
        Math.Clamp(s.LowProsperityMaxMenPerDay, 0, 25));
}

public sealed class BridgeStats
{
    public long Steps;
    public long MobilizationsCharged;
    public double MobilizationCatsSpent;
    public double MobilizationGoodsSpent;
    public long SiegeDrainHours;
    public double SiegeGoodsDrained;
    public long RaidsPlundered;
    public long ConquestsApplied;
    public long LedgerEventsEmitted;
    public long SupplyMultiplierCalls;
    public long RoadDecaySteps;
    public long FamineAttritionTicks;
    public double FamineAttritionMen;
    public long AmbushDisruptions;
    public double AmbushGoodsDrained;
    public long WastelandReports;
    public long ContractsPosted;
    public long ContractsCompleted;
    public long ContractsExpired;
    public long ContractCatsPaid;
    public long CareerMeritAwarded;
    public long RetaliationsApplied;
    public long OutlawRoadBumps;
    public long OutlawNpcStrikes;
    public long OutlawCampsCleared;
    public long DiplomacyEvents;
    public long ServiceRecordBattles;
    public double OpenArmsLabourUnits;
    public long OpenArmsRebellions;
    public long SlavesSoldToLabour;
    public long FiefdomSlavesExported;
    public long SlaveMarketCatsDelta;
    public long FiefdomGoodsSoldToSupply;
    public double FiefdomGoodsUnitsFed;
    public long FiefdomCaravanCatsDelta;
    public long FiefdomGoodsBoughtFromSupply;
    public double FiefdomGoodsUnitsDrained;
    public long WartimeDailyDrainTicks;
    public double WartimeDailyGoodsDrained;
    public long LowProsperityAttritionTicks;
    public double LowProsperityAttritionMen;
    public long Errors;
}

public interface IKuoSource
{
    bool IsBound { get; }
    bool IsActive { get; }
    string StatusText { get; }
    bool TryBind();
    IReadOnlyList<AssaultSnapshot> GetAssaults();
    IReadOnlyList<LedgerEntry> GetLedger();
    int GetRaidsWon();
    bool IsTownPlundered(string townRecordId);
    IReadOnlySet<string> GetFactionsForNation(string nationKey);
    IReadOnlyList<string> GetWarringNations();
    double ApplyNationAttrition(string nationKey, double men);
    int GetAmbushes();
    IReadOnlyList<TownPressureSnapshot> GetTownPressures();
    IReadOnlyList<WarPairSnapshot> GetActiveWars() => [];
    IReadOnlyList<ChronicleNewsSnapshot> GetChronicleNews() => [];
    string? FindNationForFaction(string factionId) => null;
    int AwardCareerMerit(string nationKey, int delta, string reason) => 0;
    int AwardCareerMeritForFaction(int factionIndex, string nationKey, int delta, string reason) => AwardCareerMerit(nationKey, delta, reason);
}

public interface ISupplySink
{
    bool IsBound { get; }
    bool IsActive { get; }
    bool HasDeepWorldHooks { get; }
    long Generation { get; }
    string StatusText { get; }
    bool TryBind();
    IReadOnlyList<SupplyNodeSnapshot> GetNodes();
    double AddTreasury(string nodeId, double catsDelta);
    bool TryConsume(string nodeId, string good, double amount, string reason);
    bool RecordEvent(string key, string nodeId, string otherNodeId, string faction, string goodKey, double amount);
    bool SetBesieged(string nodeId, bool besieged);
    double ApplyRaidShock(string targetNodeId, string? raiderNodeId, double lossFraction, string? raiderFaction);
    string? FindRaiderHome(string? faction, string targetNodeId);
    void BumpRoadRisk(string nodeId, int targetMin = 1, int cap = 5);
    int DecayRoadRisk(int steps = 1);
    double AddStock(string nodeId, string good, double amount) => 0;
    double RemoveStock(string nodeId, string good, double amount) => 0;
    double RecordPlayerTradeMoney(string nodeId, double catsDelta) => 0;
    double GetLabourPriceMultiplier(string nodeId) => 1.0;
    double GetGoodPriceMultiplier(string nodeId, string goodKey) => 1.0;
    bool IsSlaverTown(string nodeId) => false;
    string? ClassifyItemGood(string itemRecordId) => null;
    IReadOnlyList<SlaverRateEntry> GetSlaverMarketRates(double minMult, double maxMult) => [];
    int CalmRoadRisk(string nodeId, int delta = 1) => 0;
}

public interface IWastelandSink
{
    bool IsBound { get; }
    bool IsActive { get; }
    int ApiVersion { get; }
    string StatusText { get; }
    bool TryBind();
    bool ReportAtNode(string nodeId, string kind, string faction, string text, int weight, string source);
    bool Note(string text);
    bool Forgive(string faction, double amount, string reason);
    bool PostJob(string id, string title, string giver, string place, string objective, string reward, string source);
    bool CloseJob(string id, string source);
    bool AddHeat(string townName, double amount, string reason) => false;
    bool Moment(string caption, string place, int weight) => false;
    IReadOnlyList<OutlawCampSnapshot> GetOutlaws() => [];
    string StrikeAnswer(string outlawName) => "";
    bool HideoutStruck(string outlawName, string by, bool bloodied, string source) => false;
}

public interface IPlayerContext
{
    bool IsAnyPlayerNear(float x, float z, double radius);
    bool PayCats(long cats);
    bool AdjustFactionRelation(string factionIdOrName, float delta) => false;
    IReadOnlyList<int> GetNearbyPlayerFactions(float x, float z, double radius) => IsAnyPlayerNear(x, z, radius) ? [-1] : [];
    IReadOnlyList<int> GetActivePlayerFactions() => [-1];
    bool PayCatsToFaction(int factionIndex, long cats) => PayCats(cats);
    long AdjustCatsForFaction(int factionIndex, long delta) => delta > 0 && PayCatsToFaction(factionIndex, delta) ? delta : 0;
    bool IsHumanFaction(int factionIndex) => false;
    bool AdjustFactionRelationForFaction(int factionIndex, string factionIdOrName, float delta) => AdjustFactionRelation(factionIdOrName, delta);
    int ResolveFactionIndex(string factionIdOrName) => -1;
}

public interface IServiceRecordSource
{
    bool IsBound { get; }
    bool IsActive { get; }
    string StatusText { get; }
    bool TryBind();
    IReadOnlyList<BattleReportSnapshot> GetBattles(double sinceHours);
}

public interface IOpenArmsSource
{
    bool IsBound { get; }
    bool IsActive { get; }
    string StatusText { get; }
    bool TryBind();
    OpenArmsSnapshot? ReadSnapshot(long currentDay);
}
