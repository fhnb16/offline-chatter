using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Newtonsoft.Json;
using OfflineChatter.Core.Images;
using OfflineChatter.Localization;
using OfflineChatter.Rendering;

namespace OfflineChatter.ViewModels;

public sealed partial class ImagesViewModel
{
    internal void EnsureWebGallery()
    {
        if (!_galleryLoaded && !_loadingGallery) _ = LoadGalleryAsync();
    }

    private static HttpResponseMessage Bytes(byte[] data, string type)
    {
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    internal static HttpResponseMessage? WebAsset(string target)
    {
        var type = target switch
        {
            "/" => "text/html; charset=utf-8",
            "/app.css" => "text/css",
            "/app.js" or "/sw.js" => "text/javascript; charset=utf-8",
            "/manifest.webmanifest" => "application/manifest+json",
            "/192.png" or "/512.png" or "/180.png" => "image/png",
            _ => null,
        };
        if (type == null) return null;
        var name = target == "/" ? "index.html" : target.Substring(1);
        using var stream = typeof(ImagesViewModel).Assembly.GetManifestResourceStream("ImageWeb." + name);
        if (stream == null) return null;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var data = memory.ToArray();
        if (name == "index.html" || name == "app.js")
        {
            var pattern = name == "index.html" ? @"\{\{(\w+)\}\}" : @"'\{\{(\w+)\}\}'";
            var text = Regex.Replace(Encoding.UTF8.GetString(data), pattern, m =>
            {
                var value = L.Get(m.Groups[1].Value);
                return name == "index.html" ? WebUtility.HtmlEncode(value) : JsonConvert.ToString(value);
            });
            data = Encoding.UTF8.GetBytes(text);
        }
        return Bytes(data, type);
    }

    private static HttpResponseMessage Json(object data, int code = 200) =>
        new((HttpStatusCode)code) { Content = new StringContent(JsonConvert.SerializeObject(data), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Problem(string key, int code = 400) => Json(new { error = L.Get(key) }, code);

    internal async Task<HttpResponseMessage> HandleWebAsync(string method, string target, byte[] body, CancellationToken ct)
    {
        try
        {
            var ui = Application.Current.Dispatcher;
            if (method == "GET" && target == "/api/options")
            {
                var models = _s.ImageModels.Models.Where(m => m.IsReady).Select(m =>
                {
                    var p = m.Preset;
                    var defaults = new ImageGenParams();
                    defaults.ApplyPreset(p);
                    return new { m.Id, m.DisplayName, defaults, p.SizeMultiple, p.RoundTo, p.SupportsRefImages, p.SupportsImg2Img,
                        p.SupportsAlpha, p.SupportsPromptImages, p.NativeEditSide, aspects = Ratios.Select(r =>
                        {
                            var (width, height) = ImagePresets.SizeFor(p, r.w, r.h);
                            return new { r.w, r.h, width, height };
                        }).ToArray() };
                }).ToArray();
                var settings = _s.Settings.Current.Images;
                await _loraScan;
                var loras = await ui.InvokeAsync(() => Loras.Select(l => l.Value).ToArray());
                return Json(new { models, loras, privateAccess = !settings.WebOpen, settings.ActiveModelId, settings.KeepAspect, ImageInputPolicy.LongSidePresets, settings.PreviewMode, settings.PreviewInterval,
                    settings.AutoVaeTiling, settings.VaeTileSize, settings.LimitInputSize, ImagePresets.Samplers, ImagePresets.Schedulers,
                    caches = CacheModes.Select(x => x.Value), engine = _s.ImageEngines.Active != null, esrgan = Esrgan.IsInstalled });
            }
            if (method == "POST" && target == "/api/state")
            {
                var owner = Encoding.ASCII.GetString(body);
                return Json(await ui.InvokeAsync(() => WebState(owner)));
            }
            if (method == "GET" && Regex.IsMatch(target, @"\A/api/gallery(?:/[0-9a-f]{32})?\z"))
            {
                var cursor = target.Length == 12 ? null : target.Substring(13);
                var page = _index.Page(_s.ImagesFolder, cursor, GalleryLimit, true, ct);
                return Json(new
                {
                    items = page.Items.Where(f => SafeOutput(f.Path) && ReadSidecar(f.Path)?.Params != null)
                        .Select(f => new { id = f.Id, f.Caption }).ToArray(),
                    next = page.HasMore ? page.Items.Last().Id : null
                });
            }
            if (method == "POST" && target.StartsWith("/api/job-thumb/", StringComparison.Ordinal))
            {
                var match = Regex.Match(target, @"\A/api/job-thumb/([a-f0-9]{32})/([0-9]|1[01])\z");
                if (!match.Success) return Problem("ImgWeb_Gone", 404);
                var index = int.Parse(match.Groups[2].Value);
                var owner = Encoding.ASCII.GetString(body);
                var inputs = await ui.InvokeAsync(() => _queue.Jobs
                    .FirstOrDefault(j => j.Id == match.Groups[1].Value && j.Input.Owner != null && j.Input.Owner == owner)?.Input.Inputs);
                if (inputs == null) return Problem("Img_ForeignJob", 403);
                ct.ThrowIfCancellationRequested();
                var thumb = InputThumbnail(inputs, index);
                return thumb == null ? Problem("ImgWeb_Gone", 404) : Bytes(thumb, "image/png");
            }
            if (method == "GET" && target == "/api/preview")
            {
                var image = await ui.InvokeAsync(() => LivePreview);
                if (image != null) return Bytes(ImagePrep.EncodePng(image), "image/png");
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (method == "GET" && Regex.IsMatch(target, @"\A/api/(thumb|image|params)/[a-f0-9]{32}\z"))
            {
                var id = target.Substring(target.LastIndexOf('/') + 1);
                var item = await ui.InvokeAsync(() => Gallery.FirstOrDefault(g => g.WebId == id && IsOutput(g)));
                var path = item?.Path ?? _index.Resolve(id)?.Path;
                if (path == null || !SafeOutput(path)) return Problem("ImgWeb_Gone", 404);
                if (item == null)
                {
                    var sidecar = ReadSidecar(path);
                    if (sidecar?.Params == null) return Problem("ImgWeb_Gone", 404);
                    item = new GalleryItem(path, null, sidecar.Params, null);
                }
                if (target.StartsWith("/api/params/", StringComparison.Ordinal))
                {
                    var p = item.Params!;
                    var json = Newtonsoft.Json.Linq.JObject.FromObject(p);
                    json["Seed"] = p.Seed.ToString();
                    return Json(json);
                }
                if (target.StartsWith("/api/thumb/", StringComparison.Ordinal) && (item.Thumb ?? GalleryThumb(item.Path)) is { } thumb)
                    return Bytes(ImagePrep.EncodePng(thumb), "image/png");
                ct.ThrowIfCancellationRequested();
                var content = new StreamContent(new FileStream(item.Path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 81920, true));
                content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            if (method == "POST" && Regex.IsMatch(target, @"\A/api/(cancel|repeat|repeat-same)/[a-f0-9]{32}\z"))
            {
                var id = target.Substring(target.LastIndexOf('/') + 1);
                return await ui.InvokeAsync(async () =>
                {
                    ct.ThrowIfCancellationRequested();
                    var job = _queue.Jobs.FirstOrDefault(j => j.Id == id);
                    if (job?.Input.Owner == null || job.Input.Owner != Encoding.ASCII.GetString(body))
                        return Problem("Img_ForeignJob", 403);
                    if (target.StartsWith("/api/cancel/", StringComparison.Ordinal))
                        return CancelJob(id) ? Json(new { }) : Problem("ImgWeb_Gone", 409);
                    if (!job.Finished) return Problem("ImgWeb_Gone", 409);
                    return await RepeatJobAsync(job, target.StartsWith("/api/repeat-same/", StringComparison.Ordinal))
                        ? Json(new { }, 202) : Problem("Img_QueueFull", 429);
                }).Task.Unwrap();
            }
            if (method == "POST" && target == "/api/jobs") return await SubmitWebAsync(body, ct);
            return Problem("ImgWeb_Gone", 404);
        }
        catch (FileNotFoundException) { return Problem("ImgWeb_Gone", 404); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or NotSupportedException)
        { return Problem("ImgWeb_Invalid"); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return Problem("ImgWeb_Gone", 500); }
    }

    private static bool IsOutput(GalleryItem item) => item.Params != null &&
        Regex.IsMatch(Path.GetFileName(item.Path), @"\A[0-9]{6,9}--?[0-9]+-[0-9]+\.png\z");

    private bool SafeOutput(string path)
    {
        var file = new FileInfo(path);
        var day = file.Directory;
        return day?.Parent != null && day.Parent.FullName.TrimEnd('\\').Equals(Path.GetFullPath(_s.ImagesFolder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            && Regex.IsMatch(day.Name, @"\A\d{4}-\d{2}-\d{2}\z") && file.Exists
            && ((day.Attributes | file.Attributes) & FileAttributes.ReparsePoint) == 0;
    }

    // Decode and re-encode on the request thread. Never send the original file or its metadata.
    private static byte[]? InputThumbnail(InputSnapshot inputs, int index)
    {
        GenImage? image = null;
        if (inputs.Init != null && index == 0) image = inputs.Init;
        else
        {
            if (inputs.Init != null) index--;
            if (index < inputs.Refs.Count) image = inputs.Refs[index];
            else if (index == inputs.Refs.Count && inputs.Mask is { } mask && PngMeta.ReadSize(mask) is { } size)
                image = new GenImage(mask, size.width, size.height, false);
        }
        if (image == null) return null;
        var thumbnail = QueueThumbnail(image, 160);
        return thumbnail == null ? null : ImagePrep.EncodePng(thumbnail);
    }

    private object WebState(string owner) => new
    {
        paused = _queue.Paused, esrgan = UpscaleReady,
        jobs = _queue.Jobs.Select(j => new
        {
            mine = j.Input.Owner != null && j.Input.Owner == owner, origin = Origin(j.Input), j.Id, j.Attempt, j.MaxAttempts, j.RetryAt,
            upscale = j.Input.Upscale?.Scale, kind = j.State.ToString(), state = L.Get("Enum_ImageJobState_" + j.State), j.Finished,
            j.Input.Parameters.Width, j.Input.Parameters.Height,
            attachments = j.Input.Owner != null && j.Input.Owner == owner
                ? j.Input.Inputs.Refs.Count + (j.Input.Inputs.Init == null ? 0 : 1) + (j.Input.Inputs.Mask == null ? 0 : 1) : 0,
            output = j.State == ImageJobState.Completed
                ? Gallery.Take(GalleryLimit).Where(g => g.JobKey == j.Input.Key && IsOutput(g)).Select(g => new { id = g.WebId, g.Caption }).FirstOrDefault()
                : null,
            active = j == _queue.Active, Prompt = JobTitle(j.Input), j.Input.Model.DisplayName, seed = j.Input.Parameters.Seed.ToString(),
            error = j.Error == null ? null : Regex.Replace(j.Error.Split('\n')[0], @"(?i)([a-z]:\\|\\\\).*", "…")
        }).ToArray(),
        gallery = Gallery.Where(IsOutput).Take(GalleryLimit).Select(g => new { id = g.WebId, g.Caption }).ToArray(),
        progress = (int)ProgressValue, ProgressText, Status, preview = ShowLivePreview,
    };

    private async Task<HttpResponseMessage> SubmitWebAsync(byte[] body, CancellationToken ct)
    {
        var data = JsonConvert.DeserializeObject<ImageWebRequest>(Encoding.UTF8.GetString(body),
            new JsonSerializerSettings { MaxDepth = 10, CheckAdditionalContent = true, MissingMemberHandling = MissingMemberHandling.Error });
        if (data?.Owner == null || !Guid.TryParseExact(data.Owner, "N", out _)) return Problem("ImgWeb_Invalid");
        var ui = Application.Current.Dispatcher;
        if (data.Upscale != null && !Esrgan.IsInstalled) return Problem("Img_UpscaleMissing");
        if (data.UpscaleOnly)
        {
            if (data.ValidateUpscaleInput() is { } issue) return Problem(issue);
            ct.ThrowIfCancellationRequested();
            var job = UpscaleJob(ImagePrep.FromBytes(data.Init!), data.Upscale!, null, data.Owner);
            return await ui.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                return Enqueue(job, data.Retry) ? Json(new { }, 202) : Problem("Img_QueueFull", 429);
            });
        }
        var model = _s.ImageModels.Find(data.Model);
        if (model == null || !model.IsReady) return Problem("Img_NoModel");
        if (_s.ImageEngines.Active == null) return Problem("Img_NoEngine");
        var loras = await ui.InvokeAsync(() => Loras.Select(x => x.Value).ToArray());
        if (data.Validate(model, loras) is { } problem) return Problem(problem);
        var p = data.Params;
        var refs = data.Refs.Select(ImagePrep.FromBytes).ToArray();
        var init = data.Init == null ? null : ImagePrep.FromBytes(data.Init);
        if (data.Mask != null && ImagePrep.Decode(data.Mask) == null) return Problem("ImgWeb_Inputs");
        var inputs = new InputSnapshot(refs, null, init, data.Mask, data.LimitSize,
            ImageInputPolicy.RefMaxSide(refs.Length, p.SizeScale == 2),
            model.Preset.SizeMultiple >= 32 ? model.Preset.SizeMultiple : 1, data.AutoTiling, data.TileSize);
        return await ui.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (p.Seed < 0) p.Seed = _seeds.Next();
            var job = new Generation(model, p, inputs, data.Preview, data.Interval, data.FitToVram, data.Force, Owner: data.Owner, Upscale: data.Upscale);
            return Enqueue(job, data.Retry) ? Json(new { }, 202) : Problem("Img_QueueFull", 429);
        });
    }
}
