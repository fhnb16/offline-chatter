using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using OfflineChatter.Core.Diagnostics;

namespace OfflineChatter.Core.Engine;

/// <summary>
/// Windows Job Object с JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: дочерний процесс (и его потомки: npx → node)
/// умирает, когда закрывается дескриптор Job, в том числе при падении самой программы. Дополнительно — PID-файл:
/// на Win7 процесс программы может уже сидеть в чужом Job (PCA, лаунчер), а вложенные Job там не поддерживаются,
/// тогда «сироту» добивает <see cref="KillLeftover"/> при следующем запуске. Если Job недоступен, <see cref="Attach"/>
/// возвращает false, и вызывающий код действует по запасному плану (taskkill /T, PID-файл).
/// </summary>
public sealed class ProcessJob : IDisposable
{
    public const string DefaultPidFileName = "server.pid";

    private readonly string? _pidFile;
    private readonly string _source;
    private IntPtr _handle;

    /// <param name="pidFile">Путь к PID-файлу или null, если он не нужен (MCP-серверы).</param>
    /// <param name="logSource">Источник записей журнала («Engine», «ImageEngine», «MCP»).</param>
    public ProcessJob(string? pidFile = null, string logSource = "Engine")
    {
        _pidFile = pidFile;
        _source = logSource;
    }

    /// <summary>Процесс помещён в Job: закрытие дескриптора гарантированно завершит его и потомков.</summary>
    public bool IsAssigned => Volatile.Read(ref _handle) != IntPtr.Zero;

    /// <summary>Создать Job и поместить в него процесс. false — Job недоступен (старая ОС, вложенный Job на Win7).</summary>
    public bool Attach(Process p)
    {
        try
        {
            var job = Native.CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return false;
            var info = new Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            var size = Marshal.SizeOf(info);
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!Native.SetInformationJobObject(job, 9, ptr, (uint)size)) // JobObjectExtendedLimitInformation
                {
                    Log.Warn(_source, "SetInformationJobObject failed: " + Marshal.GetLastWin32Error());
                    Native.CloseHandle(job);
                    return false;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            if (!Native.AssignProcessToJobObject(job, p.Handle))
            {
                // Win7: процесс программы уже в чужом Job — вложенные Job не поддерживаются.
                // Остаются PID-файл и очистка «сирот» при следующем запуске.
                Log.Warn(_source, "AssignProcessToJobObject failed (nested jobs unsupported?): " + Marshal.GetLastWin32Error());
                Native.CloseHandle(job);
                return false;
            }
            Volatile.Write(ref _handle, job);
            return true;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Warn(_source, "Job objects unavailable", ex);
            return false;
        }
    }

    public void WritePidFile(Process p, string exePath)
    {
        if (_pidFile == null) return;
        try
        {
            File.WriteAllText(_pidFile, p.Id.ToString(CultureInfo.InvariantCulture) + "\n" + exePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(_source, "Cannot write pid file", ex);
        }
    }

    public void DeletePidFile()
    {
        if (_pidFile == null) return;
        try { File.Delete(_pidFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Убить процесс, оставшийся от прошлого запуска (оболочка упала, Job не сработал), и удалить PID-файл.</summary>
    public static void KillLeftover(string pidFile, string logSource)
    {
        if (!File.Exists(pidFile)) return;
        try
        {
            var lines = File.ReadAllLines(pidFile);
            if (lines.Length >= 2 && int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    var exe = p.MainModule?.FileName;
                    if (exe != null && string.Equals(Path.GetFullPath(exe), Path.GetFullPath(lines[1]), StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill();
                        Log.Warn(logSource, "Killed orphaned server process", null, new { pid });
                    }
                }
                catch (ArgumentException) { /* процесса уже нет */ }
                catch (System.ComponentModel.Win32Exception) { }
            }
            File.Delete(pidFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Warn(logSource, "Orphan cleanup failed", ex);
        }
    }

    /// <summary>Закрыть Job: Windows завершает все его процессы. Повторный вызов безопасен.</summary>
    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) Native.CloseHandle(h);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObject(IntPtr attrs, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr h);
    }
}
