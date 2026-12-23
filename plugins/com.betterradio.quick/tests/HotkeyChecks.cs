using System.Text.Json;
using BetterRadio.Quick;

internal static class HotkeyChecks
{
    private static readonly Hotkey F3 = new(114, "F3"), F8 = new(119, "F8");
    private static readonly Reply Saved = Ok(new { vk = 119, label = "F8", applies = "next_launch" });
    private static Reply Ok(object result) => new("test", JsonSerializer.SerializeToElement(result, Radio.Json));

    internal static async Task RunAsync(Action<bool, string> check)
    {
        string[] labels = [.. "0123456789BCEFGHIJKLMNOPRTUVXYZ;=,-./[]\\'".Select(c => c.ToString()),
            .. Enumerable.Range(1, 12).Select(i => $"F{i}"), .. Enumerable.Range(0, 10).Select(i => $"NumPad{i}")];
        check(labels.Length == 63 && labels.Select(Hotkeys.Parse).Order().SequenceEqual(Enumerable.Range(0, 256).Where(Radio.ValidVk)),
            "picker maps all 63 supported keys exactly once");
        foreach (string mode in new[] { "observe", "attached" })
        {
            using var client = new Script();
            var radio = new RadioSession(client, mode);
            var target = new Target("id", "repo/name", "1", "build", 123);
            var status = new Status(target, "running", "loaded", "ready", "available", "r1", "run", null, default, null);
            var card = await radio.ReadAsync(target, default, status);
            check(card.Hotkey == null && await radio.SetKeyAsync(F3, F8.Vk, default) == "unknown",
                $"{mode} cannot read or write even when advertised");
        }

        foreach (string[] methods in new string[][] { [], ["set_hotkey"], ["get_hotkey"] })
        {
            using var client = new Script { Session = new("instance", methods, []) };
            bool readable = methods.Contains("get_hotkey");
            if (readable) client.Expect("get_hotkey", Ok(F3));
            var radio = new RadioSession(client, "offline");
            var card = await radio.ReadAsync(null, default);
            check(card.Hotkey == (readable ? F3 : null) && await radio.SetKeyAsync(F3, F8.Vk, default) == "unknown" &&
                client.Done, "read-only and incomplete capability sets cannot write");
        }

        using (var client = new Script())
        {
            var radio = new RadioSession(client, "offline");
            check(await radio.SetKeyAsync(F3, F8.Vk, default) == "changed", "cannot invent a default before reading");
            foreach (object malformed in new object[] { new { }, new { vk = "114", label = "F3" }, new Hotkey(87, "W"),
                new Hotkey(114, ""), new Hotkey(114, "F8"), new Hotkey(114, "F3\n"), new Hotkey(114, new string('X', 21)) })
            {
                client.Expect("get_hotkey", Ok(malformed));
                check((await radio.ReadAsync(null, default)).Hotkey == null && client.Done, "reject malformed hotkey");
            }
            client.Expect("get_hotkey", Ok(F3));
            check((await radio.ReadAsync(null, default)).Hotkey == F3, "display the helper's actual key");
            check(await radio.SetKeyAsync(F3, 87, default) == "invalidKey" &&
                await radio.SetKeyAsync(F3, F3.Vk, default) == "" && client.Done, "invalid and unchanged keys never write");
            client.Expect("set_hotkey", Saved);
            client.Expect("get_hotkey", Ok(F8));
            check(await radio.SetKeyAsync(F3, F8.Vk, default) == "next" && radio.LastHotkey == F8 && client.Done,
                "success requires a matching readback and applies next launch");
            check(await radio.SetKeyAsync(F3, 115, default) == "changed", "reject stale dialog without another write");
        }

        foreach (var (code, label) in new[] { ("HOTKEY_CONFLICT", "keyConflict"), ("SETTINGS_CHANGED", "changed"),
            ("BUSY", "busy"), ("STORAGE_ERROR", "profileUnavailable"), ("TIMEOUT", "unconfirmed"),
            ("DISCONNECTED", "unconfirmed") })
        {
            using var client = new Script();
            var radio = new RadioSession(client, "offline");
            client.Expect("get_hotkey", Ok(F3));
            await radio.ReadAsync(null, default);
            int delay = code == "BUSY" ? 1000 : 0;
            client.Expect("set_hotkey", Reply.Failure(code, delay: delay));
            if (code == "SETTINGS_CHANGED") client.Expect("get_hotkey", Ok(F8));
            var expected = label switch { "changed" => F8, "unconfirmed" => null, _ => F3 };
            check(await radio.SetKeyAsync(F3, F8.Vk, default) == label && radio.LastHotkey == expected &&
                radio.RetryAfterMs == delay && client.Done, $"{code} does not retry or claim success");
        }

        foreach (var (ack, read, actual) in new (Reply, Reply, Hotkey?)[]
        {
            (Saved, Ok(F3), F3), (Saved, Reply.Failure("BUSY"), null), (Saved, Ok(new { vk = 119 }), null),
            (Ok(new { }), Ok(F8), F8), (Ok(new { vk = 119, label = "F8", applies = "live" }), Ok(F8), F8),
            (Ok(new { vk = 114, label = "F3", applies = "next_launch" }), Ok(F8), F8)
        })
        {
            using var client = new Script();
            var radio = new RadioSession(client, "offline");
            client.Expect("get_hotkey", Ok(F3));
            await radio.ReadAsync(null, default);
            client.Expect("set_hotkey", ack);
            client.Expect("get_hotkey", read);
            check(await radio.SetKeyAsync(F3, F8.Vk, default) == "unconfirmed" && radio.LastHotkey == actual &&
                client.Done, "ambiguous write reports only the value actually read back");
        }
    }

    private sealed class Script : IBetterRadioClient
    {
        private readonly Queue<(string Method, Reply Reply)> _steps = new();
        public Capabilities? Session { get; init; } = new("instance", ["get_status", "get_hotkey", "set_hotkey"], []);
        internal bool Done => _steps.Count == 0;
        internal void Expect(string method, Reply reply) => _steps.Enqueue((method, reply));
        public Task<Reply> SendAsync(string method, object parameters, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!_steps.TryDequeue(out var step) || method != step.Method)
                throw new InvalidOperationException($"Unexpected request: {method}");
            var args = JsonSerializer.SerializeToElement(parameters, Radio.Json);
            if (method == "get_hotkey" ? args.EnumerateObject().Any() : args.EnumerateObject().Count() != 2 ||
                args.GetProperty("expectedVk").GetInt32() != 114 || args.GetProperty("vk").GetInt32() != 119)
                throw new InvalidOperationException("Unexpected hotkey arguments");
            return Task.FromResult(step.Reply);
        }
        public void Dispose() { }
    }
}
