using System;
using System.Collections.Generic;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Images;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class ImageVramTests
{
    private static ImageVramModel Qwen => ImageVram.DefaultModel(ImageFamily.QwenImage21Turbo)!;

    private static readonly IReadOnlyList<(int, int)> OneRef1K = new[] { (1280, 800) };

    [Fact]
    public void Only_Qwen_Image_21_Has_A_Model()
    {
        Assert.NotNull(ImageVram.DefaultModel(ImageFamily.QwenImage21));
        Assert.NotNull(ImageVram.DefaultModel(ImageFamily.QwenImage21Turbo));
        Assert.Null(ImageVram.DefaultModel(ImageFamily.Sdxl));
    }

    [Fact]
    public void Calibration_Points_From_The_Logs()
    {
        // «Финал в 2K» от картинки 1280 × 800: сервер просил 7 518 МБ на блок без кэша префикса
        var need2K = ImageVram.NeedMb(Qwen, 2592, 1632, OneRef1K);
        Assert.InRange(need2K, 7000, 8000);
        // Правка 1K с тем же референсом работала: блоку хватало 1–1,5 ГБ
        var need1K = ImageVram.NeedMb(Qwen, 1280, 800, OneRef1K);
        Assert.InRange(need1K, 1000, 2000);
        Assert.True(need2K > need1K * 4, "память блока растёт быстрее площади");
    }

    [Fact]
    public void Tokens_Count_Output_Refs_And_Text()
    {
        Assert.Equal(1000, ImageVram.ImageTokens(32, 1280, 800));
        Assert.Equal(1000 + 1000 + ImageVram.TextTokens + ImageVram.TokensPerRefSlot, ImageVram.Tokens(Qwen, 1280, 800, OneRef1K));
        Assert.Equal(0, ImageVram.ImageTokens(32, 0, 800));
    }

    [Fact]
    public void Plan_Keeps_Size_That_Fits()
    {
        var plan = ImageVram.Plan(Qwen, 6238, 1280, 800, 32, OneRef1K, 2048);
        Assert.True(plan.Fits);
        Assert.False(plan.Reduced);
        Assert.Equal((1280, 800), (plan.Width, plan.Height));
    }

    [Fact]
    public void Plan_Shrinks_2K_On_8GB_Keeping_Aspect_And_Multiple()
    {
        var plan = ImageVram.Plan(Qwen, 6238, 2592, 1632, 32, OneRef1K, 2048);
        Assert.True(plan.Fits);
        Assert.True(plan.Reduced);
        Assert.True(plan.Width < 2592 && plan.Width > 1280);
        Assert.Equal(0, plan.Width % 32);
        Assert.Equal(0, plan.Height % 32);
        Assert.InRange(plan.Width / (double)plan.Height, 1.5, 1.7);
        Assert.True(plan.NeedMb <= 6238 * ImageVram.Headroom);
        // Шаг вверх уже не помещается — найден наибольший размер, а не первый попавшийся
        var bigger = ImageVram.NeedMb(Qwen, plan.Width + 64, plan.Height + 32, OneRef1K);
        Assert.True(bigger > 6238 * ImageVram.Headroom);
    }

    [Fact]
    public void Plan_Reduces_Large_References_Before_Output()
    {
        var bigRef = new[] { (2048, 2048) };
        var full = ImageVram.NeedMb(Qwen, 2048, 2048, bigRef);
        // Памяти ровно столько, чтобы 2K поместился с референсом 1536, но не 2048
        var at1536 = ImageVram.NeedMb(Qwen, 2048, 2048, new[] { (1536, 1536) });
        var available = (at1536 + full) / 2 / ImageVram.Headroom;
        var plan = ImageVram.Plan(Qwen, available, 2048, 2048, 32, bigRef, 2048);
        Assert.True(plan.Fits);
        Assert.False(plan.Reduced);
        Assert.True(plan.RefsReduced);
        Assert.Equal(1536, plan.RefLimit);

        var asIs = ImageVram.Plan(Qwen, available, 2048, 2048, 32, bigRef, 2048, reduceRefs: false);
        Assert.True(asIs.Reduced);
        Assert.False(asIs.RefsReduced);
    }

    [Fact]
    public void Plan_Reports_When_Nothing_Fits()
    {
        var plan = ImageVram.Plan(Qwen, 300, 2048, 2048, 32, OneRef1K, 1536);
        Assert.False(plan.Fits);
    }

    [Fact]
    public void Calibration_From_Failure_Reproduces_Server_Number()
    {
        var tokens = ImageVram.Tokens(Qwen, 2592, 1632, OneRef1K);
        var k = ImageVram.CalibrateFromFailure(9000, tokens);
        Assert.Equal(9000, ImageVram.NeedMb(Qwen with { MbPerKiloToken2 = k }, tokens), 3);
    }

    [Fact]
    public void Calibration_From_Success_Only_Lowers_And_Ignores_Small_Jobs()
    {
        var tokens = ImageVram.Tokens(Qwen, 2048, 1280, OneRef1K);
        var lowered = ImageVram.CalibrateFromSuccess(Qwen.MbPerKiloToken2, 3000, tokens);
        Assert.True(lowered < Qwen.MbPerKiloToken2);
        Assert.Equal(Qwen.MbPerKiloToken2, ImageVram.CalibrateFromSuccess(Qwen.MbPerKiloToken2, 100000, tokens));
        Assert.Equal(Qwen.MbPerKiloToken2, ImageVram.CalibrateFromSuccess(Qwen.MbPerKiloToken2, 1500, 2500));
    }

    [Fact]
    public void Calibrated_Model_Used_For_Its_Engine_Only()
    {
        var cal = new Dictionary<string, double> { [ImageVram.CalibrationKey("engine-a", ImageFamily.QwenImage21Turbo)] = 400 };
        Assert.Equal(400, ImageVram.ModelFor(ImageFamily.QwenImage21Turbo, cal, "engine-a")!.MbPerKiloToken2);
        Assert.Equal(ImageVram.QwenImage21Coefficient, ImageVram.ModelFor(ImageFamily.QwenImage21Turbo, cal, "engine-b")!.MbPerKiloToken2);
        Assert.Null(ImageVram.ModelFor(ImageFamily.Sdxl, cal, "engine-a"));
    }

    [Fact]
    public void Small_Encoder_Deficit_Retries_Once_Only_After_Release()
    {
        var failure = new ImageFailureReport(ImageFailureKind.TextEncoderVramExhausted, 1024, 938.27);
        Assert.True(ImageMemoryPolicy.CanRetryEncoder(failure, 1, true));
        Assert.False(ImageMemoryPolicy.CanRetryEncoder(failure, 1, false));
        Assert.False(ImageMemoryPolicy.CanRetryEncoder(failure, 2, true));
        Assert.False(ImageMemoryPolicy.CanRetryEncoder(failure with { AvailableMb = null }, 1, true));
        Assert.False(ImageMemoryPolicy.CanRetryEncoder(failure with { AvailableMb = 890 }, 1, true));
        Assert.False(ImageMemoryPolicy.CanRetryEncoder(failure with { AvailableMb = 1030 }, 1, true));
        Assert.False(ImageMemoryPolicy.CanRetryEncoder(failure with { Kind = ImageFailureKind.RamExhausted }, 1, true));
        Assert.False(ImageMemoryPolicy.CanRetryEncoder(failure with { Kind = ImageFailureKind.DiffusionVramExhausted }, 1, true));
        var queue = new ImageQueue<int>();
        var now = DateTime.UtcNow;
        var job = queue.Add(1, false, 0)!;
        queue.StartNext(now);
        queue.Finish(now, "encoder", ImageMemoryPolicy.CanRetryEncoder(failure, job.Attempt, true));
        Assert.Equal(ImageJobState.Failed, job.State);
    }

    [Fact]
    public void Recovered_Prefix_Cache_Error_Does_Not_Mask_Final_Ram_Failure()
    {
        var report = ImageFailures.Analyze(new[]
        {
            "[W] execution engine cannot make enough memory available on CUDA0: need 1444.22 MB device / 4645.93 MB budget, available 1375.86 MB device / 7057.45 MB budget",
            "[W] Qwen Image 2.1: insufficient memory for prefix caching; retrying without it for this sampling run",
            "[E] RAM graph capacity exceeded. Requested 5176352 bytes, 0 bytes available",
            "[E] qwen_image_2_1 segment 8/34 (qwen_image_2_1.transformer_blocks.6) failed during workspace allocation",
        }, "diffusion output shape [] does not match input");
        Assert.Equal(ImageFailureKind.RamExhausted, report.Kind);
        Assert.Null(report.NeedMb);
        Assert.Null(report.AvailableMb);
        Assert.Equal(Qwen.MbPerKiloToken2, ImageVram.AfterFailure(Qwen, report, 4000));
    }

    [Fact]
    public void Last_Allocation_Is_Paired_With_Its_Own_Free_Memory()
    {
        var report = ImageFailures.Analyze(new[]
        {
            "[W] execution engine cannot make enough memory available on CUDA0: need 1275.77 MB device / 4809.99 MB budget, available 1243.02 MB device / 7063.82 MB budget",
            "[W] execution engine cannot make enough memory available on CUDA0: need 1475.03 MB device / 4910.26 MB budget, available 1386.03 MB device / 7215.32 MB budget",
        }, "diffusion output shape [] does not match input");
        Assert.Equal(ImageFailureKind.DiffusionVramExhausted, report.Kind);
        Assert.Equal(1475.03, report.NeedMb);
        Assert.Equal(1386.03, report.AvailableMb);
        Assert.True(report.PartialAllocation);
        var model = Qwen with { MbPerKiloToken2 = 100 };
        Assert.Equal(100, ImageVram.AfterFailure(model, report, 3100));
    }

    [Fact]
    public void Only_Full_Allocations_Can_Raise_The_Estimate_And_Failures_Never_Lower_It()
    {
        var old = new Dictionary<string, double> { ["QwenImage21Turbo|engine"] = 81.2 };
        Assert.Equal(Qwen, ImageVram.ModelFor(ImageFamily.QwenImage21Turbo, old, "engine"));
        var report = new ImageFailureReport(ImageFailureKind.DiffusionVramExhausted, 4845, 4819);
        Assert.Equal(Qwen.MbPerKiloToken2, ImageVram.AfterFailure(Qwen, report, 5500));
        Assert.True(ImageVram.AfterFailure(Qwen, report, 3600) > Qwen.MbPerKiloToken2);
    }

    [Fact]
    public void Auto_Tiling_Includes_1280_For_Qwen_On_8_GiB()
    {
        bool Tiles(ImageFamily family, double? mb) => ImageInputPolicy.NeedsVaeTiling(1280, 1280,
            Array.Empty<(int, int)>(), ImageInputPolicy.VaeThreshold(family, mb));
        Assert.True(Tiles(ImageFamily.QwenImage21Turbo, 8191.5));
        Assert.True(Tiles(ImageFamily.QwenImage21, 8192));
        Assert.False(Tiles(ImageFamily.QwenImage21Turbo, 16384));
        Assert.False(Tiles(ImageFamily.QwenImage21Turbo, null));
        Assert.False(Tiles(ImageFamily.Sdxl, 8192));
    }

    [Fact]
    public void Available_Memory_Accounts_For_Server_Llama_And_Budget()
    {
        const long mb = 1 << 20;
        // Генератор не запущен: свободное минус контекст нового процесса
        Assert.Equal(5600, ImageVram.AvailableMb(6200 * mb, 0, null, null), 0);
        // llama-server остановят перед генерацией — его память тоже достанется генератору
        Assert.Equal(9600, ImageVram.AvailableMb(6200 * mb, 4000 * mb, null, null), 0);
        // Работающий генератор: его выгружаемые веса возвращаются в бюджет
        Assert.Equal(7200, ImageVram.AvailableMb(6200 * mb, 0, 1600 * mb, null), 0);
        // --max-vram ограничивает сверху
        Assert.Equal(6.7 * 1024, ImageVram.AvailableMb(9000 * mb, 0, null, "6.7"), 3);
    }

    [Theory]
    [InlineData("6.8", 6.8)]
    [InlineData("6,8", 6.8)]
    [InlineData("cuda0=6.5,vulkan0=4", 6.5)]
    [InlineData("-1", null)]
    [InlineData("0", null)]
    [InlineData("", null)]
    public void Budget_Parsed(string text, double? expected) => Assert.Equal(expected, ImageVram.ParseBudgetGb(text));

    [Theory]
    [InlineData("pid_1234_luid_0x00000000_0x0000D1A6_phys_0", 1234)]
    [InlineData("pid_77", 77)]
    [InlineData("luid_0x0_phys_0", null)]
    public void Gpu_Counter_Instance_Pid(string instance, int? pid) => Assert.Equal(pid, GpuMemory.ParsePid(instance));
}
