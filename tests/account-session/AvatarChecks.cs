using LauncherVI;

internal static class AvatarChecks
{
    internal static async Task RunAsync()
    {
        static void Check(bool ok) { if (!ok) throw new Exception("avatar regression"); }
        const string prefix = "data:image/png;base64,";
        var header = Convert.FromHexString("89504E470D0A1A0A0000000D494844520000008000000080");
        Check(AccountAvatar.Read(prefix + Convert.ToBase64String(header))?.SequenceEqual(header) == true);
        header[23] = 127;
        Check(AccountAvatar.Read(prefix + Convert.ToBase64String(header)) is null);
        Check(AccountAvatar.Read(prefix + new string('A', 98305)) is null && AccountAvatar.Read("invalid") is null);

        var avatar = new AccountAvatar();
        AccountAvatar.Request? pending = new(header, (20, 40));
        int attempts = 0;
        try
        {
            await avatar.RefreshAsync<int>(() => pending, _ => { attempts++; throw new IOException(); }, (_, _) => Check(false));
            Check(false);
        }
        catch (IOException) { Check(attempts == 1); }
        foreach (var mode in new[] { "dpi", "account", "close", "obsolete-error" })
        {
            pending = new(header, (20, 40));
            var first = new TaskCompletionSource<int>();
            int applied = 0;
            attempts = 0;
            Task Run() => avatar.RefreshAsync(() => pending,
                _ => ++attempts == 1 ? first.Task : Task.FromResult(2),
                (request, result) => { Check(result == 2 && request == pending); applied++; pending = null; });
            var active = Run();
            await Run();
            Check(attempts == 1);
            pending = mode switch
            {
                "close" => null,
                "dpi" => new(header, (30, 60)),
                _ => new(header.ToArray(), (20, 40))
            };
            if (mode == "obsolete-error") first.SetException(new IOException());
            else first.SetResult(1);
            await active;
            Check(applied == (mode == "close" ? 0 : 1));
        }
        Console.WriteLine("PASS avatar header, retry, coalescing, DPI, account change and shutdown");
    }
}
