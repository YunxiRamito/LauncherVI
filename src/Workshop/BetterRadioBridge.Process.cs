using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LauncherVI;

internal sealed partial class BetterRadioBridge
{
    private sealed record Output(int Code, string Json);

    private static async Task<Output?> LaunchAsync(string[] args, IProgress<Step>? progress, CancellationToken token)
    {
        var start = new ProcessStartInfo(ToolPath)
        {
            WorkingDirectory = Path.GetDirectoryName(ToolPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        CheckFilePath(ToolPath);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        string? reply = null;
        Step? last = null;
        var exit = WaitForToolAsync(process, token);
        var output = DrainLinesAsync(process.StandardOutput.BaseStream, 1, line =>
        {
            reply = line;
            return line.Length != 0;
        });
        var errors = DrainLinesAsync(process.StandardError.BaseStream, 4096, line =>
            CheckJson(line, item =>
            {
                string stage = Text(item, "stage");
                int percent = item.GetProperty("percent").GetInt32();
                if (percent is < 0 or > 100 || stage.Length is 0 or > 64 ||
                    stage.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) return false;
                var step = new Step(stage, percent);
                if (last != step && !token.IsCancellationRequested) progress?.Report(step);
                last = step;
                return true;
            }));

        await Task.WhenAll(output, errors, exit);
        if (token.IsCancellationRequested || !output.Result || !errors.Result || reply == null) return null;
        return new Output(process.ExitCode, reply);
    }

    private static async Task WaitForToolAsync(Process process, CancellationToken token)
    {
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            try
            {
                var input = process.StandardInput.BaseStream;
                await input.WriteAsync("cancel\n"u8.ToArray());
                await input.FlushAsync();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                // The tool may already have closed stdin during its short commit phase.
            }
            finally { await process.WaitForExitAsync(); }
        }
    }

    // No cancellation token here. Continue draining malformed or excessive output without
    // storing or dispatching any more lines, so that a child in rollback can still finish.
    private static async Task<bool> DrainLinesAsync(Stream pipe, int maxLines, Func<string, bool> consume)
    {
        byte[] buffer = new byte[8192];
        byte[] line = new byte[LineLimit];
        int used = 0, remaining = 1024 * 1024;
        bool valid = true;

        bool FinishLine()
        {
            if (--maxLines < 0) return false;
            int size = used > 0 && line[used - 1] == '\r' ? used - 1 : used;
            used = 0;
            try { return consume(Utf8.GetString(line, 0, size)); }
            catch (DecoderFallbackException) { return false; }
        }

        while (true)
        {
            int read = await pipe.ReadAsync(buffer.AsMemory());
            if (read == 0) return valid && (used == 0 || FinishLine());
            if (!valid) continue;
            remaining -= read;
            if (remaining < 0) valid = false;
            for (int i = 0; valid && i < read; i++)
            {
                if (buffer[i] == '\n') valid = FinishLine();
                else if (used < line.Length) line[used++] = buffer[i];
                else valid = false;
            }
        }
    }
}
