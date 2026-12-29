using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LauncherVI.Engine;

/// <summary>Local-only correlation data. Never serialize the process identity or the event.</summary>
internal readonly record struct LauncherNativeFault(int ProcessId, DateTime StartedUtc, DateTime ExitedUtc,
    int ExitCode, string Executable)
{
    private static readonly SemaphoreSlim Reader = new(1, 1);
    private const int MaxBytes = 64 * 1024;
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/win/2004/08/events/event";

    private bool Eligible => ProcessId > 0 && unchecked((uint)ExitCode) >= 0xC0000000 &&
        ExitCode != unchecked((int)0xC000013A) && StartedUtc.Kind == DateTimeKind.Utc &&
        ExitedUtc.Kind == DateTimeKind.Utc && StartedUtc <= ExitedUtc && !string.IsNullOrEmpty(Executable);

    // EvtQuery itself has no timeout. Never block the receipt queue on a slow
    // event log service or start additional workers while a call is still stuck.
    internal async Task<NativeFault?> FindAsync() => (await InspectAsync().ConfigureAwait(false)).Fault;

    // Receipt callers only need the optional module. A diagnostic must also tell
    // an empty query apart from an inaccessible, incomplete or busy event log.
    internal async Task<(string Status, NativeFault? Fault)> InspectAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Eligible || !OperatingSystem.IsWindows()) return ("not_checked", null);
        if (!Reader.Wait(0)) return ("unavailable", null);
        var identity = this;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(900));
        CancellationToken token = timeout.Token;
        var read = Task.Run<(string, NativeFault?)>(async () =>
        {
            try
            {
                var fault = await ReadRecentAsync(identity.Query, token).ConfigureAwait(false);
                return (fault is null ? "not_found" : "confirmed", fault);
            }
            catch (OperationCanceledException) { return ("timeout", null); }
            catch (Win32Exception ex)
            {
                return (ex.NativeErrorCode switch { 5 => "denied", 1460 => "timeout", _ => "failed" }, null);
            }
            catch (InvalidDataException) { return ("unavailable", null); }
            catch (Exception) { return ("failed", null); } // A query must never suppress an ordinary receipt.
            finally { Reader.Release(); }
        });
        try
        {
            var result = await read.WaitAsync(token).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return ("timeout", null); }
    }

    // Event 1000 can be published just after the process handle is signalled.
    // Reopen the query for each snapshot without widening the identity/time filter.
    internal static async Task<NativeFault?> ReadRecentAsync(Func<NativeFault?> query, CancellationToken token)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(attempt * 200, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (query() is { } fault) return fault;
        }
        return null;
    }

    private DateTime Earliest => ExitedUtc - StartedUtc > TimeSpan.FromSeconds(15)
        ? ExitedUtc.AddSeconds(-15) : StartedUtc;

    private NativeFault? Query()
    {
        const int channelReverse = 0x1 | 0x200; // EvtQueryChannelPath | EvtQueryReverseDirection
        string filter = FormattableString.Invariant(
            $"*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[@SystemTime >= '{Earliest:O}' and @SystemTime <= '{ExitedUtc.AddSeconds(3):O}']]]");
        nint query = EvtQuery(0, "Application", filter, channelReverse);
        if (query == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            byte[] xml = new byte[MaxBytes];
            bool incomplete = false;
            for (int i = 0; i < 12; i++)
            {
                if (!EvtNext(query, 1, out nint item, 30, 0, out _))
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error != 259 /* ERROR_NO_MORE_ITEMS */) throw new Win32Exception(error);
                    if (incomplete) break;
                    return null;
                }
                try
                {
                    if (!EvtRender(0, item, 1 /* EvtRenderEventXml */, MaxBytes, xml, out int used, out _)
                        || used is < 4 or > MaxBytes || used % 2 != 0)
                    { incomplete = true; continue; }
                    if (Match(Encoding.Unicode.GetString(xml, 0, used - 2)) is { } fault) return fault;
                }
                finally { EvtClose(item); }
            }
            throw new InvalidDataException("Incomplete event sample.");
        }
        finally { EvtClose(query); }
    }

    internal NativeFault? Match(string xml)
    {
        if (!Eligible || xml.Length > MaxBytes / 2) return null;
        XElement root;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = MaxBytes / 2 });
            root = XElement.Load(reader);
        }
        catch (XmlException) { return null; }
        var system = root.Element(Ns + "System");
        if (root.Name != Ns + "Event" || system is null ||
            (string?)system.Element(Ns + "Provider")?.Attribute("Name") != "Application Error" ||
            (string?)system.Element(Ns + "Channel") != "Application" ||
            (string?)system.Element(Ns + "EventID") != "1000" ||
            !DateTime.TryParseExact((string?)system.Element(Ns + "TimeCreated")?.Attribute("SystemTime"),
                "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ||
            time < Earliest || time > ExitedUtc.AddSeconds(3)) return null;

        var data = root.Element(Ns + "EventData");
        if (data is null) return null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in data.Elements(Ns + "Data"))
            if (entry.Attribute("Name") is not { } name || entry.HasElements ||
                !fields.TryAdd(name.Value, entry.Value)) return null;
        if (!fields.TryGetValue("ProcessId", out string? pid) ||
            !(pid.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? Hex(pid, out ulong parsed) && parsed == (uint)ProcessId
                : int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id == ProcessId)
            || !string.Equals(fields.GetValueOrDefault("AppName"), Executable, StringComparison.OrdinalIgnoreCase)
            || !Hex(fields.GetValueOrDefault("ExceptionCode"), out ulong code) || code != unchecked((uint)ExitCode)
            || !Hex(fields.GetValueOrDefault("FaultingOffset"), out ulong offset)) return null;
        if (fields.TryGetValue("ProcessCreationTime", out var creation) &&
            (!Hex(creation, out var start) || start != (ulong)StartedUtc.ToFileTimeUtc())) return null;
        return NativeFault.Create(fields.GetValueOrDefault("ModuleName"), offset);
    }

    private static bool Hex(string? raw, out ulong value)
    {
        value = 0;
        ReadOnlySpan<char> digits = raw.AsSpan();
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        return digits.Length is > 0 and <= 16 &&
            ulong.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint EvtQuery(nint session, string path, string query, int flags);
    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtNext(nint query, int count, out nint item, int timeout, int flags, out int returned);
    [DllImport("wevtapi.dll")]
    private static extern bool EvtRender(nint context, nint item, int flags, int size, [Out] byte[] buffer,
        out int used, out int count);
    [DllImport("wevtapi.dll")]
    private static extern bool EvtClose(nint handle);
}
