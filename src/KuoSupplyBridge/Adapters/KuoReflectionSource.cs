using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using KuoSupplyBridge.Core;
using Meitou.Simulation.Population;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Zero-compile-dependency reflection adapter for KUO: Standalone (<c>KuoLivingWorld</c>).
/// Resolves <c>PoliticsSystem.Current</c>, <c>Warfare.Assaults</c>, <c>Warfare.Ledger</c>, <c>Warfare.RaidsWon</c>,
/// <c>Warfare.Plundered</c>, and maps KUO town records to Supply Lines <c>"town:{InstanceId}"</c> node ids.
/// </summary>
public sealed class KuoReflectionSource : IKuoSource
{
    const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    readonly PopulationData? _population;
    readonly Func<string, string?> _findNodeByName;
    readonly Action<string> _log;

    static volatile bool s_armyPatchInstalled;
    public static bool IsArmyPatchInstalled => s_armyPatchInstalled;

    Type? _politicsType;
    FieldInfo? _currentField;
    FieldInfo? _warField;
    FieldInfo? _chronicleField;
    FieldInfo? _careerField;
    PropertyInfo? _factsProp;
    PropertyInfo? _gameProp;

    PropertyInfo? _assaultsProp;
    PropertyInfo? _ledgerProp;
    PropertyInfo? _raidsWonProp;
    PropertyInfo? _ambushesProp;
    FieldInfo? _pressureField;
    MethodInfo? _plunderedMethod;
    MethodInfo? _atWarAnyMethod;
    MethodInfo? _addLossMethod;
    MethodInfo? _restingMethod;
    MethodInfo? _warDeclaredMethod;
    MethodInfo? _siteOfMethod;
    MethodInfo? _townMethod;
    PropertyInfo? _chronicleNewsProp;
    PropertyInfo? _factsFileProp;
    PropertyInfo? _nationsByKeyProp;
    MethodInfo? _careerEarnMethod;
    MethodInfo? _awardCareerMeritForFactionMethod;

    bool _triedBind;
    bool _bound;
    string _status = "not bound";

    public bool IsBound => _bound;
    public bool IsActive => _bound && CurrentPolitics() != null;
    public string StatusText => _status;

    public KuoReflectionSource(PopulationData? population, Func<string, string?> findNodeByName, Action<string> log)
    {
        _population = population;
        _findNodeByName = findNodeByName;
        _log = log;
    }

