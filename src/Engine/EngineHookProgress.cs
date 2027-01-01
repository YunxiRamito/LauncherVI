namespace LauncherVI.Engine;

// One compiler or game process owns this stream. Both output pipes are serialized by the caller.
internal sealed class EngineHookProgress(PrecompileText words = default)
{
    private double _percent;
    internal bool Cancelled { get; private set; }

    internal (double Percent, string Note)? Read(string text)
    {
        if (Cancelled) return null;
        if (LauncherPrecompileParsing.IsEngineHookCancelled(text))
        {
            Cancelled = true;
            return null;
        }
        // Diagnostics may include arbitrary ratios. Only stage receipts advance this stream.
        if (LauncherPrecompileParsing.ParseEngineHookProgress(text, words) is not { } stage || stage.Percent < _percent)
            return null;
        _percent = stage.Percent;
        return stage;
    }
}
