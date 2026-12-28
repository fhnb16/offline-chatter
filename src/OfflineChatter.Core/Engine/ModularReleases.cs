using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Net;

namespace OfflineChatter.Core.Engine;

/// <summary>Strata publishes the controller and independently versioned model-specific kernels.</summary>
public static class ModularReleases
{
    public const string Strata = "Niko1221/Strata";
    public const string Tundra = "alesha-pro/Tundra";
    private const string Platform = "windows-x86_64";
    private static readonly Regex Tag = new(@"\Av\d+\.\d+\.\d+(?:\.\d+)?\z");
    private static readonly Regex TundraName = new(@"\Atundra-[\d.]+-windows-x86_64-cuda(\d+(?:\.\d+)?)\.zip\z");
    private static readonly Regex ControllerName = new(@"\Astrata-control-[\d.]+-windows-x86_64\.zip\z");
    private static readonly Regex Digest = new(@"\A[0-9a-fA-F]{64}\z");

    // Same pinned Windows dependencies as Tundra 0.1.0. Only extract python/ from this archive.
    private static readonly ReleaseAsset Python = new("strata-control-0.1.96-windows-x86_64.zip", 64210729,
        "https://github.com/Niko1221/Strata/releases/download/v0.2.44/strata-control-0.1.96-windows-x86_64.zip",
        "cd2e3e106de2966cc3253ea78a8e2ef0875873ea7d688e53c040b566c0d47a21");

    public static EngineFamily FamilyFor(string? repo) =>
        string.Equals(repo, Strata, StringComparison.OrdinalIgnoreCase) ? EngineFamily.Strata :
        string.Equals(repo, Tundra, StringComparison.OrdinalIgnoreCase) ? EngineFamily.Tundra : EngineFamily.Llama;

    public static string ShapeTitle(string shape) => shape switch
    {
        "qwen" => "Qwen 3.6 / Flash-Next", "q4_lite" => "Qwen4-35B-A3B", "dsv41" => "DeepSeek V4.1",
        "glimmer" => "Muse-Glimmer", "nemochonk" => "NemoChonk", "inkling2" => "Inkling 2",
        "ling32" => "Ling 3.2", "hy4" => "Hy4 Flash", _ => shape,
    };

    private static string Prefix(EngineRelease r) => $"https://github.com/{(r.Family == EngineFamily.Tundra ? Tundra : Strata)}/releases/download/{r.Tag}/";
    private static bool Valid(EngineRelease r, ReleaseAsset a) => a.Size > 0 && Digest.IsMatch(a.Sha256 ?? "") && a.DownloadUrl == Prefix(r) + a.Name;

    internal static bool HasWindowsBuild(EngineRelease r) => Tag.IsMatch(r.Tag) && (r.Family == EngineFamily.Tundra
        ? r.Assets.Any(a => TundraName.IsMatch(a.Name) && Valid(r, a))
        : r.Assets.Any(a => ControllerName.IsMatch(a.Name) && Valid(r, a)) && r.Assets.Any(a => a.Name == "strata-feed.json" && Valid(r, a)));

    internal static async Task<EngineRelease> ResolveAsync(HttpService http, EngineRelease release, CancellationToken ct)
    {
        if (release.Family == EngineFamily.Llama || release.Packages != null) return release;
        if (!HasWindowsBuild(release)) throw new InvalidDataException(release.Tag);
        if (release.Family == EngineFamily.Tundra) return WithPackages(release, null);
        var feed = release.Assets.First(a => a.Name == "strata-feed.json" && Valid(release, a));
        if (feed.Size > 4 * 1024 * 1024) throw new InvalidDataException(feed.Name);
        using var response = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, feed.DownloadUrl),
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        var bytes = new byte[feed.Size];
        for (int offset = 0; offset < bytes.Length;)
        {
            var n = await stream.ReadAsync(bytes, offset, bytes.Length - offset, ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException(feed.Name);
            offset += n;
        }
        using var sha = SHA256.Create();
        if (!string.Equals(BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", ""), feed.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SHA-256 · " + feed.Name);
        return WithPackages(release, JObject.Parse(Encoding.UTF8.GetString(bytes)));
    }

    internal static EngineRelease WithPackages(EngineRelease release, JObject? feed)
    {
        if (!HasWindowsBuild(release)) throw new InvalidDataException(release.Tag);
        if (release.Family == EngineFamily.Tundra)
        {
            var variants = release.Assets.Where(a => Valid(release, a) && TundraName.IsMatch(a.Name))
                .Select(a => new EngineVariant(EngineBackend.Cuda, CpuArch.X64, TundraName.Match(a.Name).Groups[1].Value, a, null)
                    { Family = EngineFamily.Tundra, Controller = Python }).ToList();
            return release with { Packages = variants };
        }

        var controller = release.Assets.First(a => Valid(release, a) && ControllerName.IsMatch(a.Name));
        var all = new List<(Version version, EngineVariant variant)>();
        foreach (var group in new[] { "engine", "shape_engines" })
        {
            if (feed?[group]?["packages"] is not JArray packages) continue;
            foreach (var entry in packages.OfType<JObject>())
            {
                if ((string?)entry["platform"] != Platform || (string?)entry["format"] != "tar.gz") continue;
                var shape = group == "engine" ? "qwen" : (string?)entry["shape"] ?? "";
                var backend = (string?)entry["backend"] ?? "";
                var variant = (string?)entry["variant"] ?? "";
                var version = (string?)entry["version"] ?? "";
                var url = (string?)entry["url"] ?? "";
                var digest = (string?)entry["sha256"] ?? "";
                var size = (long?)entry["size"] ?? 0;
                if (!url.Contains("/")) url = Prefix(release) + url;
                if (!Regex.IsMatch(url, @"\Ahttps://github\.com/Niko1221/Strata/releases/download/v[\d.]+/strata-[a-z0-9.-]+-windows-x86_64-[a-z0-9.-]+\.tar\.gz\z")
                    || !Regex.IsMatch(shape, @"\A[a-z][a-z0-9_]{0,30}\z") || !Regex.IsMatch(variant, @"\A[a-z0-9_-]*\z")
                    || !Tag.IsMatch("v" + version) || !Version.TryParse(version, out var ver) || size <= 0 || !Digest.IsMatch(digest)) continue;
                var kind = backend switch { "cuda" => EngineBackend.Cuda, "hip" => EngineBackend.Rocm, "sycl" => EngineBackend.Sycl, _ => EngineBackend.Custom };
                if (kind == EngineBackend.Custom) continue;
                string? label = variant == "" ? null : variant.StartsWith("cuda", StringComparison.Ordinal) ? variant.Substring(4) : variant;
                var asset = new ReleaseAsset(url.Substring(url.LastIndexOf('/') + 1), size, url, digest);
                var dir = $"{version}-{Platform}-{backend}" + (variant == "" ? "" : "-" + variant);
                all.Add((ver, new EngineVariant(kind, CpuArch.X64, label, asset, null)
                {
                    Family = EngineFamily.Strata, Shape = shape, Controller = controller,
                    ComponentFolder = Path.Combine(shape == "qwen" ? "engine" : Path.Combine("shapes", shape, "engine"), dir)
                }));
            }
        }
        return release with { Packages = all.GroupBy(p => p.variant.Key).Select(g => g.OrderByDescending(p => p.version).First().variant).ToList() };
    }
}
