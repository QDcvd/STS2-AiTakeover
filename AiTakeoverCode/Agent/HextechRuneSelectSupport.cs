using System.Collections;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

namespace AiTakeover.AiTakeoverCode.Agent;

/// <summary>
/// Drives the HextechRunes (ARAM: Mayhem) rune-selection overlay for solo climbs and the dsh bridge.
///
/// The screen belongs to another mod (a Steam Workshop bundle with per-game-version DLLs), so everything
/// here is reached by reflection. Hextech ships a presenter surface on purpose
/// (<c>PresenterChoose</c> / <c>PresenterConfirmEnemyOnly</c>): committing through it skips the screen's
/// anti-double-click guard and its optional "select, then confirm" preference, and it still works when a
/// third-party presenter owns the UI.
/// </summary>
internal static class HextechRuneSelectSupport
{
    public const string ScreenTypeName = "HextechRunes.HextechRuneSelectionScreen";

    private const BindingFlags InstanceFlags =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>True when the overlay on top is Hextech's rune picker.</summary>
    public static bool IsScreen(object? overlay) =>
        overlay != null && overlay.GetType().FullName == ScreenTypeName;

    public static bool IsLocked(object screen) => Read<bool>(screen, "PresenterLocked");

    private static bool IsSelfPick(object screen) => Read<bool>(screen, "SelfPickMode");

    public static bool IsGuarded(object screen) => IsSelfPick(screen)
        && TryInvoke(screen, "IsSelectionConfirmGuardActive", out var active) && active is true;

    /// <summary>Rune candidates; empty when the screen only asks for a confirmation.</summary>
    public static List<RelicModel> Options(object screen)
    {
        var relics = Read<IReadOnlyList<RelicModel>>(screen, IsSelfPick(screen) ? "_selfPickPool" : "CurrentRelics");
        return relics?.ToList() ?? [];
    }

    /// <summary>Extra footer text Hextech shows under a candidate (may be empty).</summary>
    public static string FooterText(object screen, int slot) =>
        !IsSelfPick(screen) && TryInvoke(screen, "PresenterOptionFooter", out var footer, slot) && footer is string text ? text : "";

    /// <summary>Rarity tier name of a candidate (may be empty).</summary>
    public static string RarityText(object screen, int slot) =>
        !IsSelfPick(screen) && TryInvoke(screen, "PresenterOptionRarity", out var rarity, slot) && rarity != null
            ? rarity.ToString() ?? ""
            : "";

    /// <summary>
    /// True when the screen has nothing to pick and only waits for its confirm/continue button: either the
    /// act ran out of rune options ("continue only") or the enemy-hex controls are what gets confirmed.
    /// </summary>
    public static bool CanConfirmEmpty(object screen) =>
        Read<bool>(screen, "_continueOnly") || Read<bool>(screen, "PresenterEnemyControls");

    /// <summary>Commits the rune in <paramref name="slot"/>.</summary>
    public static bool Choose(object screen, int slot)
    {
        if (IsLocked(screen) || slot < 0) return false;
        if (!IsSelfPick(screen))
            return TryInvoke(screen, "PresenterChoose", out _, slot) && IsLocked(screen);

        // PresenterChoose indexes the hidden initial draw, not the self-pick grid. ConfirmSelfPick
        // reduces the final list to one rune while carrying forward the original character weight.
        var pool = Read<IReadOnlyList<RelicModel>>(screen, "_selfPickPool");
        var buttons = Read<IList>(screen, "_selfPickButtons");
        return pool != null && buttons != null && slot < pool.Count && slot < buttons.Count
            && !IsGuarded(screen)
            && TryInvoke(screen, "SelectSelfPick", out _, buttons[slot], pool[slot])
            && ReferenceEquals(Read<RelicModel>(screen, "_selfPickSelected"), pool[slot])
            && TryInvoke(screen, "ConfirmSelfPick", out _) && IsLocked(screen);
    }

    /// <summary>Confirms a screen that has no rune candidates (continue / enemy-only).</summary>
    public static bool ConfirmEmpty(object screen) =>
        TryInvoke(screen, "PresenterConfirmEnemyOnly", out _) && IsLocked(screen);

    // ---- Reflection helpers ---------------------------------------------------------------

    private static T Read<T>(object instance, string member)
    {
        var type = instance.GetType();

        var property = type.GetProperty(member, InstanceFlags);
        if (property != null)
            return property.GetValue(instance) is T propertyValue ? propertyValue : default!;

        var field = type.GetField(member, InstanceFlags);
        if (field != null)
            return field.GetValue(instance) is T fieldValue ? fieldValue : default!;

        return default!;
    }

    private static bool TryInvoke(object instance, string methodName, out object? result, params object?[] args)
    {
        result = null;
        try
        {
            var method = instance.GetType()
                .GetMethods(InstanceFlags)
                .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == args.Length);
            if (method == null) return false;

            result = method.Invoke(instance, args);
            return true;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[HextechRunes] 调用 {methodName} 失败: {ex.GetBaseException().Message}");
            return false;
        }
    }
}
