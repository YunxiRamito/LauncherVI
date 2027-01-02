using LauncherVI;

internal static class DarnerProgressChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string repo = "TrustNo1/Darner";
        const string first = "step 1 1 native.step.programs 0 0";
        const string measured = "step 1 1 native.step.programs 350 26422";
        const string build = "step 1 1 preload.step.build 500 1000 7000 99000";
        foreach (var (language, shader, pipeline) in new[]
        {
            ("zh-CN", "着色器", "管线"), ("zh-Hant", "著色器", "管線"),
            ("en", "shaders", "pipelines"), ("ja", "シェーダー", "パイプライン")
        })
        {
            var startup = new GameStartupProgress(95, TimeProvider.System, repo, language);
            check(startup.Read(first) is { Highlight: { } name, Measured: null } && name.Contains(shader),
                "Darner waits for a real denominator " + language);
            check(startup.Read(measured) is { Pipeline: false, Current: 350, Total: 26422, Measured: > 1.32 and < 1.33 },
                "Darner native shader conversion " + language);
            check(startup.Read("steps done") is { Measured: null } && startup.Read("steps done") is null,
                "the end of conversion is not the end of the launch");
            check(startup.Read(build) is { Pipeline: true, Current: 7000, Total: 99000, Measured: 50, Highlight: { } title }
                && title.Contains(pipeline) && title.Contains("7000") && title.Contains("99000"),
                "Darner uses work for progress and separately shows pipeline counts " + language);
            check(startup.Read("step 1 1 preload.step.build 1 4") is { Pipeline: true, Measured: 25 },
                "pipeline work without item counts");
        }
        var clean = new GameStartupProgress(95, TimeProvider.System, repo);
        foreach (string malformed in new[] { "step 0 1 native.step.programs 1 2", "step 1 1 other 1 2",
            "step 1 1 native.step.programs -1 2", "step 1 1 native.step.programs 9 8",
            "step 1 1 preload.step.build 1 10 20 10", "step 1 1 preload.step.build 0 0 garbage" })
            check(clean.Read(malformed) == null, "invalid Darner receipt " + malformed);
        check(clean.Read("steps done") == null && new GameStartupProgress(95, TimeProvider.System,
            "other/Darner").Read(measured) == null, "Darner receipts are scoped to their own launch and repository");
    }
}