    public bool TryBind()
    {
        if (_bound) return true;
        if (_triedBind) return false;
        _triedBind = true;

        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "KuoLivingWorld", StringComparison.Ordinal));
            if (asm == null)
            {
                _status = "KuoLivingWorld assembly not loaded";
                return false;
            }

            _politicsType = asm.GetType("KuoLivingWorld.PoliticsSystem");
            if (_politicsType == null)
            {
                _status = "PoliticsSystem type not found";
                return false;
            }

            _currentField = _politicsType.GetField("Current", AnyStatic);
            _warField = _politicsType.GetField("War", AnyInstance);
            _chronicleField = _politicsType.GetField("Chronicle", AnyInstance);
            _careerField = _politicsType.GetField("Career", AnyInstance);
            _factsProp = _politicsType.GetProperty("FactsNow", AnyInstance);
            _gameProp = _politicsType.GetProperty("Game", AnyInstance);

            var warType = asm.GetType("KuoLivingWorld.Warfare");
            var chronicleType = asm.GetType("KuoLivingWorld.Chronicle");
            var careerType = asm.GetType("KuoLivingWorld.Career");
            var factsType = asm.GetType("KuoLivingWorld.Facts");

            if (_currentField == null || _warField == null || _chronicleField == null || warType == null || chronicleType == null)
            {
                _status = "required KUO members missing";
                return false;
            }

            _assaultsProp = warType.GetProperty("Assaults", AnyInstance);
            _ledgerProp = warType.GetProperty("Ledger", AnyInstance);
            _raidsWonProp = warType.GetProperty("RaidsWon", AnyInstance);
            _ambushesProp = warType.GetProperty("Ambushes", AnyInstance);
            _pressureField = warType.GetField("pressure", AnyInstance);
            _plunderedMethod = warType.GetMethod("Plundered", AnyInstance, [typeof(string)]);
            _atWarAnyMethod = warType.GetMethod("AtWarAny", AnyInstance, [typeof(string)]);
            _restingMethod = warType.GetMethod("Resting", AnyInstance, [typeof(int)]);
            _warDeclaredMethod = warType.GetMethods(AnyStatic).FirstOrDefault(m =>
                m.Name == "WarDeclared" && m.ReturnType == typeof(bool) && m.GetParameters().Length == 1);
            _addLossMethod = warType.GetMethods(AnyInstance).FirstOrDefault(m =>
                m.Name == "AddLoss" &&
                m.ReturnType == typeof(double) &&
                m.GetParameters() is { Length: 3 } ps &&
                ps[1].ParameterType == typeof(string) &&
                ps[2].ParameterType == typeof(double));
            _siteOfMethod = chronicleType.GetMethod("SiteOf", AnyInstance, [typeof(string)]);
            _townMethod = chronicleType.GetMethod("Town", AnyInstance, [typeof(int)]);
            _chronicleNewsProp = chronicleType.GetProperty("News", AnyInstance);
            _factsFileProp = factsType?.GetProperty("File", AnyInstance);
            _nationsByKeyProp = factsType?.GetProperty("NationsByKey", AnyInstance);
            _careerEarnMethod = careerType?.GetMethods(AnyInstance).FirstOrDefault(m =>
                m.Name == "Earn" &&
                m.GetParameters() is { Length: 4 } ps &&
                ps[1].ParameterType == typeof(string) &&
                ps[2].ParameterType == typeof(int) &&
                ps[3].ParameterType == typeof(string));
            _awardCareerMeritForFactionMethod = _politicsType.GetMethod(
                "AwardCareerMeritForFaction",
                AnyInstance,
                [typeof(int), typeof(string), typeof(int), typeof(string)]);

            if (_assaultsProp == null || _ledgerProp == null)
            {
                _status = "Warfare.Assaults or Warfare.Ledger missing";
                return false;
            }

            _bound = true;
            var caps = new List<string>();
            if (_gameProp != null && _atWarAnyMethod != null && _addLossMethod != null) caps.Add("attrition");
            if (_pressureField != null) caps.Add("ambushes");
            if (_careerField != null && _careerEarnMethod != null && _gameProp != null) caps.Add("career");
            if (_awardCareerMeritForFactionMethod != null) caps.Add("multi-clan-career");
            if (_factsFileProp != null && _restingMethod != null) caps.Add("diplomacy");
            if (_chronicleNewsProp != null) caps.Add("news");
            _status = caps.Count > 0
                ? $"linked to KuoLivingWorld.PoliticsSystem ({string.Join(", ", caps)})"
                : "linked to KuoLivingWorld.PoliticsSystem";
            _log(_status);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _status = $"bind failed: {ex.GetType().Name}: {ex.Message}";
            _log(_status);
            return false;
        }
    }

    public void RetryBind()
    {
        if (!_bound) _triedBind = false;
    }

    object? CurrentPolitics() => _currentField?.GetValue(null);
    object? CurrentWar() => CurrentPolitics() is { } p ? _warField?.GetValue(p) : null;
    object? CurrentChronicle() => CurrentPolitics() is { } p ? _chronicleField?.GetValue(p) : null;
    object? CurrentCareer() => CurrentPolitics() is { } p ? _careerField?.GetValue(p) : null;

    public IReadOnlyList<AssaultSnapshot> GetAssaults()
    {
        var list = new List<AssaultSnapshot>();
        if (!_bound || CurrentWar() is not { } war || _assaultsProp?.GetValue(war) is not IEnumerable items)
            return list;

        var chronicle = CurrentChronicle();
        foreach (var a in items)
        {
            if (a == null) continue;
            string townRec = ReadString(a, "Town");
            string stagingRec = ReadString(a, "Staging");
            byte kindRaw = ReadByte(a, "Kind");
            var kind = kindRaw <= 3 ? (BridgeOpKind)kindRaw : BridgeOpKind.Siege;

            list.Add(new AssaultSnapshot(
                Nation: ReadString(a, "Nation"),
                Faction: ReadString(a, "Faction"),
                Id: ReadInt(a, "Id"),
                TownRecordId: townRec,
                TownNodeId: ResolveNodeId(chronicle, townRec),
                EnemyNation: ReadString(a, "Enemy"),
                StartDay: ReadInt(a, "StartDay"),
                StartHours: ReadDouble(a, "StartHours"),
                AtTarget: ReadDouble(a, "AtTarget", -1.0),
                Kind: kind,
                Forces: ReadInt(a, "Forces"),
                Men: ReadInt(a, "Men"),
                StagingRecordId: stagingRec,
                StagingNodeId: ResolveNodeId(chronicle, stagingRec)));
        }
        return list;
    }

    public IReadOnlyList<LedgerEntry> GetLedger()
    {
        var list = new List<LedgerEntry>();
        if (!_bound || CurrentWar() is not { } war || _ledgerProp?.GetValue(war) is not IEnumerable items)
            return list;

        foreach (var row in items)
        {
            if (row == null) continue;
            if (row is ITuple tuple && tuple.Length >= 5)
            {
                list.Add(new LedgerEntry(
                    Day: ToInt(tuple[0]),
                    TownRecordId: tuple[1]?.ToString() ?? "",
                    FromNation: tuple[2]?.ToString() ?? "",
                    ToNation: tuple[3]?.ToString() ?? "",
                    IsAssault: tuple[4] is true));
            }
        }
        return list;
    }

    public int GetRaidsWon()
    {
        if (!_bound || CurrentWar() is not { } war || _raidsWonProp == null) return 0;
        return ToInt(_raidsWonProp.GetValue(war));
    }

    public bool IsTownPlundered(string townRecordId)
    {
        if (!_bound || string.IsNullOrEmpty(townRecordId) || CurrentWar() is not { } war || _plunderedMethod == null)
            return false;
        return _plunderedMethod.Invoke(war, [townRecordId]) is true;
    }

    public IReadOnlySet<string> GetFactionsForNation(string nationKey)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!_bound || string.IsNullOrEmpty(nationKey) || CurrentPolitics() is not { } p) return set;

        var facts = _factsProp?.GetValue(p);
        if (facts == null || _nationsByKeyProp?.GetValue(facts) is not IDictionary dict) return set;

        if (!dict.Contains(nationKey) || dict[nationKey] is not { } nationFact) return set;
        var factionsProp = nationFact.GetType().GetProperty("Factions", AnyInstance);
        if (factionsProp?.GetValue(nationFact) is not IEnumerable facs) return set;

        foreach (var f in facs)
        {
            if (f is string s && !string.IsNullOrEmpty(s))
                set.Add(s);
        }
        return set;
    }

    public IReadOnlyList<string> GetWarringNations()
    {
        var list = new List<string>();
        if (!_bound || _atWarAnyMethod == null || CurrentPolitics() is not { } p || CurrentWar() is not { } war)
            return list;

        var facts = _factsProp?.GetValue(p);
        if (facts == null || _nationsByKeyProp?.GetValue(facts) is not IDictionary dict)
            return list;

        foreach (var key in dict.Keys)
        {
            if (key is not string nationKey || nationKey.Length == 0) continue;
            try
            {
                if (_atWarAnyMethod.Invoke(war, [nationKey]) is true)
                    list.Add(nationKey);
            }
            catch (Exception) { }
        }
        return list;
    }

    public double ApplyNationAttrition(string nationKey, double men)
    {
        if (!_bound || string.IsNullOrEmpty(nationKey) || !(men > 0) || !double.IsFinite(men)) return 0;
        if (_gameProp == null || _addLossMethod == null || CurrentPolitics() is not { } p || CurrentWar() is not { } war)
            return 0;

        var game = _gameProp.GetValue(p);
        if (game == null) return 0;

        var res = _addLossMethod.Invoke(war, [game, nationKey, men]);
        return res is double d && double.IsFinite(d) && d > 0 ? d : 0;
    }

    public int GetAmbushes()
    {
        if (!_bound || _ambushesProp == null || CurrentWar() is not { } war) return 0;
        return ToInt(_ambushesProp.GetValue(war));
    }

    public IReadOnlyList<TownPressureSnapshot> GetTownPressures()
    {
        var list = new List<TownPressureSnapshot>();
        if (!_bound || _pressureField == null || CurrentWar() is not { } war) return list;
        if (_pressureField.GetValue(war) is not IDictionary dict) return list;

        var chronicle = CurrentChronicle();
        foreach (DictionaryEntry entry in dict)
        {
            if (entry.Key is not string townRec || string.IsNullOrEmpty(townRec)) continue;
            if (entry.Value is not ITuple tuple || tuple.Length < 2) continue;

            int points = ToInt(tuple[0]);
            int day = ToInt(tuple[1]);
            list.Add(new TownPressureSnapshot(townRec, ResolveNodeId(chronicle, townRec), points, day));
        }
        return list;
    }

    public IReadOnlyList<WarPairSnapshot> GetActiveWars()
    {
        var list = new List<WarPairSnapshot>();
        if (!_bound || _factsFileProp == null || _restingMethod == null || CurrentPolitics() is not { } p || CurrentWar() is not { } war)
            return list;

        try
        {
            var facts = _factsProp?.GetValue(p);
            var file = facts != null ? _factsFileProp.GetValue(facts) : null;
            if (file?.GetType().GetProperty("Wars", AnyInstance)?.GetValue(file) is not IList wars)
                return list;

            for (int i = 0; i < wars.Count; i++)
            {
                var w = wars[i];
                if (w == null) continue;
                if (_warDeclaredMethod != null && _warDeclaredMethod.Invoke(null, [w]) is false) continue;
                if (_restingMethod.Invoke(war, [i]) is true) continue;

                string a = ReadString(w, "A");
                string b = ReadString(w, "B");
                if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) continue;
                list.Add(new WarPairSnapshot(a, b));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return list;
        }
        return list;
    }

    public IReadOnlyList<ChronicleNewsSnapshot> GetChronicleNews()
    {
        var list = new List<ChronicleNewsSnapshot>();
        if (!_bound || _chronicleNewsProp == null || CurrentChronicle() is not { } chronicle) return list;

        try
        {
            if (_chronicleNewsProp.GetValue(chronicle) is not IEnumerable items) return list;
            foreach (var item in items)
            {
                if (item == null) continue;
                int site = ReadInt(item, "Site");
                string nodeId = "";
                if (_population != null && site >= 0 && site < _population.Sites.Count)
                {
                    string instanceId = _population.Sites[site].InstanceId;
                    if (!string.IsNullOrWhiteSpace(instanceId))
                        nodeId = $"town:{instanceId}";
                }
                list.Add(new ChronicleNewsSnapshot(
                    Day: ReadInt(item, "Day"),
                    Hour: ReadInt(item, "Hour"),
                    Kind: ReadByte(item, "Kind"),
                    Text: ReadString(item, "Text"),
                    Site: site,
                    SiteNodeId: nodeId));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return list;
        }
        return list;
    }

    public string? FindNationForFaction(string factionId)
    {
        if (!_bound || string.IsNullOrWhiteSpace(factionId) || CurrentPolitics() is not { } p) return null;

        try
        {
            var facts = _factsProp?.GetValue(p);
            if (facts == null || _nationsByKeyProp?.GetValue(facts) is not IDictionary dict) return null;

            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Key is not string nationKey || entry.Value == null) continue;
                var facs = entry.Value.GetType().GetProperty("Factions", AnyInstance)?.GetValue(entry.Value) as IEnumerable;
                if (facs == null) continue;
                foreach (var f in facs)
                {
                    if (f is string s && string.Equals(s, factionId, StringComparison.OrdinalIgnoreCase))
                        return nationKey;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
        return null;
    }

    public int AwardCareerMerit(string nationKey, int delta, string reason)
    {
        if (!_bound || delta <= 0 || string.IsNullOrWhiteSpace(nationKey)) return 0;
        if (_careerEarnMethod == null || _gameProp == null || CurrentPolitics() is not { } p || CurrentCareer() is not { } career)
            return 0;

        try
        {
            var game = _gameProp.GetValue(p);
            if (game == null) return 0;
            _careerEarnMethod.Invoke(career, [game, nationKey, delta, reason ?? "for wartime service"]);
            return delta;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return 0;
        }
    }

    public int AwardCareerMeritForFaction(int factionIndex, string nationKey, int delta, string reason)
    {
        if (!_bound || delta <= 0 || string.IsNullOrWhiteSpace(nationKey)) return 0;
        if (_awardCareerMeritForFactionMethod != null && factionIndex >= 0 && CurrentPolitics() is { } p)
        {
            try
            {
                var res = _awardCareerMeritForFactionMethod.Invoke(p, [factionIndex, nationKey, delta, reason ?? "for wartime service"]);
                return res is int n && n > 0 ? n : 0;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return 0;
            }
        }
        return AwardCareerMerit(nationKey, delta, reason);
    }

    string ResolveNodeId(object? chronicle, string townRecordId)
    {
        if (string.IsNullOrEmpty(townRecordId) || chronicle == null || _siteOfMethod == null) return "";
        int siteIdx = ToInt(_siteOfMethod.Invoke(chronicle, [townRecordId]), -1);
        if (_population != null && siteIdx >= 0 && siteIdx < _population.Sites.Count)
        {
            string instanceId = _population.Sites[siteIdx].InstanceId;
            if (!string.IsNullOrWhiteSpace(instanceId))
                return $"town:{instanceId}";
        }

        // Display-name fallback if InstanceId was unavailable
        if (siteIdx >= 0 && _townMethod != null)
        {
            var townFact = _townMethod.Invoke(chronicle, [siteIdx]);
            string name = townFact != null ? ReadString(townFact, "Name") : "";
            if (!string.IsNullOrEmpty(name))
                return _findNodeByName(name) ?? "";
        }
        return "";
    }

    /// <summary>
    /// Installs an optional Harmony postfix on <c>KuoLivingWorld.Warfare.Army(IPolitics, string, Options)</c>
    /// so army levy caps follow Supply Lines nation health. Fails closed if KUO is missing or changes signature.
    /// Idempotent — safe to retry on first world tick if KUO loaded after KuoSupplyBridge.
    /// </summary>
    public static bool TryInstallArmyPatch(Harmony harmony, Func<string, double> multiplierForNation, Action<string> log)
    {
        if (s_armyPatchInstalled)
        {
            ArmyPatchState.MultiplierForNation = multiplierForNation;
            return true;
        }

        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "KuoLivingWorld", StringComparison.Ordinal));
            if (asm == null)
            {
                log("army supply scaling patch deferred (KuoLivingWorld assembly not loaded yet)");
                return false;
            }

            var warType = asm.GetType("KuoLivingWorld.Warfare");
            var armyMethod = warType?.GetMethods(AnyInstance)
                .FirstOrDefault(m => m.Name == "Army" && m.ReturnType == typeof(int) && m.GetParameters().Length == 3);
            if (armyMethod == null)
            {
                log("army supply scaling patch skipped (Warfare.Army not found)");
                return false;
            }

            ArmyPatchState.MultiplierForNation = multiplierForNation;
            var postfix = new HarmonyMethod(typeof(ArmyPatchState), nameof(ArmyPatchState.ArmyPostfix));
            harmony.Patch(armyMethod, postfix: postfix);
            s_armyPatchInstalled = true;
            log("installed optional Harmony postfix on KuoLivingWorld.Warfare.Army");
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"army supply scaling patch skipped ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    internal static class ArmyPatchState
    {
        internal static Func<string, double>? MultiplierForNation;

        internal static void ArmyPostfix(string nation, ref int __result)
        {
            if (__result <= 0 || MultiplierForNation is not { } fn) return;
            double mult = fn(nation);
            if (!double.IsFinite(mult) || Math.Abs(mult - 1.0) < 0.001) return;
            __result = Math.Max(1, (int)Math.Round(__result * mult));
        }
    }

    static string ReadString(object o, string name)
    {
        var t = o.GetType();
        var v = t.GetField(name, AnyInstance)?.GetValue(o) ?? t.GetProperty(name, AnyInstance)?.GetValue(o);
        return v as string ?? "";
    }

    static int ReadInt(object o, string name)
    {
        var t = o.GetType();
        var v = t.GetField(name, AnyInstance)?.GetValue(o) ?? t.GetProperty(name, AnyInstance)?.GetValue(o);
        return ToInt(v);
    }

    static byte ReadByte(object o, string name)
    {
        var t = o.GetType();
        var v = t.GetField(name, AnyInstance)?.GetValue(o) ?? t.GetProperty(name, AnyInstance)?.GetValue(o);
        return v switch
        {
            byte b => b,
            Enum e => Convert.ToByte(e),
            int i => (byte)i,
            _ => 0,
        };
    }

    static double ReadDouble(object o, string name, double fallback = 0)
    {
        var t = o.GetType();
        var v = t.GetField(name, AnyInstance)?.GetValue(o) ?? t.GetProperty(name, AnyInstance)?.GetValue(o);
        return v switch
        {
            double d when double.IsFinite(d) => d,
            float f when float.IsFinite(f) => f,
            int i => i,
            _ => fallback,
        };
    }

    static int ToInt(object? v, int fallback = 0) => v switch
    {
        int i => i,
        long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
        _ => fallback,
    };
}
