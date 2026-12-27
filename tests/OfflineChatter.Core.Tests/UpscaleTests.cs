using System;
using System.IO;
using System.Threading;
using Newtonsoft.Json;
using OfflineChatter.Core.Images;
using Xunit;

namespace OfflineChatter.Core.Tests;

public sealed class UpscaleTests
{
    private static readonly byte[] Pixel = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Theory]
    [InlineData(2, false, 4)]
    [InlineData(2, true, 2)]
    [InlineData(4, false, 4)]
    [InlineData(4, true, 4)]
    public void StandaloneUploadNeedsNoGenerator(int scale, bool illustration, int native)
    {
        var request = JsonConvert.DeserializeObject<ImageWebRequest>(JsonConvert.SerializeObject(new
        {
            UpscaleOnly = true, Upscale = new { Scale = scale, Illustration = illustration }, Init = Pixel
        }))!;
        Assert.Null(request.ValidateUpscaleInput());
        Assert.Equal(native, request.Upscale!.NativeScale);
        Assert.True(request.Upscale.CanProcess(1024, 1024));
        request.Mask = Pixel;
        Assert.NotNull(request.ValidateUpscaleInput());
        request.Mask = null;
        request.Refs = new[] { Pixel };
        Assert.NotNull(request.ValidateUpscaleInput());
    }

    [Fact]
    public void BoundIntermediateSizeAndRejectUnsupportedModes()
    {
        Assert.True(new UpscaleOptions(2, true).CanProcess(4032, 3024));
        Assert.False(new UpscaleOptions(2).CanProcess(4032, 3024));
        Assert.False(new UpscaleOptions(4, true).CanProcess(4032, 3024));
        Assert.False(new UpscaleOptions(2).CanProcess(int.MaxValue, 128));
        Assert.False(new UpscaleOptions(2).CanProcess(0, 128));
        Assert.False(new UpscaleOptions(4).CanProcess(4100, 64));
        var request = new ImageWebRequest { UpscaleOnly = true };
        Assert.NotNull(request.ValidateUpscaleInput());
        request.Init = Pixel;
        Assert.NotNull(request.ValidateUpscaleInput());
        request.Upscale = new UpscaleOptions(3);
        Assert.Equal("Img_UpscaleSize", request.ValidateUpscaleInput());
        request.Init = new byte[8];
        Assert.Equal("ImgWeb_Inputs", request.ValidateUpscaleInput());
    }

    [Fact]
    public void PostprocessingValidatesGenerationBeforeEnqueue()
    {
        var model = new ImageModel { DisplayName = "Test" };
        var r = new ImageWebRequest { Model = model.Id, Upscale = new UpscaleOptions(2) };
        r.Params.Prompt = "test";
        Assert.Null(r.Validate(model, Array.Empty<string>()));
        r.Params.Width = r.Params.Height = 4096;
        Assert.Equal("Img_UpscaleSize", r.Validate(model, Array.Empty<string>()));
        r.Upscale = null;
        Assert.Null(r.Validate(model, Array.Empty<string>()));
    }

    [Fact]
    public void CorruptDownloadIsRejectedBeforeExtraction()
    {
        using var temp = new TempDir();
        var plugin = new EsrganPlugin(temp.Path);
        var path = temp.Combine("wrong.zip");
        File.WriteAllBytes(path, Pixel);
        Assert.Throws<InvalidDataException>(() => plugin.InstallArchive(path, CancellationToken.None));
        Assert.False(plugin.IsInstalled);
        Assert.Throws<OperationCanceledException>(() => plugin.InstallArchive(path, new CancellationToken(true)));
    }
}
