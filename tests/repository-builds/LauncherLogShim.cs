namespace LauncherVI.Engine;

/// <summary>
/// Console-check stand-in for the rolling file log (which lives beside the WinRT
/// storage paths). Keeping it here lets the repository/download logic build and run
/// without the desktop app.
/// </summary>
internal static class LauncherLog
{
    internal static void WriteGameOutput(string area, string line) => Write(area, line);
    internal static void Write(string area, string message)
    {
    }
}
