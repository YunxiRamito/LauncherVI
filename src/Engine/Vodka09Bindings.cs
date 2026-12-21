namespace LauncherVI.Engine;

// VODKA v0.9.0-rc.4, launcher/src/pages/settings/bindings.ts and
// launcher/src-tauri/src/bindings.rs. The 0.8 schema is also used by older builds.
internal static class Vodka09Bindings
{
    private static Dictionary<string, string> Text(string cn, string tw, string en, string ja) =>
        new() { ["zh-CN"] = cn, ["zh-Hant"] = tw, ["en"] = en, ["ja"] = ja };

    private static PortProfileOption Toggle(string key, bool enabled,
        Dictionary<string, string> labels, Dictionary<string, string> descriptions) => new()
    {
        Key = key, TargetKey = key, Target = "controls-ini", Kind = "toggle",
        DefaultValue = enabled ? "1" : "0", Labels = labels, Descriptions = descriptions,
    };

    private static PortKeybindAction Action(string key, string binding,
        Dictionary<string, string> labels, Dictionary<string, string> descriptions) => new()
    {
        Key = key, DefaultBinding = binding, WriteNoneWhenEmpty = true,
        Labels = labels, Descriptions = descriptions,
    };

    private static readonly PortProfileOption[] Settings =
    [
        Toggle("AircraftBumperYaw", false,
            Text("飞行肩键偏航", "飛行肩鍵偏航", "Aircraft bumper yaw", "肩ボタンでヨー操作"),
            Text("用肩键控制偏航，并启用独立的飞行横滚和开火键。", "用肩鍵控制偏航，並啟用獨立的飛行滾轉和開火鍵。",
                "Use the bumpers for yaw and enable separate roll and fire bindings in flight.",
                "肩ボタンで機首を左右に振り、飛行専用のロールと射撃キーを有効にします。")),
        Toggle("AircraftTenkeyless", false,
            Text("无数字小键盘飞行布局", "無數字鍵盤飛行配置", "Tenkeyless flight controls", "テンキーレス飛行操作"),
            Text("开启飞行肩键偏航后，可用四个视角方向键控制俯仰和横滚。", "開啟飛行肩鍵偏航後，可用四個視角方向鍵控制俯仰和滾轉。",
                "With bumper yaw enabled, use the four look keys for pitch and roll.",
                "肩ボタンでのヨー操作が有効なとき、視点移動の４キーでピッチとロールを操作します。")),
        Toggle("AutoPadLayout", true,
            Text("跟随手柄布局", "跟隨控制器配置", "Match controller layout", "コントローラー配置に合わせる"),
            Text("让步行时的键盘操作跟随游戏内手柄布局。", "讓步行時的鍵盤操作跟隨遊戲內控制器配置。",
                "Match on-foot keyboard controls to the in-game controller layout.",
                "徒歩時のキー操作をゲーム内のコントローラー配置に合わせます。")),
    ];

    private static readonly PortKeybindAction[] VehicleActions =
    [
        Action("Horn", "N", Text("鸣笛", "鳴笛", "Horn", "クラクション"),
            Text("驾驶时按喇叭。", "駕駛時按喇叭。", "Sound the horn while driving.", "運転中にクラクションを鳴らします。")),
        Action("AircraftRollLeft", "", Text("向左横滚", "向左滾轉", "Roll left", "左ロール"),
            Text("开启飞行肩键偏航并绑定左右横滚键后，向左倾斜机身。", "開啟飛行肩鍵偏航並綁定左右滾轉鍵後，向左傾斜機身。",
                "Enable bumper yaw and bind both roll keys to bank left.", "肩ボタンのヨー操作を有効にし、左右のロールキーを設定すると機体を左に傾けます。")),
        Action("AircraftRollRight", "", Text("向右横滚", "向右滾轉", "Roll right", "右ロール"),
            Text("向右倾斜机身。清除任一横滚键可恢复共用移动键。", "向右傾斜機身。清除任一滾轉鍵可恢復共用移動鍵。",
                "Bank right. Clear either roll key to reuse the movement keys.", "機体を右に傾けます。片方の割り当てを解除すると移動キーに戻ります。")),
        Action("AircraftFire", "", Text("飞行专用开火键", "飛行專用開火鍵", "Aircraft fire override", "航空機専用の射撃キー"),
            Text("开启飞行肩键偏航后，可单独指定开火键。留空沿用原键位。", "開啟飛行肩鍵偏航後，可單獨指定開火鍵。留空沿用原鍵位。",
                "With bumper yaw enabled, set a separate fire key or leave it unbound to keep the original mapping.",
                "肩ボタンのヨー操作が有効なときに射撃キーを指定します。未設定なら元の操作を使います。")),
        Action("AircraftPitchForward", "Shift", Text("压低机头", "壓低機頭", "Pitch forward", "機首を下げる"),
            Text("同时绑定两个俯仰方向后，前进和后退键可控制油门。", "同時綁定兩個俯仰方向後，前進和後退鍵可控制油門。",
                "Bind both pitch directions to use forward and back for throttle.", "上下のピッチキーを設定すると、前後移動キーでスロットルを操作できます。")),
        Action("AircraftPitchBack", "Ctrl", Text("抬起机头", "抬起機頭", "Pitch back", "機首を上げる"),
            Text("清除任一俯仰方向可恢复用前进和后退键控制俯仰。", "清除任一俯仰方向可恢復用前進和後退鍵控制俯仰。",
                "Clear either pitch direction to use forward and back for pitch.", "片方の割り当てを解除すると、前後移動キーでピッチを操作できます。")),
        Action("AircraftGear", "G", Text("收放起落架", "收放起落架", "Landing gear", "着陸装置"),
            Text("驾驶飞机时收放起落架，优先于快速投掷。", "駕駛飛機時收放起落架，優先於快速投擲。",
                "Toggle the landing gear while piloting. Takes priority over quick throw.", "飛行中に脚を出し入れします。クイック投擲より優先されます。")),
    ];

