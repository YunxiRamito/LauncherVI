namespace LauncherVI.Engine;

/// <summary>Both editors use the same defaults and INI semantics. A swap edits one document before its single atomic save.</summary>
internal sealed class KeybindAssignments(PortLaunchProfile profile, ControlsIniDocument document)
{
    internal readonly record struct Slot(PortKeybindAction Action, bool Secondary = false);

    internal bool HasSecondary(PortKeybindAction action) => profile.KeybindSchema?.DualSlot == true
        && (profile.Id != "vodka-09" || !Vodka09Bindings.SingleKey(action.Key));

    private string Section(PortKeybindAction action) =>
        action.Section.Length > 0 ? action.Section : document.KeysSection;

    internal (string Primary, string Secondary) Read(PortKeybindAction action)
    {
        string? raw = document.BackingIni.Get(Section(action), action.Key);
        if (raw is null)
        {
            if (profile.Id == "vodka-09" && Vodka09Bindings.MissingPitchIsUnbound(document, action.Key))
                return ("", "");
            return Defaults(action);
        }
        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        return (LauncherControlsIni.NormalizeToken(parts[0]),
            HasSecondary(action) && parts.Length > 1 ? LauncherControlsIni.NormalizeToken(parts[1]) : "");
    }

    private (string Primary, string Secondary) Defaults(PortKeybindAction action) =>
        (LauncherControlsIni.NormalizeToken(action.DefaultBinding),
            HasSecondary(action) ? LauncherControlsIni.NormalizeToken(action.DefaultSecondary) : "");

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal bool IsModified(PortKeybindAction action)
    {
        var actual = Read(action);
        var defaults = Defaults(action);
        return !Same(actual.Primary, defaults.Primary) || !Same(actual.Secondary, defaults.Secondary);
    }

    internal string Value(Slot slot)
    {
        var pair = Read(slot.Action);
        return slot.Secondary ? pair.Secondary : pair.Primary;
    }

    // Different groups can intentionally reuse the same inputs (e.g. walking and driving).
    internal IEnumerable<Slot> Conflicts(PortKeybindGroup group, Slot target, string token)
    {
        if (token.Length == 0 || Same(token, Value(target))) yield break;
        foreach (var action in group.Actions)
        {
            var pair = Read(action);
            if (Same(pair.Primary, token)) yield return new(action);
            if (Same(pair.Secondary, token)) yield return new(action, true);
        }
    }

    internal void Assign(Slot target, string token, Slot? swap = null)
    {
        if (target.Secondary && !HasSecondary(target.Action))
            throw new ArgumentException("This action supports only one key.", nameof(target));
        var (primary, secondary) = Read(target.Action);
        if (swap is { } other)
        {
            if (other == target || !Same(Value(other), token))
                throw new ArgumentException("The other binding has changed.", nameof(swap));
            if (other.Action == target.Action)
            {
                Write(target.Action, secondary, primary);
                return;
            }
            Assign(other, target.Secondary ? secondary : primary);
        }
        Write(target.Action, target.Secondary ? primary : token, target.Secondary ? token : secondary);
    }

    internal void Reset(PortKeybindAction action)
    {
        var pair = Defaults(action);
        Write(action, pair.Primary, pair.Secondary);
    }

    internal void ResetAll()
    {
        foreach (var group in profile.KeybindSchema!.Groups)
            foreach (var action in group.Actions)
                document.BackingIni.Remove(Section(action), action.Key);
    }

    private void Write(PortKeybindAction action, string primary, string secondary)
    {
        // INI lists have no empty leading slot. Clearing the primary promotes the remaining key.
        if (primary.Length == 0) (primary, secondary) = (secondary, "");
        if (Same(primary, secondary)) secondary = "";
        var defaults = Defaults(action);
        string value = secondary.Length == 0 ? primary : $"{primary}, {secondary}";
        if (profile.Id == "vodka-09" && Vodka09Bindings.WritePitch(document, action, value)) return;
        if (Same(primary, defaults.Primary) && Same(secondary, defaults.Secondary))
            document.BackingIni.Remove(Section(action), action.Key);
        else if (value.Length == 0)
            document.ClearBinding(action.Key, Section(action));
        else
            document.SetBinding(action.Key, value, Section(action));
    }
}
