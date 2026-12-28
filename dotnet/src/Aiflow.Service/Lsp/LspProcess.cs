using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Aiflow.Service.Lsp;

/// <summary>
/// Manages a child language server process, draining stderr and attaching the process to a Win32 Job Object
/// (<c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>) on Windows so the OS reaps the entire process tree even on hard kill.
/// </summary>
public sealed class LspProcess : IDisposable
{
    private const int MaxStderrLines = 30;
    private readonly Process _process;
    private readonly Queue<string> _stderr = new();
    private readonly Lock _stderrLock = new();
    private nint _jobHandle;
    private int _disposed;

    private LspProcess(Process process, nint jobHandle)
    {
        _process = process;
        _jobHandle = jobHandle;
        _ = Task.Run(DrainStderrAsync);
    }

    public Stream Stdin => _process.StandardInput.BaseStream;

    public Stream Stdout => _process.StandardOutput.BaseStream;

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    public int Pid => _process.Id;

    public string RecentStderr
    {
        get
        {
            lock (_stderrLock)
            {
                return string.Join('\n', _stderr);
            }
        }
    }

    /// <summary>Starts the language server process in <paramref name="workingDirectory"/>.</summary>
    public static LspProcess Start(IReadOnlyList<string> command, string workingDirectory)
    {
        if (command.Count == 0)
        {
            throw new ArgumentException("Command must not be empty.", nameof(command));
        }

        var exe = command[0];
        var args = command.Skip(1).ToList();

        // On Windows, .cmd/.bat/.ps1 shims that were not resolved to node + script must run via cmd.exe / powershell.
        if (OperatingSystem.IsWindows())
        {
            var ext = Path.GetExtension(exe).ToLowerInvariant();
            if (ext is ".cmd" or ".bat")
            {
                args.Insert(0, exe);
                args.Insert(0, "/c");
                exe = "cmd.exe";
            }
            else if (ext == ".ps1")
            {
                args.Insert(0, exe);
                args.Insert(0, "-File");
                args.Insert(0, "-NoProfile");
                exe = "powershell.exe";
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start LSP process: {exe}");
        var job = OperatingSystem.IsWindows() ? AttachWin32Job(process) : 0;
        return new LspProcess(process, job);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        if (_jobHandle != 0)
        {
            _ = CloseHandle(_jobHandle);
            _jobHandle = 0;
        }

        try
        {
            _process.Dispose();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private async Task DrainStderrAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (_stderrLock)
                {
                    if (_stderr.Count >= MaxStderrLines)
                    {
                        _stderr.Dequeue();
                    }

                    _stderr.Enqueue(line);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private static nint AttachWin32Job(Process process)
    {
        var job = CreateJobObjectW(0, null);
        if (job == 0)
        {
            return 0;
        }

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };

        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ptr, (uint)size)
                || !AssignProcessToJobObject(job, process.Handle))
            {
                _ = CloseHandle(job);
                return 0;
            }

            return job;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _ = CloseHandle(job);
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint hJob, int infoType, nint lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
