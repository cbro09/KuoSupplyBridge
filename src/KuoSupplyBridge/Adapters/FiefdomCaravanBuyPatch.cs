using System.Collections;
using System.Reflection;
using HarmonyLib;
using Meitou.Simulation;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Zero-compile-dependency, fail-closed Harmony patch on
/// <c>Fiefdom.FiefdomSystem.BuyDesiredGoodsAtDestinationTown</c>.
/// Tracks items appended to <c>TraderTrip.Manifest</c> during outgoing caravan purchases
/// and notifies <see cref="KuoSupplyBridgeSystem"/> so NPC town Supply Lines stock drains
/// whenever a Fiefdom caravan buys desired goods (preventing one-way economy inflation).
/// </summary>
public static class FiefdomCaravanBuyPatch
{
    public const string FiefdomSystemTypeName = "Fiefdom.FiefdomSystem";
    public const string BuyMethodName = "BuyDesiredGoodsAtDestinationTown";

    const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    static volatile bool _installed;
    static bool _loggedMissingType;
    static bool _loggedMissingMembers;
    static Action<World, string, string, int>? _onBought;
    static PropertyInfo? _destIdProp;
    static PropertyInfo? _manifestProp;
    static FieldInfo? _manifestField;
    static FieldInfo? _packManifestsField;

    readonly struct BuySnapshot(int manifestStart, Dictionary<ulong, int>? packStarts)
    {
        public readonly int ManifestStart = manifestStart;
        public readonly Dictionary<ulong, int>? PackStarts = packStarts;
    }

    public static bool IsInstalled => _installed;

    public static bool TryInstall(
        Harmony harmony,
        Action<World, string, string, int> onBought,
        Action<string> log) =>
        TryInstall(harmony, onBought, log, FiefdomSystemTypeName);

