using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Images;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Engine;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class ImageWorkflowTests
{
    [Fact]
    public void PreviewRowsDefaultToOneAndStayWithinLayoutLimits()
    {
        var settings = new ImageSettings();
        Assert.Equal(1, settings.GalleryRows);
        settings.GalleryRows = 2;
        Assert.Equal(2, settings.GalleryRows);
        settings.GalleryRows = 100;
        Assert.Equal(3, settings.GalleryRows);
        settings.GalleryRows = 0;
        Assert.Equal(1, settings.GalleryRows);
    }

    [Fact]
    public void ReorderingAndPauseDoNotInterruptAnotherClient()
    {
        var q = new ImageQueue<string>();
        var pc = q.Add("pc", false, 1)!;
        var api = q.Add("api", false, 1)!;
        var phone = q.Add("phone", true, 1)!;
        Assert.Same(pc, q.StartNext(DateTime.UtcNow));
        q.Paused = true;
        Assert.True(q.MoveNext(phone.Id));
        Assert.False(q.MoveNext(pc.Id));
        Assert.Same(pc, q.Jobs.First());
        Assert.Same(pc, q.Active);
        q.Finish(DateTime.UtcNow);
        Assert.Null(q.StartNext(DateTime.UtcNow));
        q.Paused = false;
        Assert.Same(phone, q.StartNext(DateTime.UtcNow));
        q.Finish(DateTime.UtcNow);
        Assert.Same(api, q.StartNext(DateTime.UtcNow));
    }

    [Fact]
    public void PromotedAndCancelledJobsRemainInRecentHistory()
    {
        var q = new ImageQueue<int>();
        var now = DateTime.UtcNow;
        for (int i = 0; i < 16; i++)
        {
            q.Add(i, false, 1);
            q.StartNext(now);
            q.Finish(now);
        }
        var active = q.Add(16, false, 1)!;
        var moved = q.Add(17, false, 1)!;
        var cancelled = q.Add(18, false, 1)!;
        Assert.True(q.MoveNext(moved.Id));
        Assert.Same(moved, q.StartNext(now));
        Assert.True(q.CancelPending(cancelled.Id));
        q.Finish(now);
        Assert.Equal(new[] { cancelled, moved }, q.Jobs.Where(j => j.Finished).Skip(14));
        Assert.Same(active, q.StartNext(now));
    }

    [Fact]
    public void GalleryUsesIndependentCursorsAndSkipsForeignWebFiles()
    {
        using var root = new TempDir();
        var index = new ImageGalleryIndex();
        var day = Directory.CreateDirectory(root.Combine("2026-03-01")).FullName;
        for (int i = -1; i < 3; i++) File.WriteAllText(Path.Combine(day, $"125030-{i}-1.png"), "");
        File.WriteAllText(Path.Combine(day, "private.png"), "");
        File.WriteAllText(root.Combine("130000-0-1.png"), "");
        var first = index.Page(root.Path, null, 2, true, default);
        Assert.True(first.HasMore);
        Assert.Equal(2, first.Items.Count);
        var next = index.Page(root.Path, first.Items.Last().Id, 2, true, default);
        Assert.False(next.HasMore);
        Assert.Equal(4, first.Items.Concat(next.Items).Distinct().Count());
        Assert.Equal(first.Items[0], index.Resolve(first.Items[0].Id));
        Assert.Equal(6, index.Page(root.Path, null, 10, false, default).Items.Count);
        var another = Directory.CreateDirectory(root.Combine("2026-03-02"));
        File.WriteAllText(Path.Combine(another.FullName, "125000-1-1.png"), "");
        Assert.Equal(next.Items, index.Page(root.Path, first.Items.Last().Id, 2, true, default).Items);
        Assert.Throws<FileNotFoundException>(() => index.Page(root.Path, "../..", 2, true, default));
    }

    [Fact]
    public void PendingFilesAreChunkedExpireAndNeverRunTwice()
    {
        using var root = new TempDir();
        var store = new ImageRecoveryStore(root.Path, s => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)),
            s => Encoding.UTF8.GetString(Convert.FromBase64String(s)));
        var id = Guid.NewGuid().ToString("N");
        var data = new byte[412345];
        new Random(2).NextBytes(data);
        store.Save(id, new ImageGenParams { Prompt = "sample", Seed = 123 }, new[] { data }, default);
        var item = Assert.Single(store.List<ImageGenParams>(7, default));
        Assert.False(item.HasOutput);
        Assert.Equal(123, item.Header!.Seed);
        Assert.Equal(data, Assert.Single(store.ReadAttachments(id, default)));
        var png = root.Combine("output.png");
        store.MarkOutput(id, png);
        Assert.False(store.HasOutput(id));
        File.WriteAllText(png, "");
        Assert.True(store.HasOutput(id));
        Assert.Throws<InvalidOperationException>(() => store.ReadAttachments(id, default));
        File.SetLastWriteTimeUtc(root.Combine(id + ".pending"), DateTime.UtcNow.AddDays(-8));
        Assert.Empty(store.List<ImageGenParams>(7, default));
        Assert.False(store.HasOutput(id));
        Assert.Throws<ArgumentException>(() => store.Remove("../x"));
    }

    [Fact]
    public void TrialsPreserveExistingOptionsAndRespectHelp()
    {
        var flags = FlagCatalog.Parse("--clip-on-cpu     CPU encoder\n--model-args <string>   extra settings\n                qwen_image_2_1_prefix_cache, qwen_image_2_1_prefix_cache_type");
        var plan = ImageTrial.Plan(flags, true);
        Assert.Equal(5, plan.Count);
        var launch = new ImageServerOptions { ModelArgs = "other=true,qwen_image_2_1_prefix_cache=true", Mmap = true, ParamsBackend = "te=disk" };
        plan.Single(t => t.Prefix == false).Apply(launch);
        Assert.Equal("other=true,qwen_image_2_1_prefix_cache=false", launch.ModelArgs);
        Assert.True(launch.Mmap);
        Assert.Equal("te=disk", launch.ParamsBackend);
        Assert.Equal(2, ImageTrial.Plan(null, false).Count);
    }

    [Theory]
    [InlineData("bind: only one usage", CertificateStage.Port)]
    [InlineData("DNS problem: NXDOMAIN", CertificateStage.Dns)]
    [InlineData("timeout during connect", CertificateStage.Route)]
    [InlineData("trying to solve challenge", CertificateStage.Validating)]
    [InlineData("renewing certificate", CertificateStage.Renewing)]
    [InlineData("unauthorized token", CertificateStage.None)]
    public void OnlyClassifiedDiagnosticsReachUi(string line, CertificateStage stage) =>
        Assert.Equal(stage, CaddyPlugin.Stage(line));

    [Fact]
    public async Task ApiRelayPreservesMultipartAndDoesNotPassCredentials()
    {
        var request = new ImageApiRequest("/v1/images/edits", "multipart/form-data; boundary=bar", new byte[] { 0, 1, 200 });
        var call = new ImageApiCall(request, true);
        using var local = new HttpClient(new Stub(async message =>
        {
            Assert.Null(message.Headers.Authorization);
            Assert.Equal(request.Route, message.RequestUri.AbsolutePath);
            Assert.Equal(request.ContentType, message.Content.Headers.ContentType.ToString());
            Assert.Equal(request.Body, await message.Content.ReadAsByteArrayAsync());
            return Json("{\"data\":[{\"b64_json\":\"AQID\"}]}");
        }));
        var reply = call.Response;
        var result = await call.RunAsync(local, "http://127.0.0.1:1234", new Progress<ImageJobProgress>(), default);
        Assert.Equal(new byte[] {1, 2, 3}, Assert.Single(result.Images));
        using var response = await reply;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(ImageApiRequest.IsGeneration("POST", "/sdapi/v1/interrupt"));
        Assert.False(ImageApiRequest.IsGeneration("POST", "/v1/images/generations/../../interrupt"));
    }

    [Fact]
    public async Task NativeApiUsesSeparateHandlesAndTracksFinalStatus()
    {
        var request = new ImageApiRequest("/sdcpp/v1/img_gen", "application/json", Encoding.UTF8.GetBytes("{\"prompt\":\"test\"}"));
        var call = new ImageApiCall(request, false);
        using var local = new HttpClient(new Stub(message => Task.FromResult(Json(message.Method == HttpMethod.Post
            ? "{\"id\":\"private\"}" : "{\"id\":\"private\",\"status\":\"completed\",\"result\":{\"images\":[{\"b64_json\":\"AQID\"}]}}"))));
        await call.RunAsync(local, "http://127.0.0.1:1234", new Progress<ImageJobProgress>(), default);
        using var status = call.Status(0);
        var json = JObject.Parse(await status.Content.ReadAsStringAsync());
        Assert.Equal(call.Handle, (string?)json["id"]);
        Assert.Equal("completed", (string?)json["status"]);
    }

    private static HttpResponseMessage Json(string json) => new() { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage,Task<HttpResponseMessage>> _send;
        public Stub(Func<HttpRequestMessage,Task<HttpResponseMessage>> send) => _send = send;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token) => _send(message);
    }
}
