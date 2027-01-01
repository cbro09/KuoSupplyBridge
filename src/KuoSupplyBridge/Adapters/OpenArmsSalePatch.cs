using System.Reflection;
using HarmonyLib;
using Meitou.Simulation;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Captured sale of a single slave handed over during <c>OpenArms.Slavery.SlaveSale.SellTo</c>
/// (used by both the Overseer Market Caravan and bulk slaver dialogue).
/// </summary>
public readonly record struct OpenArmsSlaveSale(
    World World,
    int Slot,
    CharacterCold Buyer,
    int SellerFaction,
    long BasePrice,
    string SlaveName);

/// <summary>
/// Zero-compile-dependency, fail-closed Harmony patch targeting <c>OpenArms.Slavery.SlaveSale</c>
/// (<c>SellTo</c> + private <c>Hand</c>). Open Arms pays via <c>FixtureRegistry.Enslave</c> and
/// <c>Played.Pay</c> directly without calling vanilla <c>CharacterTrading.Sell</c>, so this hook
/// feeds those sales into Supply Lines <c>Good.Labour</c> stock and scarcity pricing after
/// <c>SellTo</c> has credited the seller's purse.
/// </summary>
public static class OpenArmsSalePatch
{
    public const string SlaveSaleTypeName = "OpenArms.Slavery.SlaveSale";

    const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    sealed class SaleFrame(int sellerFaction)
    {
        public int SellerFaction { get; } = sellerFaction;
        public List<OpenArmsSlaveSale> Sales { get; } = [];
    }

    static volatile bool _installed;
    static bool _loggedMissingType;
    static bool _loggedMissingMembers;
    static Action<OpenArmsSlaveSale>? _onSold;

    [ThreadStatic]
    static int _sellToDepth;
    [ThreadStatic]
    static Stack<SaleFrame>? _frames;

    public static bool IsInstalled => _installed;
    public static bool IsInSellTo => _sellToDepth > 0;

    public static bool TryInstall(
        Harmony harmony,
        Action<OpenArmsSlaveSale> onSold,
        Action<string> log) =>
        TryInstall(harmony, onSold, log, SlaveSaleTypeName);

    internal static bool TryInstall(
        Harmony harmony,
        Action<OpenArmsSlaveSale> onSold,
        Action<string> log,
        string typeName)
    {
        _onSold = onSold;
        if (_installed) return true;

        try
        {
            Type? targetType = FindTargetType(typeName);
            if (targetType == null)
            {
                if (!_loggedMissingType)
                {
                    _loggedMissingType = true;
                    log($"open-arms sale patch: {typeName} not found (disabled safely; will retry on world ready).");
                }
                return false;
            }

            return TryInstallOnType(harmony, targetType, onSold, log);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"open-arms sale patch failed (disabled safely): {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal static bool TryInstallOnType(
        Harmony harmony,
        Type targetType,
        Action<OpenArmsSlaveSale> onSold,
        Action<string> log)
    {
        _onSold = onSold;
        if (_installed) return true;

        try
        {
            var sellTo = targetType.GetMethod("SellTo", AnyStatic, null, [typeof(World), typeof(CharacterId), typeof(int)], null);
            var hand = targetType.GetMethod("Hand", AnyStatic, null, [typeof(World), typeof(int), typeof(CharacterCold), typeof(int)], null);

            if (sellTo == null || sellTo.ReturnType != typeof(long) || hand == null || hand.ReturnType != typeof(long))
            {
                if (!_loggedMissingMembers)
                {
                    _loggedMissingMembers = true;
                    log($"open-arms sale patch: {targetType.FullName} SellTo/Hand signature mismatch (disabled safely).");
                }
                return false;
            }

            var sellPre = typeof(OpenArmsSalePatch).GetMethod(nameof(SellToPrefix), BindingFlags.NonPublic | BindingFlags.Static)!;
            var sellPost = typeof(OpenArmsSalePatch).GetMethod(nameof(SellToPostfix), BindingFlags.NonPublic | BindingFlags.Static)!;
            var sellFin = typeof(OpenArmsSalePatch).GetMethod(nameof(SellToFinalizer), BindingFlags.NonPublic | BindingFlags.Static)!;
            var handPost = typeof(OpenArmsSalePatch).GetMethod(nameof(HandPostfix), BindingFlags.NonPublic | BindingFlags.Static)!;

            harmony.Patch(
                sellTo,
                prefix: new HarmonyMethod(sellPre),
                postfix: new HarmonyMethod(sellPost),
                finalizer: new HarmonyMethod(sellFin));
            harmony.Patch(
                hand,
                postfix: new HarmonyMethod(handPost));

            _installed = true;
            log($"open-arms sale patch active ({targetType.FullName}.SellTo + Hand)");
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"open-arms sale patch failed (disabled safely): {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal static void ResetForTests()
    {
        _installed = false;
        _loggedMissingType = false;
        _loggedMissingMembers = false;
        _onSold = null;
        _sellToDepth = 0;
        _frames = null;
    }

    static Type? FindTargetType(string typeName)
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            Type? t = null;
            try
            {
                t = assemblies[i].GetType(typeName, throwOnError: false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            if (t != null) return t;
        }
        return null;
    }

    internal static void SellToPrefix(World world, CharacterId slaver, int seller)
    {
        int effectiveSeller = seller >= 0 ? seller : (world?.Player.Faction ?? -1);
        _sellToDepth++;
        _frames ??= new Stack<SaleFrame>();
        _frames.Push(new SaleFrame(effectiveSeller));
    }

    internal static void HandPostfix(World world, int slot, CharacterCold buyer, int seller, long __result)
    {
        // Ignore Hand calls outside SellTo (e.g. OpenArms SellCaptive where an NPC sells a player captive).
        if (_sellToDepth <= 0 || _frames is not { Count: > 0 } frames) return;
        if (__result <= 0 || world == null || buyer == null) return;

        var frame = frames.Peek();
        int effectiveSeller = seller >= 0 ? seller : frame.SellerFaction;
        string name = "";
        try
        {
            name = world.Characters.Cold(slot)?.Name ?? "";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }

        frame.Sales.Add(new OpenArmsSlaveSale(world, slot, buyer, effectiveSeller, __result, name));
    }

    internal static void SellToPostfix()
    {
        if (_frames is not { Count: > 0 } frames) return;
        var frame = frames.Peek();
        if (frame.Sales.Count == 0) return;

        var batch = frame.Sales.ToArray();
        frame.Sales.Clear();

        var callback = _onSold;
        if (callback == null) return;

        for (int i = 0; i < batch.Length; i++)
        {
            try
            {
                callback(batch[i]);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Never disrupt Open Arms slave sales if bridge state fails.
            }
        }
    }

    internal static Exception? SellToFinalizer(Exception? __exception)
    {
        if (_frames is { Count: > 0 } frames) frames.Pop();
        if (_sellToDepth > 0) _sellToDepth--;
        return __exception;
    }
}
