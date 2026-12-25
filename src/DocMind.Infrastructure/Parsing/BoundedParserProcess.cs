using System.ComponentModel;
using System.Diagnostics;

namespace DocMind.Infrastructure.Parsing;

internal static class BoundedParserProcess
{
    public static async Task RunAsync(ProcessStartInfo startInfo, string tool, TimeSpan timeout, CancellationToken ct)
    {
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        using var process = new Process { StartInfo = startInfo };
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"{tool} could not be started.");
        }
        catch (Win32Exception ex)
        {
            throw new ParserToolUnavailableException(tool, ex);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }
            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{tool} exceeded its {timeout.TotalSeconds:g}-second time limit.");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{tool} failed with exit code {process.ExitCode}.");
    }
}

internal sealed class ParserToolUnavailableException(string tool, Win32Exception inner)
    : InvalidOperationException($"{tool} is unavailable.", inner);
