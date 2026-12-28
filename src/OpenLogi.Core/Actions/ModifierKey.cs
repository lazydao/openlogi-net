using OpenLogi.Core.Localization;

namespace OpenLogi.Core.Actions;

/// <summary>
/// A standalone keyboard modifier key that can be held while a mouse button is
/// physically held down (<see cref="ActionKind.HoldModifier"/>). Member names
/// are the on-disk TOML vocabulary.
/// </summary>
public enum ModifierKey : byte
{
    [Label("Modifier_LeftAlt")] LeftAlt,
    [Label("Modifier_RightAlt")] RightAlt,
    [Label("Modifier_LeftCtrl")] LeftCtrl,
    [Label("Modifier_RightCtrl")] RightCtrl,
    [Label("Modifier_LeftShift")] LeftShift,
    [Label("Modifier_RightShift")] RightShift,
    [Label("Modifier_LeftWin")] LeftWin,
    [Label("Modifier_RightWin")] RightWin,
}

public static class ModifierKeyExtensions
{
    public static readonly ModifierKey[] All = Enum.GetValues<ModifierKey>();

    /// <summary>Localized display name for this modifier key.</summary>
    public static string Label(this ModifierKey key) =>
        Loc.Current[EnumMetadata.Get<ModifierKey, LabelAttribute>(key).ResourceKey];

    /// <summary>Parse a modifier name (case-insensitive, rejecting numeric values).</summary>
    public static bool TryParse(string? text, out ModifierKey key)
    {
        if (!string.IsNullOrWhiteSpace(text)
            && !char.IsDigit(text[0])
            && text[0] != '-'
            && Enum.TryParse(text.Trim(), ignoreCase: true, out key)
            && Enum.IsDefined(key))
            return true;
        key = default;
        return false;
    }
}
