using System.Collections.Generic;
using System.Linq;
using OfflineChatter.Core.Models;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class QuantRecommendTests
{
    private const long Gib = 1L << 30;

    private static HfQuantGroup Group(string quant, double gib, int shards = 1)
    {
        var size = (long)(gib * Gib);
        var files = Enumerable.Range(1, shards)
            .Select(i => new HfFile(shards == 1 ? $"m-{quant}.gguf" : $"m-{quant}-{i:00000}-of-{shards:00000}.gguf", size / shards, null))
            .ToList();
        return new HfQuantGroup(quant, QuantCatalog.FromFileName($"m-{quant}.gguf"), files);
    }

    private static List<HfQuantGroup> Typical() => new()
    {
        Group("Q2_K", 3), Group("Q4_K_M", 5), Group("Q6_K", 7), Group("Q8_0", 9), Group("F16", 17),
    };

    [Fact]
    public void Picks_largest_quant_that_fits_with_headroom_in_ram()
    {
        // 8 ГБ: Q4_K_M (≈5,3 ГБ с буферами) помещается в 85 %, Q6_K (≈7,3 ГБ) уже нет
        var r = QuantCatalog.Recommend(Typical(), null, 8 * Gib, 0);
        Assert.NotNull(r);
        Assert.Equal("Q4_K_M", r!.Group.Quant!.Name);
        Assert.Equal(QuantRecommendationKind.FitsMemory, r.Kind);
        Assert.True(r.ShowBadge);
        Assert.False(r.Fit!.OnGpu);
    }

    [Fact]
    public void More_memory_gives_better_quant()
    {
        Assert.Equal("Q6_K", QuantCatalog.Recommend(Typical(), null, 10 * Gib, 0)!.Group.Quant!.Name);
        Assert.Equal("Q8_0", QuantCatalog.Recommend(Typical(), null, 16 * Gib, 0)!.Group.Quant!.Name);
    }

    [Fact]
    public void Never_recommends_above_q8_when_a_lower_quant_fits()
    {
        var r = QuantCatalog.Recommend(Typical(), null, 128 * Gib, 0);
        Assert.Equal("Q8_0", r!.Group.Quant!.Name);
    }

    [Fact]
    public void Only_f16_fits_picks_smallest_of_those()
    {
        var groups = new List<HfQuantGroup> { Group("F32", 34), Group("F16", 17) };
        var r = QuantCatalog.Recommend(groups, null, 128 * Gib, 0);
        Assert.Equal("F16", r!.Group.Quant!.Name);
        Assert.True(r.ShowBadge);
    }

    [Fact]
    public void Nothing_fits_returns_smallest_without_badge()
    {
        var r = QuantCatalog.Recommend(Typical(), null, 2 * Gib, 0);
        Assert.Equal("Q2_K", r!.Group.Quant!.Name);
        Assert.Equal(QuantRecommendationKind.NothingFits, r.Kind);
        Assert.False(r.ShowBadge);
    }

    [Fact]
    public void Prefers_full_gpu_fit_over_partial_offload()
    {
        // 12 ГБ VRAM: Q8_0 (≈9,3 ГБ) целиком на GPU
        var r = QuantCatalog.Recommend(Typical(), null, 16 * Gib, 12 * Gib);
        Assert.Equal("Q8_0", r!.Group.Quant!.Name);
        Assert.Equal(QuantRecommendationKind.FitsGpu, r.Kind);
        Assert.True(r.Fit!.OnGpu);
    }

    [Fact]
    public void Decent_gpu_fit_wins_over_bigger_partial_offload()
    {
        // 6 ГБ VRAM: на GPU целиком помещается Q4_K_M, вместе с ОЗУ (32 ГБ) влез бы и Q8_0, но с частичной выгрузкой он медленнее
        var r = QuantCatalog.Recommend(Typical(), null, 32 * Gib, 6 * Gib);
        Assert.Equal("Q4_K_M", r!.Group.Quant!.Name);
        Assert.Equal(QuantRecommendationKind.FitsGpu, r.Kind);
    }

    [Fact]
    public void Tiny_gpu_fit_of_poor_quality_falls_back_to_memory_pool()
    {
        // 4 ГБ VRAM: на GPU только Q2_K (ниже порога качества), ОЗУ 32 ГБ позволяет Q8_0
        var r = QuantCatalog.Recommend(Typical(), null, 32 * Gib, 4 * Gib);
        Assert.Equal("Q8_0", r!.Group.Quant!.Name);
        Assert.Equal(QuantRecommendationKind.FitsMemory, r.Kind);
    }

    [Fact]
    public void Equal_quality_prefers_smaller_file()
    {
        var a = Group("Q4_0", 5.0);
        var b = Group("IQ4_NL", 4.6); // тот же ранг, меньше размер
        Assert.Equal(a.Quant!.QualityRank, b.Quant!.QualityRank);
        var r = QuantCatalog.Recommend(new List<HfQuantGroup> { a, b }, null, 16 * Gib, 0);
        Assert.Equal("IQ4_NL", r!.Group.Quant!.Name);
    }

    [Fact]
    public void Sharded_group_uses_total_size()
    {
        var groups = new List<HfQuantGroup> { Group("Q4_K_M", 5), Group("Q8_0", 18, shards: 3) };
        var r = QuantCatalog.Recommend(groups, null, 16 * Gib, 0);
        Assert.Equal("Q4_K_M", r!.Group.Quant!.Name);
    }

    [Fact]
    public void Unknown_hardware_falls_back_to_q4_k_m()
    {
        var r = QuantCatalog.Recommend(Typical(), null, 0, 0);
        Assert.Equal("Q4_K_M", r!.Group.Quant!.Name);
        Assert.Equal(QuantRecommendationKind.Unknown, r.Kind);
        Assert.Null(r.Fit);
        Assert.True(r.ShowBadge);
    }

    [Fact]
    public void Unknown_hardware_without_q4_takes_first()
    {
        var groups = new List<HfQuantGroup> { Group("Q8_0", 9), Group("Q6_K", 7) };
        Assert.Equal("Q8_0", QuantCatalog.Recommend(groups, null, 0, 0)!.Group.Quant!.Name);
    }

    [Fact]
    public void Empty_list_gives_null()
    {
        Assert.Null(QuantCatalog.Recommend(new List<HfQuantGroup>(), null, 16 * Gib, 0));
    }

    [Fact]
    public void Assess_reports_context_and_memory_pool()
    {
        var fit = QuantCatalog.Assess(Group("Q4_K_M", 5), null, 8 * Gib, 0, contextTokens: 4096);
        Assert.Equal(4096, fit.Context);
        Assert.Equal(8 * Gib, fit.AvailableBytes);
        Assert.Equal(FitVerdict.Fits, fit.Verdict);
        Assert.True(fit.NeededBytes > 5 * Gib);
    }
}
