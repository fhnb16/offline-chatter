using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using OfflineChatter.Core.Engine;

namespace OfflineChatter.Core.Models;

/// <summary>Upstream Windows examples. Re-evaluate the actual repository tree before offering a download.</summary>
public sealed record ModularModel(EngineFamily Engine, string Shape, string Repo, string Pattern)
{
    public string Title => Engine == EngineFamily.Tundra && Shape == "qwen" ? "Qwen 3.8 Flash-Next" : ModularReleases.ShapeTitle(Shape);
    public bool Matches(string? query) => (Repo + " " + Title).IndexOf(query?.Trim() ?? "", StringComparison.OrdinalIgnoreCase) >= 0;
}

public sealed record ModularBundle(HfRepoFiles Weights, HfFile[] Required, HfFile[] Optional)
{
    public IEnumerable<HfFile> Extras(HfQuantGroup group) => Optional.Where(f =>
        !f.Path.Contains("Inkling-2-Mini-GSQ-RCO-") || f.Path.Contains(Path.GetFileNameWithoutExtension(group.Primary.Path)));
}

public static class ModularCatalog
{
    private const EngineFamily T = EngineFamily.Tundra, S = EngineFamily.Strata;
    private const string DeepSeek = "ISTA-DASLab/DeepSeek-V4.1-Flash-1214-GSQ-RCO-GGUF";
    public static IReadOnlyList<ModularModel> Models { get; } = new ModularModel[]
    {
        new(T, "q4_lite", "alesha-pro/Qwen4-35B-A3B-GSQ-RCO-Uncensored-GGUF", "^Qwen4-.*-00001-of-00002"),
        new(T, "q4_lite", "alesha-pro/Qwen4-35B-A3B-Uncensored-GGUF", "^UD-[^/]+/Qwen4-"),
        new(T, "qwen", "alesha-pro/Qwen3.8-Flash-Next-abliterated-GSQ-RCO-Strata-GGUF", "/Qwen3.8-Flash-Next-"),
        new(T, "qwen", "alesha-pro/Qwen3.8-Flash-Next-abliterated-GSQ-RCO-Coder-Strata-GGUF", "/Qwen3.8-Flash-Next-"),
        new(T, "inkling2", "alesha-pro/Inkling-2-Mini-GSQ-RCO-Uncensored-GGUF", "^Inkling-2-Mini-GSQ-"),
        new(T, "glimmer", "alesha-pro/Muse-Glimmer-1.5-30B-Uncensored-Strata", "^gsq-rco-gguf/Muse-"),
        new(T, "hy4", "alesha-pro/Hy4.1-Flash-Uncensored", "^Maya-(XS|S|M|L)/Hy4"),
        new(T, "nemochonk", "alesha-pro/Mistral-5-Nano-95B-A7B-Uncensored-Strata", "^consolidated-"),
        new(T, "dsv41", DeepSeek, "^DeepSeek-.*-GSQ-RCO-"),
        new(S, "qwen", "unsloth/Qwen3.6-35B-A3B-MTP-GGUF", @"^Qwen3\.6-35B-A3B-(UD-Q[46]_K_XL|Q8_0)\.gguf$"),
        new(S, "qwen", "ornith-ai/Ornith-1.5-35B-A3B-GGUF", @"^Ornith-.*-(Q[456]_K(_M)?|Q8_0)\.gguf$"),
        new(S, "qwen", "ISTA-DASLab/Qwen3.8-Flash-Next-GSQ-RCO-GGUF", "/Qwen3.8-Flash-Next-"),
        new(S, "qwen", "ukisai/Swift-1.5-Qwen3.8-Flash-Next-GSQ-RCO-GGUF", "^Swift-Qwen.*(IQ2_XS|IQ3_S|IQ3_XXS|Q2_0)-0"),
        new(S, "q4_lite", "unsloth/Qwen4-35B-A3B-GGUF", "^UD-(Q[4568]_K_XL|IQ4_XS|IQ3_XXS|Q4_K_M)/Qwen4-"),
        new(S, "inkling2", "ISTA-DASLab/Inkling-2-Mini-GSQ-RCO-GGUF", @"^Inkling-2-Mini-GSQ-RCO-IQ3_S\.gguf$"),
        new(S, "glimmer", "ISTA-DASLab/Muse-Glimmer-1.5-30B-GSQ-RCO-GGUF", "^Muse-Glimmer-.*-GSQ-RCO-"),
        new(S, "hy4", "AngelSlim/Hy4.1-flash-GGUF", "^Hy4.1-flash-(IQ2_CH|IQ2_AH|Q4_K_M)-"),
        new(S, "nemochonk", "unsloth/NemoChonk-Nano-95B-A7B-Preview-GGUF", "(^|/)NemoChonk-.*-(UD-Q4_K_XL|UD-IQ[23]_XXS|Q[34]_K_M|Q8_0|MXFP4_MOE)"),
        new(S, "ling32", "strata-engine/Ling-3.2-Air-Strata", "^Ling-3.2-Air-SQ-96"),
        new(S, "dsv41", DeepSeek, "^DeepSeek-.*-GSQ-RCO-"),
    };

