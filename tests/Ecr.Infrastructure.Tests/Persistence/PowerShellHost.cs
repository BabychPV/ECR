using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// One PowerShell process for a whole test class. Starting a process for every script was most of the time of the class; the script itself
/// needs milliseconds. Each script runs in a scope of its own and loads its libraries itself, as with <c>-File</c>.
/// </summary>
/// <remarks>
/// The answer to a script is one line with a mark that only this process knows, so that nothing a script prints can be taken for it.
/// A script that throws gives its error text, a process that ends or keeps silent gives an exception with everything it printed.
/// </remarks>
public sealed class PowerShellHost : IDisposable
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly string _mark = Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<string> _errors = new();
    private Process? _process;

    /// <summary>Runs a script file; <c>null</c> when it went through, otherwise the text of its error.</summary>
    public async Task<string?> RunAsync(string script)
    {
        await _one.WaitAsync();
        try
        {
            var process = Current();
            await process.StandardInput.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(script)));
            await process.StandardInput.FlushAsync();

            var printed = new StringBuilder();
            using var timeout = new CancellationTokenSource(AnswerTimeout);
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (!line.StartsWith(_mark, StringComparison.Ordinal))
                {
                    printed.AppendLine(line);
                    continue;
                }

                var error = line[_mark.Length..];
                return error.Length == 0 ? null : Encoding.UTF8.GetString(Convert.FromBase64String(error)) + Environment.NewLine + printed;
            }

            throw new InvalidOperationException($"PowerShell ended while it ran {script}: {printed}{string.Join(Environment.NewLine, _errors)}");
        }
        catch (OperationCanceledException)
        {
            Stop();
            throw new TimeoutException($"PowerShell did not answer within {AnswerTimeout} for {script}: {string.Join(Environment.NewLine, _errors)}");
        }
        finally
        {
            _one.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Stop();
        _one.Dispose();
    }

    private Process Current()
    {
        if (_process is { HasExited: false })
        {
            return _process;
        }

        Stop();
        return _process = Start();
    }

    private void Stop()
    {
        if (_process is null)
        {
            return;
        }

        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }

        _process.Dispose();
        _process = null;
    }

    private Process Start()
    {
        // The loop ends when the input is closed, so the process does not outlive a test run that was stopped.
        var loop = $$"""
            while ($null -ne ($line = [Console]::In.ReadLine())) {
                $answer = ''
                try { & ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($line))) }
                catch { $answer = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($_ | Out-String))) }
                [Console]::Out.WriteLine('{{_mark}}' + $answer)
            }
            """;
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(loop)) })
        {
            start.ArgumentList.Add(argument);
        }

        var process = Process.Start(start) ?? throw new InvalidOperationException("PowerShell did not start.");
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                _errors.Enqueue(e.Data);
            }
        };
        process.BeginErrorReadLine();
        return process;
    }
}
