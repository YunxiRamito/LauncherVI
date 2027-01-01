namespace LauncherVI;

// The callback follows renewals of one login only. No token is stored in the page or launch request.
internal sealed class MultiplayerLogin(Func<string?> bearer)
{
    internal string? Bearer() => bearer();
    internal bool Current => !string.IsNullOrWhiteSpace(Bearer());
}
