using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace OfflineChatter.Core.Images;

/// <summary>Keep multipart uploads and engine-specific options intact. Never forward a client URL or its credentials.</summary>
public sealed record ImageApiRequest(string Route, string ContentType, byte[] Body)
{
    public bool Native => Route == "/sdcpp/v1/img_gen";

    public static bool IsGeneration(string method, string route) => method == "POST" && route is
        "/v1/images/generations" or "/v1/images/edits" or "/sdapi/v1/txt2img" or "/sdapi/v1/img2img" or "/sdcpp/v1/img_gen";

    // A user-initiated replay may change the seed. Never modify the external caller's original payload.
    public ImageApiRequest WithSeed(long seed)
    {
        if (ContentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase)) return this;
        using var stream = new MemoryStream(Body, writable: false);
        using var text = new StreamReader(stream, Encoding.UTF8);
        using var json = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
        var body = JObject.Load(json);
        body["seed"] = seed;
        return this with { Body = Encoding.UTF8.GetBytes(body.ToString(Formatting.None)) };
    }

    public ImageGenParams Describe(ImageModel model)
    {
        var p = new ImageGenParams();
        p.ApplyPreset(model.Preset);
        p.Family = model.Family;
        p.ModelName = model.DisplayName;
        p.Prompt = Route;
        p.Mode = Route == "/v1/images/edits" ? ImageMode.Edit : Route == "/sdapi/v1/img2img" ? ImageMode.ImageToImage : ImageMode.TextToImage;
        if (ContentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase)) return p;
        var body = JObject.Parse(Encoding.UTF8.GetString(Body));
        p.Prompt = (string?)body["prompt"] ?? Route;
        p.NegativePrompt = (string?)body["negative_prompt"] ?? "";
        p.Seed = (long?)body["seed"] ?? -1;
        p.Width = (int?)body["width"] ?? p.Width;
        p.Height = (int?)body["height"] ?? p.Height;
        var size = ((string?)body["size"])?.Split('x');
        if (size?.Length == 2 && int.TryParse(size[0], out var w) && int.TryParse(size[1], out var h))
            (p.Width, p.Height) = (w, h);
        p.Steps = (int?)body["steps"] ?? p.Steps;
        p.Cfg = (double?)body["cfg_scale"] ?? p.Cfg;
        p.Sampler = (string?)body["sampler_name"] ?? p.Sampler;
        if (p.Width is < 1 or > 16384 || p.Height is < 1 or > 16384 || p.Prompt.Length > 65536)
            throw new ArgumentException("Invalid dimensions or prompt");
        return p;
    }
}

/// <summary>One response per caller. Native jobs expose their own opaque handle, never sd-server's control endpoints.</summary>
public sealed class ImageApiCall
{
    private TaskCompletionSource<HttpResponseMessage>? _pending;
    private volatile byte[]? _status;
    public string Handle { get; } = Guid.NewGuid().ToString("N");
    public ImageApiRequest Request { get; }

    public ImageApiCall(ImageApiRequest request, bool waitForResponse)
    {
        Request = request;
        if (waitForResponse) _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Task<HttpResponseMessage> Response => _pending!.Task;
    public static HttpResponseMessage Json(object json, int code = 200) =>
        new((HttpStatusCode)code) { Content = new StringContent(JsonConvert.SerializeObject(json), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(string message, int code) => Json(new { error = new { message } }, code);

    public void Complete(HttpResponseMessage reply)
    {
        var pending = Interlocked.Exchange(ref _pending, null);
        if (pending == null || !pending.TrySetResult(reply)) reply.Dispose();
    }

    public void Finish(string? error, bool cancelled)
    {
        if (cancelled || error != null)
        {
            if (error != null) error = Regex.Replace(error.Split('\n')[0], @"(?i)([a-z]:\\|\\\\).*", "…");
            _status = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { id = Handle,
                status = cancelled ? "cancelled" : "failed", error = cancelled ? null : error }));
            Complete(Error(cancelled ? "Cancelled" : error!, cancelled ? 409 : 503));
        }
    }

    public HttpResponseMessage Status(int position)
    {
        var snapshot = _status;
        if (snapshot == null) return Json(new { id = Handle, status = "queued", queue_position = position });
        var content = new ByteArrayContent(snapshot);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    public long RetainedBytes => _status?.LongLength ?? 0;
    public void Expire() => _status = null;

    public async Task<ImageResult> RunAsync(HttpClient local, string baseUrl, IProgress<ImageJobProgress> progress, CancellationToken ct)
    {
        if (!ImageApiRequest.IsGeneration("POST", Request.Route)) throw new ArgumentException(nameof(Request.Route));
        var sw = Stopwatch.StartNew();
        using var content = new ByteArrayContent(Request.Body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(Request.ContentType);
        using var response = await local.PostAsync(baseUrl.TrimEnd('/') + Request.Route, content, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (!Request.Native)
        {
            var copy = new ByteArrayContent(bytes);
            copy.Headers.ContentType = response.Content.Headers.ContentType;
            Complete(new HttpResponseMessage(response.StatusCode) { Content = copy });
        }
        var text = Encoding.UTF8.GetString(bytes);
        if (!response.IsSuccessStatusCode) throw new ImageApiException(response.StatusCode, ImageClient.ErrorText(text));
        var json = JObject.Parse(text);
        if (Request.Native)
        {
            var id = (string?)json["id"] ?? throw new JsonException("Missing job id");
            var url = baseUrl.TrimEnd('/') + "/sdcpp/v1/jobs/" + Uri.EscapeDataString(id);
            try
            {
                string? previous = null;
                while (true)
                {
                    using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    poll.CancelAfter(TimeSpan.FromMinutes(5));
                    using var result = await local.GetAsync(url, poll.Token).ConfigureAwait(false);
                    result.EnsureSuccessStatusCode();
                    json = JObject.Parse(await result.Content.ReadAsStringAsync().ConfigureAwait(false));
                    json["id"] = Handle;
                    var key = ImageJobProgress.PreviewKey(json);
                    var current = ImageJobProgress.Parse(json, key != previous);
                    previous = key;
                    progress.Report(current);
                    _status = Encoding.UTF8.GetBytes(json.ToString(Formatting.None));
                    if (current.Status == "completed") break;
                    if (current.Status == "failed") throw new ImageApiException(HttpStatusCode.OK, ImageClient.ErrorText(json.ToString()));
                    if (current.Status == "cancelled") throw new OperationCanceledException(ct);
                    await Task.Delay(350, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                await new ImageClient(local, baseUrl).CancelJobAsync(id).ConfigureAwait(false);
                throw;
            }
        }
        return new ImageResult(ImageClient.ParseImages(json), Request.Route, sw.Elapsed, null);
    }
}
