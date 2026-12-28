using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OfflineChatter.Core.Engine;

internal static class ModularPackage
{
    // Use the archive's own Python 3.12+ tar reader and Strata signature verifier. No shell, pip or external tar.
    private const string Unpack = @"
import sys, tarfile, pathlib
source, dest = sys.argv[1:]
dest = pathlib.Path(dest)
total = 0
with tarfile.open(source, 'r|gz') as archive:
    for m in archive:
        total += m.size
        if not (m.isfile() or m.isdir()) or ':' in m.name or '..' in pathlib.Path(m.name).parts or pathlib.Path(m.name).anchor or total > 12*1024**3:
            raise ValueError(m.name)
        archive.extract(m, dest, filter='data')
from strata_control import engine_component as ec
component = ec.read_manifest_any(dest)
if ec.verify_signature(component) != 'verified':
    raise ValueError('Strata component signature')
ec.verify(component, full=True)
";

    internal static async Task ExtractAsync(EngineVariant variant, string target, string main, string controller, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            if (variant.Family == EngineFamily.Tundra)
            {
                EngineInstaller.ExtractFlattened(main, target, ct: ct);
                EngineInstaller.ExtractFlattened(controller, target, "python/", ct);
                if (!File.Exists(Path.Combine(target, "tundra.exe"))) throw new InvalidDataException("tundra.exe");
            }
            else EngineInstaller.ExtractFlattened(controller, target, ct: ct);
        }, ct).ConfigureAwait(false);
        if (variant.Family != EngineFamily.Strata) return;
        var dest = Path.Combine(target, "components", variant.ComponentFolder!);
        var psi = new ProcessStartInfo(Path.Combine(target, "python", "python.exe"), ServerLaunchOptions.JoinCommandLine(
            new[] { "-EsB", "-X", "utf8", "-c", Unpack, main, dest }))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = target,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (var name in new[] { "STRATA_UPDATE_TRUSTED_KEYS", "STRATA_ALLOW_UNPINNED" })
            psi.EnvironmentVariables.Remove(name);
        try
        {
            using var process = Process.Start(psi)!;
            using var kill = ct.Register(() => { try { process.Kill(); } catch (InvalidOperationException) { } });
            var error = process.StandardError.ReadToEndAsync();
            if (!await Task.Run(() => process.WaitForExit(600000)).ConfigureAwait(false))
            {
                process.Kill();
                throw new IOException("Strata · timeout");
            }
            var detail = await error.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new InvalidDataException(detail.Trim());
        }
        catch (System.ComponentModel.Win32Exception ex) { throw new IOException(ex.Message, ex); }
    }
}
