using LauncherVI.Plugins;

namespace LauncherVI.Engine;

/// <summary>
/// Merges every plugin's mod contribution into one launch plan, and checks the mod graph before
/// anything is applied.
///
/// <para>Split out of <c>LauncherPluginHost</c> so it can be tested without WinUI: the host is
/// bound to the window types, this file only needs <see cref="LaunchPlan"/> and the contract.</para>
///
/// <para>Keep options with their values and respect the launcher's "--" boundary.
/// Environment variables overwrite an existing key. The caller handles files and notes.</para>
/// </summary>
internal static class LauncherModMerge
{
    /// <summary>One plugin's (already computed) contribution.</summary>
    internal sealed record Contribution(string PluginId, ModContribution Payload,
        IReadOnlyList<ModDefinition> Declared);

    internal static ModContribution Snapshot(ModContribution source)
    {
        var copy = new ModContribution();
        copy.Arguments.AddRange(source.Arguments);
        copy.ActiveMods.AddRange(source.ActiveMods);
        copy.Notes.AddRange(source.Notes);
        foreach (var item in source.Environment) copy.Environment.Add(item.Key, item.Value);
        foreach (var action in source.Files)
            copy.Files.Add(new ModFileAction
            {
                Kind = action.Kind, SourcePath = action.SourcePath, RelativeTarget = action.RelativeTarget,
                Overwrite = action.Overwrite
            });
        return copy;
    }

    // Await each started write even on cancellation. Do not leave a backup or copy running
    // after the caller releases the port lease. Publish arguments only for still-current grants.
    internal static async Task<Result> ApplyAsync(LaunchPlan plan, IReadOnlyList<Contribution> contributions,
        Func<string, bool> current, Func<string, ModFileAction, string> write,
        Action<string, string> failed, CancellationToken token)
    {
        foreach (var item in contributions)
        {
            token.ThrowIfCancellationRequested();
            if (item.Payload.Files.Count == 0 || !Validate(item, out _)) continue;
            foreach (var action in item.Payload.Files)
            {
                token.ThrowIfCancellationRequested();
                if (!current(item.PluginId)) break;
                string error;
                try { error = await Task.Run(() => write(item.PluginId, action), token); }
                catch (Exception ex) when (!token.IsCancellationRequested) { error = ex.Message; }
                token.ThrowIfCancellationRequested();
                if (error.Length > 0 && current(item.PluginId)) failed(item.PluginId, error);
            }
        }
        token.ThrowIfCancellationRequested();
        return Apply(plan, contributions.Where(item => current(item.PluginId)).ToArray());
    }

    /// <summary>Why a contribution was refused, in a form that can go straight into the launch log.</summary>
    internal sealed record Refusal(string PluginId, string Reason);

    internal sealed record Result(
        IReadOnlyList<Refusal> Refusals,
        IReadOnlyList<string> Notes,
        IReadOnlyList<Contribution> Applied);

    /// <summary>
    /// Checks every contribution's mod graph, then applies the contributions that passed.
    ///
    /// Refused contributions are not applied at all — half a mod is worse than none, and the note
    /// tells the player which mod asked for what.
    /// </summary>
    internal static Result Apply(LaunchPlan plan, IReadOnlyList<Contribution> contributions)
    {
        var refusals = new List<Refusal>();
        var notes = new List<string>();
        var applied = new List<Contribution>();
        var switches = new Dictionary<string, (string Argument, string PluginId)>(StringComparer.OrdinalIgnoreCase);

        foreach (Contribution contribution in contributions)
        {
            if (Validate(contribution, out string reason))
            {
                Merge(plan, contribution.Payload, contribution.PluginId, switches, notes);
                applied.Add(contribution);
                continue;
            }

            refusals.Add(new Refusal(contribution.PluginId, reason));
            notes.Add($"{contribution.PluginId} 的 Mod 未加载：{reason}");
        }

        return new Result(refusals, notes, applied);
    }

    /// <summary>
    /// Whether <paramref name="contribution"/>'s active mods satisfy their declared dependencies
    /// and do not conflict with each other.
    /// </summary>
    internal static bool Validate(Contribution contribution, out string reason)
    {
        reason = string.Empty;
        var payload = contribution.Payload;
        static bool Invalid(string? value) => value is null || value.Contains('\0');
        if (payload.Arguments.Any(Invalid) || payload.ActiveMods.Any(Invalid) || payload.Notes.Any(Invalid)
            || payload.Environment.Any(pair => Invalid(pair.Key) || pair.Key.Contains('=') || Invalid(pair.Value))
            || payload.Files.Any(file => file is null || Invalid(file.SourcePath) || Invalid(file.RelativeTarget)
                || !Enum.IsDefined(file.Kind)))
        {
            reason = "Mod 提交的数据无效";
            return false;
        }

        IReadOnlyList<string> active = payload.ActiveMods;
        if (active.Count == 0)
            return true;

        var declared = new Dictionary<string, ModDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in contribution.Declared)
        {
            if (mod is null || string.IsNullOrWhiteSpace(mod.Id) || !declared.TryAdd(mod.Id, mod)
                || mod.DependsOn is null || mod.DependsOn.Any(Invalid)
                || mod.ConflictsWith is null || mod.ConflictsWith.Any(Invalid))
            {
                reason = "Mod 声明重复或无效";
                return false;
            }
        }

