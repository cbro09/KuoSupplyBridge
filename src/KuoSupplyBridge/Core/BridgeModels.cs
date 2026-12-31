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
    bool PlayerInvolved);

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
    double ContractProximityRadius = 450.0)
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
        Math.Clamp(s.ContractProximityRadius, 100, 1500));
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
}

public interface IPlayerContext
{
    bool IsAnyPlayerNear(float x, float z, double radius);
    bool PayCats(long cats);
}