    internal static PortKeybindSchema? Extend(PortKeybindSchema? schema)
    {
        if (schema is null) return null;
        var settings = schema.Settings.Select(o => o.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = schema.Groups.SelectMany(g => g.Actions).Select(a => a.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = schema.Groups.Select(g => new PortKeybindGroup
        {
            Id = g.Id,
            Labels = g.Labels,
            Actions = g.Actions.Select(SplitDefaults).ToList(),
        }).ToList();
        var added = VehicleActions.Where(a => !existing.Contains(a.Key)).ToArray();
        int index = groups.FindIndex(g => g.Id == "vehicles");
        if (index < 0 && added.Length > 0)
        {
            index = groups.Count;
            groups.Add(new PortKeybindGroup { Id = "vehicles" });
        }
        if (index >= 0)
            groups[index] = new PortKeybindGroup
            {
                Id = "vehicles",
                Labels = Text("载具与飞行器", "載具與飛行器", "Vehicles and aircraft", "車両と航空機"),
                Actions = [.. groups[index].Actions, .. added],
            };
        return new PortKeybindSchema
        {
            DualSlot = true,
            Settings = [.. schema.Settings, .. Settings.Where(s => !settings.Contains(s.Key))],
            Groups = groups,
        };
    }

    private static PortKeybindAction SplitDefaults(PortKeybindAction action)
    {
        if (!action.DefaultBinding.Contains(',') || action.DefaultSecondary.Length > 0)
            return action;
        var pair = action.DefaultBinding.Split(',', 2, StringSplitOptions.TrimEntries);
        return new PortKeybindAction
        {
            Key = action.Key, Labels = action.Labels, Descriptions = action.Descriptions,
            Section = action.Section, WriteNoneWhenEmpty = action.WriteNoneWhenEmpty,
            DefaultBinding = pair[0], DefaultSecondary = pair[1],
        };
    }

    internal static bool SingleKey(string key) => key is
        "Headlights" or "QuickThrow" or "SwitchShoulder" or "Dive" or "VehicleAim" or "Horn" or
        "Handbrake" or "AircraftYawLeft" or "AircraftYawRight" or "AircraftFire" or "AircraftGear" or "RightStickMouse";

    private static string? OtherPitch(string key) => key switch
    {
        "AircraftPitchForward" => "AircraftPitchBack",
        "AircraftPitchBack" => "AircraftPitchForward",
        _ => null,
    };

    // Once either pitch direction is explicit, the engine treats an omitted peer as unbound.
    internal static bool MissingPitchIsUnbound(ControlsIniDocument ini, string key) =>
        OtherPitch(key) is { } other && ini.BackingIni.Get(ini.KeysSection, other) is not null;

    internal static bool WritePitch(ControlsIniDocument ini, PortKeybindAction action, string value)
    {
        if (OtherPitch(action.Key) is not { } other) return false;
        if (ini.BackingIni.Get(ini.KeysSection, action.Key) is null && !MissingPitchIsUnbound(ini, action.Key))
            ini.SetBinding(other, other == "AircraftPitchBack" ? "Ctrl" : "Shift");
        ini.SetBinding(action.Key, value.Length == 0 ? "none" : value);
        return true;
    }
}