        var activeSet = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);

        foreach (string id in active)
        {
            if (!declared.TryGetValue(id, out ModDefinition? definition))
            {
                // 声明了却没在 GetMods 里登记：说明插件的两处说法不一致，按拒绝处理。
                reason = $"加载了未声明的 Mod「{id}」";
                return false;
            }

            foreach (string need in definition.DependsOn)
            {
                if (need.Length > 0 && !activeSet.Contains(need))
                {
                    reason = $"「{definition.Name}」需要「{need}」，但这次没有加载它";
                    return false;
                }
            }

            foreach (string clash in definition.ConflictsWith)
            {
                if (clash.Length > 0 && activeSet.Contains(clash))
                {
                    reason = $"「{definition.Name}」与「{clash}」不能同时启用";
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Applies one already-validated contribution to <paramref name="plan"/>.</summary>
    internal static void Merge(LaunchPlan plan, ModContribution contribution, string pluginId,
        Dictionary<string, (string Argument, string PluginId)> switches, List<string> notes)
    {
        var args = contribution.Arguments;
        int boundary = plan.Args.IndexOf("--");
        int insert = boundary < 0 ? plan.Args.Count : boundary;
        int existing = insert;
        for (int i = 0; i < args.Count;)
        {
            string argument = args[i];
            if (argument == "--")
            {
                // The plugin explicitly supplied a game-side tail. Keep a single
                // separator and do not interpret any of its remaining arguments.
                if (boundary < 0) plan.Args.Add("--");
                var tail = args.GetRange(i + 1, args.Count - i - 1);
                if (!ContainsSequence(plan.Args, insert + 1, plan.Args.Count, tail))
                    plan.Args.AddRange(tail);
                break;
            }

            // Never deduplicate an individual value or the switch of a different
            // assignment. A repeated contribution on retry can be skipped as a unit.
            int start = i++;
            string? name = SwitchNameOf(argument);
            if (name is not null && !argument.Contains('='))
            {
                while (i < args.Count && args[i] != "--" &&
                    (SwitchNameOf(args[i]) is null || char.IsDigit(args[i][1])))
                    i++;
            }
            var group = args.GetRange(start, i - start);
            if (name is not null && ContainsSequence(plan.Args, 0, existing, group))
                continue;

            // 同一个开关被两个 Mod 设了不同的值：argv 顺序不动（端口怎么解析我们不知道），
            // 但要让玩家看见"以最后一个为准"，而不是默默丢掉前一个。
            if (name is not null
                && switches.TryGetValue(name, out var previous)
                && !string.Equals(previous.Argument, argument, StringComparison.Ordinal))
            {
                notes.Add($"{pluginId}：参数 {name} 与 {previous.PluginId} 的取值不同，以这次为准");
            }
            if (name is not null)
                switches[name] = (argument, pluginId);

            plan.Args.InsertRange(insert, group);
            insert += group.Count;
        }

        foreach (var (name, value) in contribution.Environment)
        {
            if (name.Length > 0)
                plan.Env[name] = value;
        }
    }

    private static bool ContainsSequence(List<string> args, int start, int end, List<string> group)
    {
        for (int position = start; position <= end - group.Count; position++)
        {
            int i = 0;
            while (i < group.Count && args[position + i] == group[i]) i++;
            if (i == group.Count) return true;
        }
        return false;
    }

    /// <summary>
    /// The switch a raw argv element belongs to, or null for a bare value.
    ///
    /// Handles <c>--name</c>, <c>-n</c> and <c>--name=value</c>; a value that follows a switch as
    /// a separate element is treated as a bare value (its owner is not knowable from the string
    /// alone, and guessing would rewrite argv in ways a port might not expect).
    /// </summary>
    internal static string? SwitchNameOf(string argument)
    {
        if (argument.Length < 2 || argument[0] != '-')
            return null;
        if (argument[1] == '-')
        {
            int equals = argument.IndexOf('=');
            return equals > 2 ? argument[..equals] : argument;
        }
        return argument;
    }
}
