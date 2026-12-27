using System;
using OfflineChatter.Core.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Images;
using OfflineChatter.Core.Net;
using Xunit;

namespace OfflineChatter.Core.Tests;

public sealed class ImageWebTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ManualRepeatIsIndependentOfTheOriginal(bool keep)
    {
        var first = new Random(9).Next();
        var original = new ImageGenParams { Seed = first, Prompt = "landscape", Loras = { new ImageLora { Path = "model" } } };
        var repeat = original.ForRepeat(keep, new Random(9));
        Assert.Equal(keep, repeat.Seed == first);
        Assert.True(repeat.Seed >= 0);
        Assert.Equal(first, original.Seed);
        Assert.Equal(original.Prompt, repeat.Prompt);
        Assert.NotSame(original.Loras[0], repeat.Loras[0]);
        Assert.False(new ImageSettings().KeepRepeatSeed);
    }

    [Fact]
    public void ApiRepeatReplacesOnlyTheSeedInTheCopy()
    {
        var raw = System.Text.Encoding.UTF8.GetBytes(@"{""prompt"":""example"",""seed"":123,""other"":42,""tag"":""2026-12-27T00:00:00.000Z""}");
        var request = new ImageApiRequest("/sdcpp/v1/img_gen", "application/json", raw);
        var replay = request.WithSeed(456);
        Assert.Equal(123, request.Describe(new ImageModel()).Seed);
        Assert.Equal(456, replay.Describe(new ImageModel()).Seed);
        Assert.Equal("example", replay.Describe(new ImageModel()).Prompt);
        var newBody = System.Text.Encoding.UTF8.GetString(replay.Body);
        Assert.Contains(@"""other"":42", newBody);
        Assert.Contains("2026-12-27T00:00:00.000Z", newBody);
    }

    [Fact]
    public void HandlesPlainEngineErrorsAndRedactsWebPassword()
    {
        Assert.Equal("busy", ImageClient.ErrorText("{\"error\":\"busy\"}"));
        Assert.Equal("busy", ImageClient.ErrorText("{\"error\":{\"code\":\"busy\"}}"));
        Assert.DoesNotContain("example-password", DiagnosticBundle.Redact("{\"WebPasswordProtected\":\"example-password\"}"));
    }

    [Fact]
    public void OneActiveJobAndRetriesYieldToReadyWork()
    {
        var queue = new ImageQueue<string>();
        var now = DateTime.UtcNow;
        var a = queue.Add("a", true, 0)!;
        var b = queue.Add("b", false, 0)!;
        Assert.Same(a, queue.StartNext(now));
        Assert.Null(queue.StartNext(now));
        Assert.False(queue.CancelPending(a.Id));
        queue.Finish(now, "busy", true);
        Assert.Equal(ImageJobState.Retrying, a.State);
        Assert.Same(b, queue.StartNext(now));
        queue.Finish(now, "busy", true);
        Assert.Equal(ImageJobState.Failed, b.State);
        Assert.Null(queue.StartNext(now.AddSeconds(2)));
        Assert.Same(a, queue.StartNext(now.AddSeconds(3)));
        queue.Finish(now.AddSeconds(3), "again", true);
        Assert.Null(queue.StartNext(now.AddSeconds(12)));
        Assert.Same(a, queue.StartNext(now.AddSeconds(13)));
        queue.Finish(now.AddSeconds(13), "final", true);
        Assert.Equal(3, a.Attempt);
        Assert.Equal("final", a.Error);
        Assert.Null(queue.StartNext(now.AddDays(1)));
    }

    [Fact]
    public void CancellationAndPermanentErrorsAreTerminal()
    {
        var q = new ImageQueue<int>();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 32; i++) Assert.NotNull(q.Add(i, true, 1));
        Assert.Null(q.Add(32, true, 1));
        Assert.True(q.CancelPending(q.Jobs[0].Id));
        var job = q.StartNext(now)!;
        q.Finish(now, "x", true, true);
        Assert.Equal(ImageJobState.Cancelled, job.State);
        job = q.StartNext(now)!;
        q.Finish(now, "invalid");
        Assert.Equal(ImageJobState.Failed, job.State);
        job = q.StartNext(now)!;
        q.Finish(now, "transient", true);
        Assert.True(q.CancelPending(job.Id));
        while (q.StartNext(now) != null) q.Finish(now);
        Assert.Equal(16, q.Jobs.Count);
        Assert.All(q.Jobs, j => Assert.True(j.Finished));
        Assert.NotNull(q.Add(1, false, 192 * 1024 * 1024));
        Assert.Null(q.Add(2, false, 1));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("sub.local")]
    [InlineData("https://a.com")]
    [InlineData("a.com:443")]
    [InlineData("x.com\nfile_server")]
    [InlineData("foo.invalid")]
    [InlineData("*.domain.net")]
    public void OnlyPlainPublicDnsNames(string host) => Assert.False(CaddyPlugin.ValidDomain(host));

    [Fact]
    public void CaddyUsesLoopbackAndTlsAlpn()
    {
        var config = CaddyPlugin.Config("images.example.org", 8443, 50512);
        Assert.Contains("https_port 8443", config);
        Assert.Contains("https://images.example.org:8443", config);
        Assert.Contains("admin off", config);
        Assert.Contains("disable_http_challenge", config);
        Assert.Contains("reverse_proxy 127.0.0.1:50512", config);
        Assert.Throws<ArgumentException>(() => CaddyPlugin.Config("images.example.org", 443, 443));
    }

    [Fact]
    public void ServerValidatesModelOptionsAndUntrustedFiles()
    {
        var model = new ImageModel { DisplayName = "Test" };
        var r = new ImageWebRequest { Model = model.Id };
        var loras = new[] { "known.safetensors" };
        Assert.Equal("Img_EmptyPrompt", r.Validate(model, loras));
        r.Params.Prompt = "test";
        Assert.Null(r.Validate(model, loras));
        Assert.Equal("Test", r.Params.ModelName);
        r.Params.Loras.Add(new ImageLora { Path = "../other" });
        Assert.NotNull(r.Validate(model, loras));
        r.Params.Loras[0].Path = loras[0];
        Assert.Null(r.Validate(model, loras));
        r.Params.Cfg = double.NaN;
        Assert.NotNull(r.Validate(model, loras));
        r.Params.Cfg = 1;
        r.Params.Width = 99999;
        Assert.NotNull(r.Validate(model, loras));
        r.Params.Width = 512;
        r.Params.Mode = ImageMode.ImageToImage;
        Assert.NotNull(r.Validate(model, loras));
        r.Init = new byte[7];
        Assert.NotNull(r.Validate(model, loras));
        r.Init = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        Assert.Null(r.Validate(model, loras));
        var copy = JsonConvert.DeserializeObject<ImageWebRequest>(JsonConvert.SerializeObject(r))!;
        Assert.Null(copy.Validate(model, loras));
    }

    [Fact]
    public void WebSizesFollowReferenceAndLongSidePolicy()
    {
        var model = new ImageModel { Family = "QwenImage21" };
        var r = new ImageWebRequest { Model = model.Id };
        var p = r.Params;
        p.Mode = ImageMode.ImageToImage;
        p.Prompt = "test";
        r.Init = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        r.Init[19] = 9;
        r.Init[23] = 16;
        var empty = Array.Empty<string>();
        Assert.Null(r.Validate(model, empty));
        Assert.Equal(ImageInputPolicy.SizeForSource(9, 16, 1024, 32), (p.Width, p.Height));
        p.LongSide = 1920;
        Assert.Null(r.Validate(model, empty));
        Assert.Equal((1088, 1920), (p.Width, p.Height));
        p.LongSide = 128;
        Assert.NotNull(r.Validate(model, empty));
        p.LongSide = null;
        p.Prompt = "<sd_cpp_extra_args>";
        Assert.NotNull(r.Validate(model, empty));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("192.168.10.8", true)]
    [InlineData("10.7.0.4", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.9.9", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("172.15.0.1", false)]
    [InlineData("192.169.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("203.0.113.12", false)]
    public void HttpWebListenerOnlyAcceptsLocalAddresses(string address, bool local)
    {
        Assert.Equal(local, AuthProxy.AllowsWebHttp(IPAddress.Parse(address)));
        if (!local) return;
        using var web = new ImageWebHost(address, 8082, "", "test", false, _ => null,
            (_, _, _, _) => throw new InvalidOperationException());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebAccessIsSeparateFromBearerProxy(bool open)
    {
        var port = EngineProcess.FreePort();
        using var proxy = new AuthProxy("127.0.0.1", port, () => "token", null,
            path => path == "/" ? new HttpResponseMessage { Content = new StringContent("shell") } : null,
            (_, _, body, _) => Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(body) }), open);
        Assert.Null(proxy.Start());
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(15)
        };
        Assert.Equal("shell", await client.GetStringAsync("/"));
        using var denied = await client.GetAsync("/api/state");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
        client.DefaultRequestHeaders.Add("X-Image-Web", "1");
        using var check = await client.GetAsync("/api/state");
        Assert.Equal(open ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, check.StatusCode);
        client.DefaultRequestHeaders.Add("Authorization", "Bearer token");
        using var response = await client.PostAsync("/api/jobs", new StringContent("test"));
        Assert.Equal("test", await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Throws<ArgumentException>(() => new AuthProxy("0.0.0.0", port, () => "", null,
            _ => null, (_, _, _, _) => throw new InvalidOperationException(), true));
    }
}
