namespace LauncherVI;

internal sealed record LaunchPreflightFailure(string Operation, string Message, string? Hint,
    string? CacheError = null)
{
    internal static LaunchPreflightFailure Cache(string directory, string operation, bool creating,
        string error, Func<string, string> text, string context)
    {
        string step = text(creating ? "launchCacheStepCreate" : "launchCacheStepWrite");
        string detail = string.Format(text("launchCacheFailedFormat"), directory, step, error)
            + "\n" + text("launchCacheHint");
        if (context.Length > 0) detail += "\n" + context;
        return new(operation, detail, null, error);
    }
}
