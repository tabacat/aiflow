using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Aiflow.Core;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>What a script gets for one call.</summary>
/// <param name="Input">The text on stdin.</param>
/// <param name="Environment">Its variables; a null value removes one.</param>
internal sealed record ScriptCall(string Input, IReadOnlyList<(string Name, string? Value)> Environment)
{
    /// <summary>The variables of the run that calls.</summary>
    public static IEnumerable<(string Name, string? Value)> Context(string? project, string? projectFolder, string? task, string? workFolder,
        string? plugin, string? agent) =>
    [
        ("TAKT_PROJECT", project), ("TAKT_PROJECT_FOLDER", projectFolder), ("TAKT_TASK", task), ("TAKT_WORK_FOLDER", workFolder),
        ("TAKT_PLUGIN", plugin), ("TAKT_AGENT", agent),
        ("AIFLOW_PROJECT", project), ("AIFLOW_PROJECT_FOLDER", projectFolder), ("AIFLOW_TASK", task), ("AIFLOW_WORK_FOLDER", workFolder),
        ("AIFLOW_PLUGIN", plugin), ("AIFLOW_AGENT", agent),
    ];
}

/// <summary>
/// Runs the scripts of the tools or of the checks of one plugin: the call on stdin, the context in the environment, no shell.
/// Exit code 0: stdout is the answer; another one: the end of stderr is the reason.
/// </summary>
/// <param name="package">The folder of the package.</param>
/// <param name="data">The data folder of the plugin, the working folder of a script.</param>
internal sealed class ToolScripts(string package, string data)
{
    /// <summary>How much of the end of an output explains a failure.</summary>
    private const int Reason = PluginChecks.MaxReason;

    /// <summary>What a call can set and does not always: a value of it must not come from the environment of aiflow.</summary>
    private static readonly string[] OfCalls =
        ["TAKT_TOOL", "TAKT_CHECK", "TAKT_PHASE", "TAKT_RESULT_FILE", "TAKT_PLUGIN_DATA", "AIFLOW_TOOL", "AIFLOW_CHECK", "AIFLOW_PHASE", "AIFLOW_RESULT_FILE", "AIFLOW_PLUGIN_DATA", "PWD", "OLDPWD"]; // the last two are those of the shell that started Takt

    /// <summary>How long a script that ended may keep its output open: a process that it left behind can hold it.</summary>
    private static readonly TimeSpan OutputGrace = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<Process, bool> _running = new();

    /// <exception cref="OperationCanceledException">The time is over; the script and all that it started are killed.</exception>
    public async Task<CallAnswer> RunAsync(IReadOnlyList<string> command, ScriptCall call, CancellationToken time)
    {
        List<string> parts = [.. command.Select(p => PackagePaths.Resolve(p, package))];
        if (ProcessRunner.Which(parts[0]) is not { } program)
        {
            return new CallAnswer(CallEnd.Broken,
                L($"программа {parts[0]} не найдена или не исполняемая", $"the program {parts[0]} is not found or cannot be run"));
        }

        Process process;
        try
        {
            process = Process.Start(Info(program, parts.Skip(1), call)) ?? throw new Win32Exception(program);
        }
        catch (Win32Exception e)
        {
            return new CallAnswer(CallEnd.Broken, L($"программа {parts[0]} не запустилась: {e.Message}", $"the program {parts[0]} did not start: {e.Message}"));
        }

        using (process)
        {
            _running[process] = true;
            try
            {
                // threads of their own: the pipes of a process hold a thread each, and those of the pool answer the pings
                var stdout = new Output(process.StandardOutput);
                var stderr = new Output(process.StandardError);
                new Thread(() => WriteInput(process.StandardInput, call.Input)) { IsBackground = true, Name = "aiflow-tool-stdin" }.Start();
                await process.WaitForExitAsync(time).ConfigureAwait(false);
                await Task.WhenAny(Task.WhenAll(stdout.Ended, stderr.Ended), Task.Delay(OutputGrace, time)).ConfigureAwait(false);
                if (process.ExitCode == 0)
                {
                    return new CallAnswer(CallEnd.Passed, stdout.Start());
                }

                var reason = stderr.End() is { Length: > 0 } error ? error : stdout.End();
                return new CallAnswer(CallEnd.Refused, reason.Length > 0 ? reason : L($"код выхода {process.ExitCode}", $"exit code {process.ExitCode}"));
            }
            catch (OperationCanceledException)
            {
                ProcessRunner.KillTree(process);
                throw;
            }
            finally
            {
                _running.TryRemove(process, out _);
            }
        }
    }

    /// <summary>Kills every script that runs, on the calling thread: the last step before the process of the plugin ends.</summary>
    public void Kill()
    {
        foreach (var process in _running.Keys)
        {
            ProcessRunner.KillTree(process);
        }
    }

    private static void WriteInput(StreamWriter stdin, string input)
    {
        try
        {
            stdin.Write(input);
            stdin.Close();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // the script ended without reading its input
        }
    }

    private ProcessStartInfo Info(string program, IEnumerable<string> arguments, ScriptCall call)
    {
        var info = new ProcessStartInfo(program, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = data,
        };
        foreach (var (name, value) in OfCalls.Select(n => (n, (string?)null)).Concat(call.Environment)
            .Append(("TAKT_PLUGIN_DATA", data))
            .Append(("AIFLOW_PLUGIN_DATA", data)))
        {
            if (value is null)
            {
                info.Environment.Remove(name);
            }
            else
            {
                info.Environment[name] = value;
            }
        }

        return info;
    }

    /// <summary>One output of a script: its start for the answer, its end for a failure. The rest is read and dropped.</summary>
    private sealed class Output
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _start = new();
        private readonly StringBuilder _end = new();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Output(StreamReader reader) => new Thread(() => Read(reader)) { IsBackground = true, Name = "aiflow-tool-output" }.Start();

        public Task Ended => _ended.Task;

        public string Start()
        {
            lock (_gate)
            {
                return _start.ToString();
            }
        }

        public string End()
        {
            lock (_gate)
            {
                return _end.ToString(Math.Max(0, _end.Length - Reason), Math.Min(Reason, _end.Length)).Trim();
            }
        }

        private void Read(StreamReader reader)
        {
            var buffer = new char[4096];
            try
            {
                while (reader.Read(buffer) is var n and > 0)
                {
                    lock (_gate)
                    {
                        // one more than an answer may have: so it is seen that there was more
                        _start.Append(buffer, 0, Math.Clamp(AgentTools.MaxAnswer + 1 - _start.Length, 0, n));
                        _end.Append(buffer, 0, n);
                        if (_end.Length > 4 * Reason)
                        {
                            _end.Remove(0, _end.Length - Reason);
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // a broken pipe is the end of the output
            }

            _ended.TrySetResult();
        }
    }
}
