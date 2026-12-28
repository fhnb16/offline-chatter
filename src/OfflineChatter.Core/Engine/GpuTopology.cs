using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OfflineChatter.Core.Engine;

public static class GpuTopology
{
    internal static string? Describe(string inventory, string matrix)
    {
        static string[] Lines(string s) => Regex.Replace(s, @"\x1B\[[0-9;]*m", "")
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        foreach (var row in Lines(inventory))
        {
            var fields = row.Split(',').Select(f => f.Trim()).ToArray();
            if (fields.Length == 3 && int.TryParse(fields[0], out var index))
                lines.Add($"GPU {index} · {fields[1]} · {fields[2]}");
        }
        if (lines.Count == 0) return null;
        var count = lines.Count;
        foreach (var line in Lines(matrix))
        {
            var cells = Regex.Split(line.Trim(), @"\s+");
            if (!Regex.IsMatch(cells[0], @"^GPU\d+$") || cells.Length <= count
                || !int.TryParse(cells[0].Substring(3), out var i) || i >= count || cells[1+i] != "X") continue;
            for (var j = i + 1; j < count; j++)
            {
                var link = cells[1+j];
                if (Regex.IsMatch(link, @"^NV\d+$")) lines.Add($"GPU {i} ↔ {j} · NVLink ({link})");
                else if (link is "PIX" or "PXB" or "PHB" or "NODE" or "SYS") lines.Add($"GPU {i} ↔ {j} · PCIe ({link})");
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    public static async Task<string?> ReadAsync(CancellationToken ct)
    {
        var path = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        async Task<string> Query(string arguments)
        {
            ct.ThrowIfCancellationRequested();
            using var proc = Process.Start(new ProcessStartInfo(path, arguments)
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            void Stop() { try { proc.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } }
            using var cancel = ct.Register(Stop);
            var output = proc.StandardOutput.ReadToEndAsync();
            var error = proc.StandardError.ReadToEndAsync();
            if (!await Task.Run(() => proc.WaitForExit(5000)).ConfigureAwait(false)) { Stop(); return ""; }
            await error.ConfigureAwait(false);
            return proc.ExitCode == 0 ? await output.ConfigureAwait(false) : "";
        }
        try
        {
            var gpus = await Query("--query-gpu=index,name,memory.total --format=csv,noheader").ConfigureAwait(false);
            return Describe(gpus, gpus.Trim().Contains("\n") ? await Query("topo -m").ConfigureAwait(false) : "");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }
}
