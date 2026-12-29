namespace NetPack.Tests;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>What a script printed. Uncaught errors are part of it, but without the
/// details that depend on where a file is.</summary>
internal static class NodeProcess
{
    private static readonly SemaphoreSlim Slots = new(Math.Max(2, Environment.ProcessorCount));

    /// <summary>
    /// Runs a script, returning null if there is no <c>node</c>. The tests that use this
    /// are skipped then, just like the others that execute something.
    /// </summary>
    public static async Task<string?> RunAsync(string script, params string[] args)
    {
        var info = new ProcessStartInfo
        {
            FileName = "node",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // By default this is the code page of the console on Windows.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };

        info.ArgumentList.Add("--no-warnings");
        info.ArgumentList.Add(script);

        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        await Slots.WaitAsync();

        try
        {
            using var process = Process.Start(info)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();

            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return $"{(await output).Trim()}\nTIMEOUT";
            }

            var text = (await output).Trim().ReplaceLineEndings("\n");
            return process.ExitCode == 0 ? text : $"{text}\nEXIT {GetError(await errors)}".Trim();
        }
        catch (Win32Exception)
        {
            return null;
        }
        finally
        {
            Slots.Release();
        }
    }

    private static string GetError(string errors)
    {
        var lines = errors.ReplaceLineEndings("\n").Split('\n');
        return lines.FirstOrDefault(m => char.IsUpper(m.FirstOrDefault()) && m.Contains("Error")) ?? errors;
    }
}
