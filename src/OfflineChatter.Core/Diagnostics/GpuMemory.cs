using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;

namespace OfflineChatter.Core.Diagnostics;

/// <summary>Объём и свободная видеопамять карты.</summary>
public sealed record GpuMemoryInfo(long Total, long Free)
{
    public long Used => Math.Max(0, Total - Free);
}

/// <summary>Процесс и сколько его данных лежит в видеопамяти.</summary>
public sealed record GpuProcessUsage(int Pid, string Name, long Bytes);

/// <summary>
/// Видеопамять «прямо сейчас»: свободный объём карты NVIDIA через NVML (есть и на Win7) и самые крупные её потребители
/// по счётчикам «GPU Process Memory» (Windows 10 1709+). Вызывать не из UI-потока: NVML и счётчики читаются десятки мс.
/// </summary>
public static class GpuMemory
{
    private static readonly object Gate = new();
    private static bool _loaded;
    private static bool _available;

    /// <summary>Первая карта NVIDIA; null — NVML нет (другой производитель, старый драйвер).</summary>
    public static GpuMemoryInfo? QueryNvidia()
    {
        lock (Gate)
        {
            try
            {
                if (!_loaded)
                {
                    _loaded = true;
                    // nvml.dll лежит в System32 (новые драйверы) или в NVSMI (старые, в т.ч. Win7)
                    _available = Native.LoadLibrary("nvml.dll") != IntPtr.Zero
                        || Native.LoadLibrary(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvml.dll")) != IntPtr.Zero;
                }
                if (!_available || Native.Init() != 0) return null;
                try
                {
                    if (Native.GetHandle(0, out var device) != 0 || Native.MemoryInfo(device, out var m) != 0 || m.Total == 0) return null;
                    return new GpuMemoryInfo((long)m.Total, (long)m.Free);
                }
                finally
                {
                    Native.Shutdown();
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _available = false;
                return null;
            }
        }
    }

    /// <summary>
    /// Процессы с наибольшим объёмом данных в видеопамяти (Local Usage — как в Диспетчере задач). Пусто, если счётчиков нет.
    /// </summary>
    public static IReadOnlyList<GpuProcessUsage> TopProcesses(int count, ICollection<int>? exclude = null, long minBytes = 64L << 20)
    {
        try
        {
            if (!PerformanceCounterCategory.Exists("GPU Process Memory")) return Array.Empty<GpuProcessUsage>();
            var data = new PerformanceCounterCategory("GPU Process Memory").ReadCategory();
            var byPid = new Dictionary<int, long>();
            foreach (InstanceData d in data["Local Usage"]?.Values ?? (System.Collections.ICollection)Array.Empty<InstanceData>())
            {
                if (ParsePid(d.InstanceName) is not { } pid) continue;
                byPid[pid] = (byPid.TryGetValue(pid, out var v) ? v : 0) + d.RawValue;
            }
            var self = Process.GetCurrentProcess().Id;
            return byPid.Where(kv => kv.Value >= minBytes && kv.Key != self && (exclude == null || !exclude.Contains(kv.Key)))
                .OrderByDescending(kv => kv.Value).Take(Math.Max(0, count))
                .Select(kv => new GpuProcessUsage(kv.Key, ProcessName(kv.Key), kv.Value))
                .ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException
                                       or ArgumentException or FormatException)
        {
            return Array.Empty<GpuProcessUsage>();
        }
    }

    /// <summary>Сколько данных процесса лежит в видеопамяти; null — счётчиков нет.</summary>
    public static long? ProcessBytes(int pid)
    {
        try
        {
            if (!PerformanceCounterCategory.Exists("GPU Process Memory")) return null;
            var data = new PerformanceCounterCategory("GPU Process Memory").ReadCategory();
            long total = 0;
            foreach (InstanceData d in data["Local Usage"]?.Values ?? (System.Collections.ICollection)Array.Empty<InstanceData>())
                if (ParsePid(d.InstanceName) == pid) total += d.RawValue;
            return total;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException
                                       or ArgumentException or FormatException)
        {
            return null;
        }
    }

    /// <summary>«pid_1234_luid_0x…_phys_0» → 1234.</summary>
    public static int? ParsePid(string instance)
    {
        if (!instance.StartsWith("pid_", StringComparison.Ordinal)) return null;
        var end = instance.IndexOf('_', 4);
        var s = end < 0 ? instance.Substring(4) : instance.Substring(4, end - 4);
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ? pid : null;
    }

    private static string ProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "pid " + pid.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Memory
        {
            public ulong Total, Free, Used;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadLibrary(string name);
        [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] public static extern int Init();
        [DllImport("nvml.dll", EntryPoint = "nvmlShutdown")] public static extern int Shutdown();
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] public static extern int GetHandle(uint index, out IntPtr device);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")] public static extern int MemoryInfo(IntPtr device, out Memory memory);
    }
}
