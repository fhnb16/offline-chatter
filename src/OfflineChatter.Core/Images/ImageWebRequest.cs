using System;
using System.Collections.Generic;
using System.Linq;

namespace OfflineChatter.Core.Images;

/// <summary>Web clients select installed models and LoRAs only. No server arguments or file system paths.</summary>
public sealed class ImageWebRequest
{
    public string? Owner { get; set; }
    public string Model { get; set; } = "";
    public ImageGenParams Params { get; set; } = new();
    public bool Retry { get; set; }
    public UpscaleOptions? Upscale { get; set; }
    public bool UpscaleOnly { get; set; }

    public string? ValidateUpscaleInput()
    {
        if (!UpscaleOnly || Upscale == null || Init == null || Mask != null || Refs is not { Length: 0 } ||
            PngMeta.ReadSize(Init) is not { } size) return "ImgWeb_Inputs";
        return Upscale.CanProcess(size.width, size.height) ? null : "Img_UpscaleSize";
    }
    public bool FitToVram { get; set; }
    public bool Force { get; set; }
    public string Preview { get; set; } = "auto";
    public int Interval { get; set; } = 1;
    public bool LimitSize { get; set; } = true;
    public bool AutoTiling { get; set; } = true;
    public int TileSize { get; set; } = 512;
    public byte[][] Refs { get; set; } = Array.Empty<byte[]>();
    public byte[]? Init { get; set; }
    public byte[]? Mask { get; set; }

    private static bool ContainsServerDirective(string text) =>
        text.IndexOf("sd_cpp_extra_args", StringComparison.OrdinalIgnoreCase) >= 0 ||
        text.IndexOf("<lora:", StringComparison.OrdinalIgnoreCase) >= 0;

    public string? Validate(ImageModel model, IEnumerable<string> loras)
    {
        var p = Params;
        var preset = model.Preset;
        if (Model != model.Id || p == null || string.IsNullOrWhiteSpace(p.Prompt)) return "Img_EmptyPrompt";
        if (p.Prompt.Length > 16384 || p.NegativePrompt == null || p.NegativePrompt.Length > 16384 ||
            ContainsServerDirective(p.Prompt) || ContainsServerDirective(p.NegativePrompt) ||
            !Enum.IsDefined(typeof(ImageMode), p.Mode) || !Enum.IsDefined(typeof(ImageFit), p.InitFit) ||
            !ImagePresets.Samplers.Contains(p.Sampler) || !ImagePresets.Schedulers.Contains(p.Scheduler) ||
            !new[] { "", "easycache", "dbcache", "taylorseer", "cache-dit", "ucache", "spectrum" }.Contains(p.CacheMode) ||
            !new[] { "auto", "proj", "tae", "vae", "none" }.Contains(Preview) ||
            Interval is < 1 or > 100 || TileSize is < 64 or > 2048 || p.BatchCount is < 1 or > 4 ||
            p.Steps is < 1 or > 100 || !(p.Cfg is >= 0 and <= 30) || !(p.Strength is >= 0 and <= 1) ||
            p.ClipSkip is < 1 or > 12 || p.Seed < -1 || p.FlowShift is not (null or > 0 and <= 100) ||
            p.LongSide is < ImageInputPolicy.MinLongSide or > ImageInputPolicy.MaxLongSide || p.Transparent && !preset.SupportsAlpha ||
            p.Sigmas == null || p.Sigmas.Length > 4096 || (p.Sigmas.Length > 0 &&
            (ImageSigmas.Parse(p.Sigmas) is not { Count: <= 101 } sigmas || sigmas.Any(double.IsInfinity))))
            return "ImgWeb_Invalid";

        if (p.Loras == null || p.Loras.Count > 1 || p.Loras.Any(l => l == null || string.IsNullOrEmpty(l.Path) ||
                !loras.Contains(l.Path, StringComparer.Ordinal) || !(l.Multiplier is >= 0 and <= 2)))
            return "ImgWeb_Invalid";
        if (Refs == null || Refs.Length > 10 || (Refs.Length > 0 && (!preset.SupportsRefImages || p.Mode == ImageMode.TextToImage)) ||
            (p.Mode == ImageMode.Edit && Refs.Length == 0) || (p.Mode == ImageMode.ImageToImage && !preset.SupportsImg2Img) ||
            (Init != null) != (p.Mode == ImageMode.ImageToImage) || (Mask != null && Init == null)) return "ImgWeb_Inputs";

        foreach (var tag in PromptImageTags.Ids(p.Prompt).Concat(PromptImageTags.Ids(p.NegativePrompt)))
        {
            if (!preset.SupportsPromptImages) return "Img_TagsUnsupported";
            if (!int.TryParse(tag, out var n) || n < 1 || n > Refs.Length) return "Img_TagsNeedImages";
        }

        long pixels = 0;
        var files = Refs.ToList();
        if (Init != null) files.Add(Init);
        if (Mask != null) files.Add(Mask);
        foreach (var bytes in files)
        {
            if (bytes == null || PngMeta.ReadSize(bytes) is not { } size || size.width is < 1 or > 8192 ||
                size.height is < 1 or > 8192 || (pixels += size.width * size.height) > 40000000) return "ImgWeb_Inputs";
        }

        var source = Init ?? Refs.FirstOrDefault();
        if (p.Width is < 64 or > 4096 || p.Height is < 64 or > 4096) return "ImgWeb_Size";
        var ratio = source == null ? (p.Width, p.Height) : PngMeta.ReadSize(source)!.Value;
        if (p.LongSide is { } side)
            (p.Width, p.Height) = ImageInputPolicy.SizeForLongSide(ratio.Item1, ratio.Item2, side, preset.RoundTo);
        else if (p.SizeFromRef && source != null)
            (p.Width, p.Height) = ImageInputPolicy.SizeForSource(ratio.Item1, ratio.Item2, (int)Math.Round(Math.Sqrt(preset.BaseArea)), preset.RoundTo);
        if (p.Width is < 64 or > 4096 || p.Height is < 64 or > 4096 ||
            p.Width % preset.SizeMultiple != 0 || p.Height % preset.SizeMultiple != 0) return "ImgWeb_Size";

        if (UpscaleOnly || Upscale != null && !Upscale.CanProcess(p.Width, p.Height)) return "Img_UpscaleSize";
        p.Family = preset.Id;
        p.ModelName = model.DisplayName;
        p.SizeScale = Math.Max(p.Width, p.Height) >= 1536 ? 2 : 1;
        return null;
    }
}
