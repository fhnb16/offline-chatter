using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Newtonsoft.Json;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Images;
using OfflineChatter.Localization;
using OfflineChatter.Rendering;

namespace OfflineChatter.ViewModels;

public sealed partial class ImagesViewModel
{
    private async Task<HttpResponseMessage> HandleApiAsync(string method, string target, string type, byte[] body, CancellationToken ct)
    {
        try
        {
            var route = target.Split('?')[0];
            var ui = Application.Current.Dispatcher;
            if (method == "GET" && route == "/sdapi/v1/progress")
                return await ui.InvokeAsync(() => ImageApiCall.Json(new
                {
                    progress = IsGenerating ? ProgressValue / 100 : 0, eta_relative = 0,
                    state = new { job_count = _queue.Jobs.Count(j => !j.Finished) }
                }));
            if (method == "GET" && route is "/v1/models" or "/health" or "/sdapi/v1/sd-models")
            {
                if (_s.ImageServer.State != ServerState.Ready) return ImageApiCall.Error(L.Get("Img_EngineBusy"), 503);
                return await _s.LocalHttp.GetAsync(_s.ImageServer.BaseUrl.TrimEnd('/') + route, ct);
            }
            // Only a native caller holding its random handle can stop that job. No global /interrupt route.
            var match = Regex.Match(route, @"\A/sdcpp/v1/jobs/([a-f0-9]{32})(/cancel)?\z");
            if (match.Success && method == (match.Groups[2].Success ? "POST" : "GET"))
            {
                return await ui.InvokeAsync(() =>
                {
                    var q = _queue.Jobs;
                    var job = q.FirstOrDefault(j => j.Input.Api?.Handle == match.Groups[1].Value);
                    if (job?.Input.Api is not { } call || !call.Request.Native || job.Finished && call.RetainedBytes == 0)
                        return ImageApiCall.Error(L.Get("ImgWeb_Gone"), 404);
                    if (method == "POST" && !job.Finished)
                    {
                        CancelJob(job.Id);
                        return ImageApiCall.Json(new { id = call.Handle, status = "cancelled" });
                    }
                    return call.Status(q.TakeWhile(j => j != job).Count(j => !j.Finished));
                });
            }
            if (!ImageApiRequest.IsGeneration(method, route))
                return ImageApiCall.Error(L.Get("Img_ApiRoute"), 404);
            if (body.Length == 0 || !MediaTypeHeaderValue.TryParse(type, out var media) ||
                !(media.MediaType == "application/json" || media.MediaType == "multipart/form-data" && route == "/v1/images/edits"))
                return ImageApiCall.Error(L.Get("ImgWeb_Invalid"), 400);

            var model = _s.ActiveImageModel;
            if (model == null || !model.IsReady) return ImageApiCall.Error(L.Get("Img_NoModel"), 503);
            var request = new ImageApiRequest(route, type, body);
            var p = request.Describe(model);
            var call = new ImageApiCall(request, !request.Native);
            var reply = request.Native ? null : call.Response;
            var input = new InputSnapshot(Array.Empty<GenImage>(), null, null, null, false, 0, 1, false, 512);
            var generation = new Generation(model, p, input, "none", 1, false, Api: call);
            if (!await ui.InvokeAsync(() => !ct.IsCancellationRequested && Enqueue(generation, false)))
                return ImageApiCall.Error(L.Get("Img_QueueFull"), 429);
            if (reply == null) return ImageApiCall.Json(new { id = call.Handle, status = "queued" }, 202);
            using var registration = ct.Register(() => call.Complete(ImageApiCall.Error(L.Get("Img_Canceled"), 503)));
            return await reply;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or InvalidCastException or OverflowException)
        { return ImageApiCall.Error(L.Get("ImgWeb_Invalid"), 400); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException)
        { return ImageApiCall.Error(L.Get("Img_EngineBusy"), 503); }
    }

    private void TrimApiResults()
    {
        long used = 0;
        foreach (var job in _queue.Jobs.Reverse())
        {
            if (!job.Finished || job.Input.Api is not { } call) continue;
            if (used > 0 && used + call.RetainedBytes > 64L * 1024 * 1024) call.Expire();
            else used += call.RetainedBytes;
        }
    }
}