    internal static bool TryInstall(
        Harmony harmony,
        Action<World, string, string, int> onBought,
        Action<string> log,
        string typeName)
    {
        _onBought = onBought;
        if (_installed) return true;

        try
        {
            Type? targetType = FindTargetType(typeName);
            if (targetType == null)
            {
                if (!_loggedMissingType)
                {
                    _loggedMissingType = true;
                    log($"fiefdom caravan buy patch: {typeName} not found (disabled safely; will retry on world ready).");
                }
                return false;
            }

            return TryInstallOnType(harmony, targetType, onBought, log);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"fiefdom caravan buy patch failed (disabled safely): {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal static bool TryInstallOnType(
        Harmony harmony,
        Type targetType,
        Action<World, string, string, int> onBought,
        Action<string> log)
    {
        _onBought = onBought;
        if (_installed) return true;

        var method = targetType.GetMethods(AnyInstance)
            .FirstOrDefault(m =>
                string.Equals(m.Name, BuyMethodName, StringComparison.Ordinal) &&
                m.GetParameters() is { Length: 7 } ps &&
                ps[0].ParameterType == typeof(World));

        if (method == null)
        {
            if (!_loggedMissingMembers)
            {
                _loggedMissingMembers = true;
                log($"fiefdom caravan buy patch: {targetType.FullName}.{BuyMethodName}(7 args) not found (disabled safely).");
            }
            return false;
        }

        // Param index 4 is TraderTrip (world, town, state, cold, trip, buyInv, traderPos).
        var tripType = method.GetParameters()[4].ParameterType;
        var destIdProp = tripType.GetProperty("DestinationId", AnyInstance);
        var manifestProp = tripType.GetProperty("Manifest", AnyInstance);
        var manifestField = manifestProp == null ? tripType.GetField("Manifest", AnyInstance) : null;

        if (destIdProp == null || (manifestProp == null && manifestField == null))
        {
            if (!_loggedMissingMembers)
            {
                _loggedMissingMembers = true;
                log($"fiefdom caravan buy patch: {tripType.FullName}.DestinationId/Manifest missing (disabled safely).");
            }
            return false;
        }

        _destIdProp = destIdProp;
        _manifestProp = manifestProp;
        _manifestField = manifestField;
        // Optional pack-animal overflow manifest dictionary (fail-soft if absent).
        _packManifestsField = targetType.GetField("_packManifests", AnyInstance);

        var prefix = new HarmonyMethod(typeof(FiefdomCaravanBuyPatch), nameof(BuyPrefix));
        var postfix = new HarmonyMethod(typeof(FiefdomCaravanBuyPatch), nameof(BuyPostfix));
        harmony.Patch(method, prefix: prefix, postfix: postfix);
        _installed = true;
        log($"fiefdom caravan buy patch active ({targetType.FullName}.{BuyMethodName}, packOverflow={_packManifestsField != null})");
        return true;
    }

    internal static void ResetForTests()
    {
        _installed = false;
        _loggedMissingType = false;
        _loggedMissingMembers = false;
        _onBought = null;
        _destIdProp = null;
        _manifestProp = null;
        _manifestField = null;
        _packManifestsField = null;
    }

    static Type? FindTargetType(string typeName)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!string.Equals(asm.GetName().Name, "Fiefdom", StringComparison.Ordinal))
                continue;
            var t = asm.GetType(typeName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    static IList? ReadManifest(object? trip)
    {
        if (trip == null) return null;
        object? raw = _manifestProp != null
            ? _manifestProp.GetValue(trip)
            : _manifestField?.GetValue(trip);
        return raw as IList;
    }

    static IDictionary? ReadPackManifests(object? instance)
    {
        if (instance == null || _packManifestsField == null) return null;
        return _packManifestsField.GetValue(instance) as IDictionary;
    }

    static void BuyPrefix(object? __instance, object? __4, out BuySnapshot __state)
    {
        try
        {
            var manifest = ReadManifest(__4);
            int manifestStart = manifest?.Count ?? -1;

            Dictionary<ulong, int>? packStarts = null;
            if (ReadPackManifests(__instance) is { } dict)
            {
                packStarts = new Dictionary<ulong, int>(dict.Count);
                foreach (DictionaryEntry entry in dict)
                {
                    if (entry.Key is ulong animalId && entry.Value is IList list)
                        packStarts[animalId] = list.Count;
                }
            }

            __state = new BuySnapshot(manifestStart, packStarts);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            __state = new BuySnapshot(-1, null);
        }
    }

    static void BuyPostfix(object? __instance, World __0, object? __4, BuySnapshot __state)
    {
        if (__state.ManifestStart < 0 || __4 == null || _onBought == null) return;

        try
        {
            string? destId = _destIdProp?.GetValue(__4) as string;
            if (string.IsNullOrWhiteSpace(destId)) return;

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);

            var manifest = ReadManifest(__4);
            if (manifest != null && manifest.Count > __state.ManifestStart)
            {
                for (int i = __state.ManifestStart; i < manifest.Count; i++)
                {
                    if (manifest[i] is not string recordId || string.IsNullOrWhiteSpace(recordId)) continue;
                    counts[recordId] = counts.GetValueOrDefault(recordId) + 1;
                }
            }

            if (ReadPackManifests(__instance) is { } dict)
            {
                foreach (DictionaryEntry entry in dict)
                {
                    if (entry.Key is not ulong animalId || entry.Value is not IList list) continue;
                    int start = __state.PackStarts != null && __state.PackStarts.TryGetValue(animalId, out int prev)
                        ? prev
                        : 0;
                    if (list.Count <= start) continue;

                    for (int i = start; i < list.Count; i++)
                    {
                        if (list[i] is not string recordId || string.IsNullOrWhiteSpace(recordId)) continue;
                        counts[recordId] = counts.GetValueOrDefault(recordId) + 1;
                    }
                }
            }

            foreach (var kv in counts)
                _onBought(__0, destId, kv.Key, kv.Value);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never disrupt Fiefdom's purchase flow.
        }
    }
}
