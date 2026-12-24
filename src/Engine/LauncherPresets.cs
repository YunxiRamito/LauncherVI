using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed record PresetChange(string Key, string Group, string Label, string Before, string After,
    bool Supported, bool Changed, bool CanPin = false, bool Pinned = false, bool ChangedWhenPinned = false)
{
    internal bool ChangesWith(bool pinSupported) => pinSupported ? ChangedWhenPinned : Changed;
}

internal sealed record PresetPreview(PresetData Source, IReadOnlyList<PresetChange> Changes,
    bool Shared, string Compatibility, string Stamp);

internal sealed record LocalPreset(string Id, string Name, PresetData Data, bool IsBackup, DateTimeOffset CreatedAt);

internal static partial class LauncherPresets
{
    private sealed record Field(string Key, PortProfilePage Page, PortProfileOption? Option, PortKeybindAction? Action,
        int BindingLimit = 4)
    {
        internal string Target => Option?.Target ?? "controls-ini";
        internal string Label(string locale) => Option?.Label(locale) ?? Action!.Label(locale);
        internal string DefaultBinding => Action!.DefaultSecondary.Length > 0
            ? $"{Action.DefaultBinding}, {Action.DefaultSecondary}" : Action.DefaultBinding;

        // Pin eligibility and the storage destination come solely from the resolved local schema.
        internal bool CanPin(State state, string value) => Option is { Target: "ini" } option &&
            GameSettingPins.CanPinValue(state.Profile, option, value);

        internal bool IsPinned(State state) => Option is { Target: "ini" } option &&
            GameSettingPins.PinnedValue(state.Profile, option, state.Stored) is not null;

        internal string Display(string value, string locale)
        {
            if (Action is not null) return LauncherControlsIni.DisplayToken(value, locale);
            if (LauncherPortProfiles.IsBooleanKind(Option!.Kind))
                return (locale, value == "true") switch
                {
                    ("ja", true) => "オン", ("ja", false) => "オフ",
                    ("en", true) => "On", ("en", false) => "Off",
                    ("zh-Hant", true) => "開", ("zh-Hant", false) => "關",
                    (_, true) => "开", _ => "关",
                };
            return Option.Choices.FirstOrDefault(c => c.Value == value)?.Label(locale)
                ?? (value.Length == 0 ? "—" : value + (Option.Unit.Length > 0 ? $" {Option.Unit}" : ""));
        }

        internal bool Accepts(string? value)
        {
            if (value is null || value.Length > 96 || value.Any(char.IsControl)) return false;
            if (Action is not null)
            {
                if (value.Length == 0)
                    return Action.WriteNoneWhenEmpty || DefaultBinding.Length == 0;
                string[] parts = value.Split(", ", StringSplitOptions.None);
                return parts.Length <= BindingLimit && parts.All(Tokens.Contains);
            }
            if (LauncherPortProfiles.IsBooleanKind(Option!.Kind)) return value is "true" or "false";
            if (Option.Kind is "select" or "radio") return Option.Choices.Any(c => c.Value == value);
            if (value.Length == 0) return Option.Nullable && Option.DefaultValue.Length == 0;
            return Regex.IsMatch(value, @"\A-?[0-9]+(?:\.[0-9]+)?\z")
                && double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out double number)
                && number >= Option.Min && number <= Option.Max
                && (Option.Step is not >= 1 || number == Math.Truncate(number));
        }

