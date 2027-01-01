using System.Reflection;
using HarmonyLib;
using Meitou.Simulation;

namespace KuoSupplyBridge.Adapters;

/// <summary>
/// Optional Harmony postfixes on internal <c>Meitou.Simulation.Dialogue.CharacterTrading.Sell</c> and <c>BuyFree</c>
/// (resolved by reflection so zero internal coupling exists) to link NPC Slave Shop sales and purchases
/// directly into Supply Lines <c>Good.Labour</c> stock and pricing. Fails closed if Meitou changes signatures.
/// </summary>
public static class SlaveTradePatches
{
    const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    static volatile bool _sellInstalled;
    static volatile bool _buyInstalled;
    static volatile bool _donateGuardInstalled;
    [ThreadStatic]
    static int _donateRecruitDepth;
    static MethodInfo? _salePriceMethod;
    static Action<World, CharacterCold, CharacterCold, CharacterId>? _onSold;
    static Action<World, CharacterCold>? _onBought;

    public static bool IsSellPatchInstalled => _sellInstalled;
    public static bool IsBuyPatchInstalled => _buyInstalled;
    public static bool IsDonateGuardInstalled => _donateGuardInstalled;
    public static bool IsInstalled => _sellInstalled || _buyInstalled;

    public static long GetBaseSalePrice(CharacterCold captive, long fallback = 400)
    {
        if (_salePriceMethod == null)
        {
            var ct = typeof(World).Assembly.GetType("Meitou.Simulation.Dialogue.CharacterTrading");
            _salePriceMethod = ct?.GetMethod("SalePrice", AnyStatic, [typeof(CharacterCold), typeof(int)]);
        }
        if (_salePriceMethod == null) return fallback;
        try
        {
            var res = _salePriceMethod.Invoke(null, [captive, 0]);
            return res is long v && v > 0 ? v : fallback;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return fallback;
        }
    }

    public static bool TryInstall(
        Harmony harmony,
        Action<World, CharacterCold, CharacterCold, CharacterId> onSold,
        Action<World, CharacterCold> onBought,
        Action<string> log)
    {
        _onSold = onSold;
        _onBought = onBought;

        try
        {
            var ct = typeof(World).Assembly.GetType("Meitou.Simulation.Dialogue.CharacterTrading");
            if (ct == null)
            {
                log("slave-trade patch: CharacterTrading type not found (disabled safely).");
                return false;
            }

            _salePriceMethod = ct.GetMethod("SalePrice", AnyStatic, [typeof(CharacterCold), typeof(int)]);

            bool newlyInstalled = false;

            if (!_sellInstalled)
            {
                var sell = ct.GetMethod("Sell", AnyInstance, [typeof(World), typeof(CharacterCold), typeof(CharacterCold), typeof(CharacterId)]);
                if (sell != null)
                {
                    var post = typeof(SlaveTradePatches).GetMethod(nameof(SellPostfix), BindingFlags.NonPublic | BindingFlags.Static)!;
                    harmony.Patch(sell, postfix: new HarmonyMethod(post));
                    _sellInstalled = true;
                    newlyInstalled = true;
                }
                else
                {
                    log("slave-trade patch: CharacterTrading.Sell signature not found (disabled safely).");
                }
            }

            if (!_donateGuardInstalled)
            {
                var ds = typeof(World).Assembly.GetType("Meitou.Simulation.Dialogue.DialogueSystem");
                var donate = ds?.GetMethod("DonateRecruit", AnyInstance, [typeof(World), typeof(CharacterCold), typeof(CharacterCold), typeof(CharacterId)]);
                if (donate != null)
                {
                    var pre = typeof(SlaveTradePatches).GetMethod(nameof(DonateRecruitPrefix), BindingFlags.NonPublic | BindingFlags.Static)!;
                    var fin = typeof(SlaveTradePatches).GetMethod(nameof(DonateRecruitFinalizer), BindingFlags.NonPublic | BindingFlags.Static)!;
                    harmony.Patch(donate, prefix: new HarmonyMethod(pre), finalizer: new HarmonyMethod(fin));
                    _donateGuardInstalled = true;
                    newlyInstalled = true;
                }
                else
                {
                    log("slave-trade patch: warning — DialogueSystem.DonateRecruit signature not found (recruit donation guard inactive).");
                }
            }

            if (!_buyInstalled)
            {
                var buy = ct.GetMethod("BuyFree", AnyInstance, [typeof(World), typeof(int), typeof(CharacterCold), typeof(CharacterCold), typeof(CharacterId)]);
                if (buy != null)
                {
                    var post = typeof(SlaveTradePatches).GetMethod(nameof(BuyFreePostfix), BindingFlags.NonPublic | BindingFlags.Static)!;
                    harmony.Patch(buy, postfix: new HarmonyMethod(post));
                    _buyInstalled = true;
                    newlyInstalled = true;
                }
                else
                {
                    log("slave-trade patch: CharacterTrading.BuyFree signature not found (disabled safely).");
                }
            }

            if (newlyInstalled)
                log($"slave-trade patches active (sell={_sellInstalled}, buy={_buyInstalled}, donateGuard={_donateGuardInstalled})");

            return _sellInstalled && _buyInstalled;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"slave-trade patch failed (disabled safely): {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal static void DonateRecruitPrefix() => _donateRecruitDepth++;

    internal static Exception? DonateRecruitFinalizer(Exception? __exception)
    {
        if (_donateRecruitDepth > 0) _donateRecruitDepth--;
        return __exception;
    }

    internal static bool IsInDonateRecruit => _donateRecruitDepth > 0;

    internal static void SellPostfix(World world, CharacterCold c, CharacterCold slaver, CharacterId customer)
    {
        if (_donateRecruitDepth > 0 || OpenArmsSalePatch.IsInSellTo) return;
        try
        {
            _onSold?.Invoke(world, c, slaver, customer);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never disrupt vanilla slave trading if bridge state fails.
        }
    }

    static void BuyFreePostfix(World world, int slot, CharacterCold c, CharacterCold slaver, CharacterId player)
    {
        try
        {
            _onBought?.Invoke(world, slaver);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never disrupt vanilla slave purchasing if bridge state fails.
        }
    }
}