    public static string? Incompatibility(EngineInstall engine, LocalModel model)
    {
        if (!engine.Modular)
            return model.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? null : Path.GetExtension(model.Path);
        if (model.Architecture == "qwen35") return model.Architecture;
        if (engine.Manifest.Family == S && model.Path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            && engine.Manifest.Shape != "nemochonk") return "SafeTensors";
        if (model.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return null;
        var candidates = Models.Where(m => m.Repo.Equals(model.HfRepo, StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0) return null;
        return candidates.Any(m => m.Engine == engine.Manifest.Family && (m.Engine == T || m.Shape == engine.Manifest.Shape))
            ? null : candidates[0].Engine + " · " + candidates[0].Title;
    }

    public static bool IsAuxiliary(string path) => Regex.IsMatch(Path.GetFileName(path),
        @"^(?:mmproj|mtp-|dspark-|dflash-|.*-(?:engram|ngram|cvec|refusal-direction|dfly2)(?:[-.]|$))", RegexOptions.IgnoreCase);

    public static bool SafePath(string path) => path.Split('/').All(part =>
        part.Length > 0 && part.Length <= 200 && part == part.Trim() && !part.EndsWith(".", StringComparison.Ordinal)
        && Regex.IsMatch(part, @"\A[A-Za-z0-9._ -]+\z")
        && !Regex.IsMatch(part, @"^(?:CON|PRN|AUX|NUL|COM\d|LPT\d)(?:\.|$)", RegexOptions.IgnoreCase));

    public static ModularBundle Select(ModularModel model, IEnumerable<HfFile> source)
    {
        var files = source.Where(f => SafePath(f.Path) && f.Size > 0)
            .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1).Select(g => g.First()).ToList();
        HfFile[] Find(string pattern) => files.Where(f => Regex.IsMatch(f.Path, pattern, RegexOptions.IgnoreCase)).ToArray();
        var primary = Find(model.Pattern).Where(f => !IsAuxiliary(f.Path)).ToList();
        var mm = Find(@"^(gsq-rco-gguf/)?mmproj[^/]*\.gguf$|^Ling-3\.2-Air-Vision\.strata$");
        var required = new List<HfFile>();
        void Require(string pattern)
        {
            var found = Find(pattern);
            if (found.Length == 0) primary.Clear();
            required.AddRange(found);
        }
        var separated = false;
        if (model.Engine == T)
        {
            if (model.Shape == "q4_lite" && model.Repo.Contains("GSQ"))
            {
                Require(@"^ngram/[^/]+IQ4_NL\.gguf$");
                required.AddRange(Find(@"^expert-profile-40x256\.bin$"));
                separated = true;
            }
            if (model.Shape == "hy4")
            {
                Require(@"^Engram/[^/]+00002-of-00002\.gguf_file$");
                Require(@"^Engram/[^/]+\.bf16$");
                separated = true;
            }
            if (model.Shape is "hy4" or "inkling2")
            {
                Require(@"^tokenizer/tokenizer\.json$");
                required.AddRange(Find(@"^tokenizer/(vocab\.json|token_type\.json|merges\.txt|chat_template\.jinja)$"));
            }
            if (model.Shape == "glimmer")
            {
                Require(@"^packed-int4/tokenizer\.json$");
                required.AddRange(Find(@"^packed-int4/(config\.json|tokenizer_config\.json|chat_template\.jinja)$"));
            }
            if (model.Shape == "nemochonk")
            {
                Require(@"^params\.json$");
                Require(@"^tekken\.json$");
                Require(@"^consolidated\.safetensors\.index\.json$");
            }
        }
        if (model.Shape == "dsv41") Require(@"^DeepSeek-.*-Engram-IQ4_NL\.gguf$");
        var extras = Find(@"^(gsq-rco-gguf/)?(dflash2?-|dspark-|Hy4\.1-flash-DFly2|mtp-)[^/]*\.(gguf|pack)$|^Ling-3\.2-Air-MTP\.strata$").ToList();
        if (model.Engine == T && model.Shape != "glimmer")
            extras.AddRange(Find(@"^(refusal-directions/)?[^/]+-(cvec|refusal-direction)[^/]*\.(gguf|ncb)$"));
        var groups = HfClient.GroupFiles(primary.Where(f => f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)))
            .Quants.Where(g => separated || QuantCatalog.Shard(g.Primary.Path) is not { } shard ||
                (g.Files.Count == shard.count && g.Files.Select((f,i) => QuantCatalog.Shard(f.Path)?.index == i + 1).All(b => b))).ToList();
        if (model.Shape == "nemochonk" && model.Engine == T)
        {
            var shards = primary.Where(f => Regex.IsMatch(f.Path, @"^consolidated-0000[1-4]-of-00004\.safetensors$")).OrderBy(f => f.Path).ToArray();
            if (shards.Length == 4) groups.Add(new("Nano", null, shards));
        }
        if (model.Shape == "ling32")
        {
            var parts = primary.Where(f => Regex.IsMatch(f.Path, @"^Ling-3\.2-Air-SQ-96\.strata\.part-a[ab]$")).OrderBy(f => f.Path).ToArray();
            if (parts.Length == 2) groups.Add(new("SQ-96", null, parts));
        }
        return new ModularBundle(new HfRepoFiles(groups, mm), required.ToArray(), extras.ToArray());
    }
}