        internal string Read(State state)
        {
            if (Action is not null)
            {
                string raw = state.Controls.GetBinding(Action.Key, Action.Section.Length > 0 ? Action.Section : null)
                    ?? DefaultBinding;
                return string.Join(", ", raw.Split(',', StringSplitOptions.TrimEntries));
            }
            string value = LauncherPortProfiles.ResolveEffectiveValue(state.Profile, Option!, state.Stored, state.Ini, state.Controls);
            if (LauncherPortProfiles.IsBooleanKind(Option!.Kind))
                return value.ToLowerInvariant() switch
                {
                    "true" or "1" or "on" or "yes" => "true",
                    "false" or "0" or "off" or "no" => "false",
                    _ => value,
                };
            return Option.Choices.FirstOrDefault(c => Same(c.Value, value))?.Value ?? value;
        }
    }

    private static readonly HashSet<string> Tokens = new(
        Enumerable.Range(1, 254).Select(key => LauncherControlsIni.TokenFromVirtualKey(key)!)
            .Concat(["Shift", "Ctrl", "Alt", "Mouse1", "Mouse2", "Mouse3", "Mouse4", "Mouse5", "WheelUp", "WheelDown"]),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "console", "useMfgUnlocker", "mfgUnlocker", "extra_mfg_unlocker", "dlcUnlock", "ultimateEdition",
        "viceCityPack", "phoneYoutube", "unimplemented", "hangTrace", "dred", "logStats",
        // Runtime-only additions are not part of the shared, versioned profile catalogue.
        "AircraftBumperYaw", "AircraftTenkeyless", "AutoPadLayout",
    };

    private static readonly ConditionalWeakTable<PortLaunchProfile, Dictionary<string, Field>> Fields = new();

    // Reuse the local catalogue for both directions. The payload cannot select an INI path or an option target.
    private static Dictionary<string, Field> Schema(PortLaunchProfile profile) => Fields.GetValue(profile, p =>
    {
        var fields = new Dictionary<string, Field>(StringComparer.Ordinal);
        void Add(PortProfilePage page, PortProfileOption option)
        {
            if (Excluded.Contains(option.Key) || option.Target is not ("ini" or "controls-ini" or "env" or "cli")
                || option.Kind is not ("select" or "radio" or "checkbox" or "toggle" or "number")
                || option.Kind == "number" && (option.Min is null || option.Max is null)
                || option.Target == "ini" && p.Storage.SettingsIni is null
                || option.Target == "controls-ini" && p.Storage.ControlsIni is null) return;
            fields.TryAdd(option.Key, new(option.Key, page, option, null));
        }

        foreach (var page in p.Pages)
            foreach (var option in page.Sections.SelectMany(s => s.Options))
                Add(page, option);

        var keys = p.Pages.FirstOrDefault(page => page.Id is "keybinds" or "controls");
        if (keys is not null && p.KeybindSchema is { } bindings && p.Storage.ControlsIni is not null)
        {
            foreach (var option in bindings.Settings) Add(keys, option);
            foreach (var action in bindings.Groups.SelectMany(g => g.Actions))
            {
                if (p.Id == "vodka-09" && action.Key is "Horn" or "AircraftRollLeft" or "AircraftRollRight"
                    or "AircraftFire" or "AircraftPitchForward" or "AircraftPitchBack" or "AircraftGear") continue;
                string key = "bind." + action.Key;
                // Older engines accept lists. Match the editable slots of each VODKA 0.9 action.
                int bindingLimit = p.Id != "vodka-09" ? 4 : Vodka09Bindings.SingleKey(action.Key) ? 1 : 2;
                fields.TryAdd(key, new(key, keys, null, action, bindingLimit));
            }
        }
        return fields;
    });

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Valid(PresetData? data) =>
        data is { SchemaVersion: 1, Settings.Count: > 0 and <= 512, RepositoryId.Length: > 0 and <= 128,
            GameVersion.Length: > 0 and <= 96, EndpointId.Length: > 0 and <= 96 }
        && Regex.IsMatch(data.RepositoryId, @"\A[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)?\z")
        && !data.RepositoryId.Split('/').Any(part => part is "." or "..")
        && data.GameVersion.Trim() == data.GameVersion
        && Regex.IsMatch(data.GameVersion, @"\A[A-Za-z0-9._+ -]+\z")
        && Regex.IsMatch(data.EndpointId, @"\A[A-Za-z0-9_.-]+\z")
        && data.Settings.All(pair => pair.Key.Length is > 0 and <= 96 && pair.Value is { Length: <= 96 }
            && !pair.Key.Any(char.IsControl) && !pair.Value.Any(char.IsControl));

    private static bool SameFamily(PresetData source, PresetData target)
    {
        if (!Same(source.RepositoryId, target.RepositoryId)) return false;
        if (source.EndpointId == target.EndpointId) return true;
        // A repository can explicitly assign different profiles to two builds. Never infer
        // a relationship merely from similar option names or the same upstream port family.
        var record = LauncherRuntime.RepositoryCatalog?.Find(source.RepositoryId);
        var version = record?.Versions.FirstOrDefault(v => Same(v.Name, source.GameVersion));
        if (version is not null)
            return LauncherPortProfiles.ResolveForRepo(source.RepositoryId, version, record)?.Id == source.EndpointId;
        // Historical builds can fall out of the online catalogue.
        return Same(target.RepositoryId, "skuza-oss/vodka") && Vodka(source.EndpointId) && Vodka(target.EndpointId);
    }

    private static bool Vodka(string id) => id is "vodka" or "vodka-08" or "vodka-09";

    private static bool CanUse(PortLaunchProfile from, PortLaunchProfile to, string key, string value) =>
        Schema(from).TryGetValue(key, out var origin) && Schema(to).TryGetValue(key, out var destination)
        && origin.Target == destination.Target && origin.Option?.Kind == destination.Option?.Kind
        && origin.Option?.Unit == destination.Option?.Unit && origin.Option?.TargetKey == destination.Option?.TargetKey
        && origin.Option?.CliFlag == destination.Option?.CliFlag && origin.Option?.Section == destination.Option?.Section
        && origin.Action?.Section == destination.Action?.Section
        && origin.Accepts(value) && destination.Accepts(value);

    private static string Grade(PresetData source, PresetData target, int supported) =>
        supported == 0 ? "incompatible" : supported < source.Settings.Count ? "partial"
        : source.EndpointId == target.EndpointId && Same(source.GameVersion, target.GameVersion) ? "exact" : "compatible";

    internal static string Compatibility(PresetData source, PresetData target)
    {
        if (!Valid(source) || !SameFamily(source, target)
            || LauncherPortProfiles.FindById(source.EndpointId) is not { } from
            || LauncherPortProfiles.FindById(target.EndpointId) is not { } to) return "incompatible";
        return Grade(source, target, source.Settings.Count(entry => target.Settings.ContainsKey(entry.Key)
            && CanUse(from, to, entry.Key, entry.Value)));
    }

    internal static PresetData? Capture() => ReadState()?.Data;

    internal static PresetPreview Preview(PresetData source, string locale)
    {
        if (!Valid(source)) throw new InvalidDataException();
        State state = ReadState() ?? throw new InvalidOperationException();
        var from = LauncherPortProfiles.FindById(source.EndpointId);
        bool compatible = from is not null && SameFamily(source, state.Data);
        var changes = new List<PresetChange>();
        foreach (var (key, value) in source.Settings)
        {
            if (compatible && state.Data.Settings.TryGetValue(key, out string? before)
                && CanUse(from!, state.Profile, key, value))
            {
                var field = Schema(state.Profile)[key];
                bool canPin = field.CanPin(state, value);
                bool pinned = field.IsPinned(state);
                changes.Add(new(key, field.Page.Title(locale), field.Label(locale), field.Display(before, locale),
                    field.Display(value, locale), true, before != value || pinned, canPin, pinned,
                    before != value || pinned != canPin));
            }
            else
            {
                string label = from is not null && Schema(from).TryGetValue(key, out var skipped)
                    ? skipped.Label(locale) : key;
                changes.Add(new(key, "—", label, "—", "—", false, false));
            }
        }
        // Freeze the source and the target so changing a selection, a file or the catalogue invalidates this preview.
        return new(source, changes, state.Shared, Grade(source, state.Data, changes.Count(c => c.Supported)),
            state.Stamp(source));
    }
}
