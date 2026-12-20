using System;
using System.Threading;
using System.Threading.Tasks;

namespace LauncherVI;

internal sealed partial class BetterRadioBridge
{
    public sealed record Target(string Repo, string Version, string BuildId, string Directory, string FileName);
    public sealed record Preview(Target Build, string Action, string State, string PlannedState,
        string Service, long MusicBytes, long FontsBytes);
    public sealed record Approval(bool DownloadConsent = false, string? MusicZip = null, string? FontsZip = null);
    public sealed record Step(string Stage, int Percent);
    public sealed record Result(Target Build, string Action, string Status, string? State = null, string? Service = null)
    {
        public int? ExitCode { get; init; }
        public bool ViseReviewRequired { get; init; }
    }

    private readonly Func<Target?> _selected;
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private CancellationTokenSource? _running;
    private Task _drain = Task.CompletedTask;
    private long _generation;

    public BetterRadioBridge(Func<Target?> selected) =>
        _selected = selected ?? throw new ArgumentNullException(nameof(selected));

    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ApplyTimeout { get; init; } = TimeSpan.FromMinutes(20);
    public bool Busy => _running != null || !_drain.IsCompleted;
    public Task DrainAsync() => _drain;

    // The owner calls this for each selection change and when the view is dismissed.
    public void Invalidate()
    {
        ++_generation;
        _running?.Cancel();
    }

    public Task StatusAsync(Action<Result> display, CancellationToken cancel = default) =>
        RunAsync("status", null, display, cancel: cancel);

    public async Task RunAsync(string action, Func<Preview, CancellationToken, Task<Approval?>>? confirm,
        Action<Result> display, Action<Step>? progress = null, CancellationToken cancel = default)
    {
        if (_ownerThread != Environment.CurrentManagedThreadId || SynchronizationContext.Current == null)
            throw new InvalidOperationException("Run the bridge on the owning UI thread.");
        if (Busy) throw new InvalidOperationException("Wait for the active operation to drain.");
        if (SuccessStatus(action) == null) throw new ArgumentOutOfRangeException(nameof(action));
        if (action != "status") ArgumentNullException.ThrowIfNull(confirm);
        ArgumentNullException.ThrowIfNull(display);

        var build = _selected() ?? throw new InvalidOperationException("A single installed build is required.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _running = lifetime;
        var token = lifetime.Token;
        long view = ++_generation;
        bool Current() => view == _generation && build == _selected();
        var pending = new Result(build, action, "recheck");

        async Task<Output?> RequestAsync(string operation, Plan? plan = null, Approval? decision = null)
        {
            if (token.IsCancellationRequested || !Current()) return null;
            TimeSpan timeout = plan == null ? ProbeTimeout : ApplyTimeout;
            if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(timeout));

            bool open = true;
            var steps = new Progress<Step>(step =>
            {
                if (open && !token.IsCancellationRequested && Current()) progress?.Invoke(step);
            });
            var worker = Task.Run(() => ExecuteAsync(build, operation, action, plan, decision, steps, token));
            _drain = worker;
            try { return await worker.WaitAsync(timeout, token); }
            catch (TimeoutException)
            {
                lifetime.Cancel();
                return null;
            }
            finally { open = false; }
        }

        async Task<Result> RunSelectedAsync()
        {
            if (!ValidDirectory(build)) return pending with { Status = "needs_attention" };
            string operation = action == "status" ? "status" : "probe";
            var first = await RequestAsync(operation);
            if (first == null || token.IsCancellationRequested || !Current()) return pending;
            if (operation == "status" || first.Code != 0)
                return ParseResult(build, operation, action, first.Code, first.Json);

            var plan = CreatePlan(build, action, ReadReceipt(build, operation, action, first.Code, first.Json));
            if (plan == null) return pending;
            var decision = await confirm!(plan.Preview, token);
            if (token.IsCancellationRequested || !Current()) return pending;
            if (decision == null) return pending with { Status = "declined" };
            if (!ValidApproval(plan.Preview, decision)) return pending with { Status = "needs_attention" };

            var response = await RequestAsync(action, plan, decision);
            return response == null ? pending :
                ParseResult(build, action, action, response.Code, response.Json, plan.Preview);
        }

        try
        {
            Result result;
            try { result = await RunSelectedAsync(); }
            catch (ComponentFailure) { result = pending with { Status = "component_unavailable" }; }
            catch (OperationCanceledException) { result = pending; }
            if (Current()) display(token.IsCancellationRequested ? pending : result);
        }
        finally
        {
            ++_generation;
            _running = null;
        }
    }
}
