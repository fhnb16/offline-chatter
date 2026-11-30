using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Storage;

namespace OfflineChatter.Core.Net;

public sealed class ProviderRelaySettings
{
    public bool Enabled { get; set; }
    public int Port { get; set; } = 8082;
    public string? ProviderId { get; set; }
    public string KeyProtected { get; set; } = string.Empty;
}

/// <summary>Authenticated loopback forwarding to a provider chosen in the app, with a fixed endpoint allowlist.</summary>
public sealed class ProviderRelay : IDisposable
{
    private readonly AuthProxy _proxy;
    private readonly HttpService _http;
    private readonly ChatGptAuth _auth;
    private readonly ProviderConfig _provider;

    public ProviderRelay(int port, Func<string> key, HttpService http, ChatGptAuth auth, ProviderConfig provider)
    {
        _http = http;
        _auth = auth;
        _provider = provider;
        _proxy = new AuthProxy(port, key, SendAsync);
    }

    public string? Start() => _proxy.Start();
    public void Dispose() => _proxy.Dispose();

    private async Task<HttpResponseMessage> SendAsync(AuthProxy.RequestHead request, byte[] body, CancellationToken ct)
    {
        var target = UpstreamPath(request.Method, request.Target, _provider.IsChatGpt);
        if (target == null) return Error(HttpStatusCode.NotFound, "This route is not available for the selected provider");
        if (!_provider.Enabled) return Error(HttpStatusCode.ServiceUnavailable, "The provider is disabled");
        var root = _provider.IsChatGpt ? ChatGptAuth.Api : _provider.BaseUrl.TrimEnd('/');
        if (!Uri.TryCreate(root, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.Fragment.Length != 0 || uri.Query.Length != 0 || uri.UserInfo.Length != 0 ||
            (uri.IsLoopback && uri.Port == _proxy.Port))
            return Error(HttpStatusCode.BadGateway, "Invalid provider base URL");
        try
        {
            var completion = _provider.IsChatGpt && request.Target == "/v1/chat/completions";
            var stream = false;
            string? model = null;
            if (_provider.IsChatGpt && request.Method == "POST")
            {
                var json = JObject.Parse(Encoding.UTF8.GetString(body));
                stream = json["stream"]?.Type == JTokenType.Boolean && (bool)json["stream"]!;
                var payload = completion ? ResponsesCompatibility.ConvertRequest(json) : PrepareChatGptBody(json);
                if (payload == null) return Error(HttpStatusCode.BadRequest, "Supply a model and a supported message array");
                model = (string)payload["model"]!;
                if (!_provider.GetChatModels().Contains(model, StringComparer.Ordinal))
                    return Error(HttpStatusCode.BadRequest, "Select this ChatGPT model in API providers");
                body = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
            }
            var key = _provider.IsChatGpt ? await _auth.GetAccessTokenAsync(_provider, ct).ConfigureAwait(false)
                : Secrets.UnprotectOrEmpty(_provider.ApiKeyProtected);
            var http = _http.WithRoute(_provider.NetworkRoute, allowRedirects: false);
            var response = await http.SendAsync(() =>
            {
                var message = new HttpRequestMessage(new HttpMethod(request.Method), root + target);
                if (!string.IsNullOrEmpty(key)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                if (request.Method == "POST")
                {
                    message.Content = new ByteArrayContent(body);
                    var type = request.Headers.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
                    message.Content.Headers.ContentType = !_provider.IsChatGpt && MediaTypeHeaderValue.TryParse(type, out var contentType)
                        ? contentType : new MediaTypeHeaderValue("application/json");
                }
                return message;
            }, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (_provider.IsChatGpt && request.Method == "GET" && response.IsSuccessStatusCode)
            {
                using (response)
                {
                    var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(ChatGptModelList(JObject.Parse(text), _provider.GetChatModels()).ToString(Formatting.None),
                            Encoding.UTF8, "application/json"),
                    };
                }
            }
            return completion ? await ResponsesCompatibility.ConvertResponseAsync(response, model!, stream, ct).ConfigureAwait(false) : response;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return Error(HttpStatusCode.BadRequest, "Invalid JSON payload"); }
        catch (OfflineModeException) { return Error(HttpStatusCode.ServiceUnavailable, "Offline mode is enabled"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        { return Error(HttpStatusCode.BadGateway, "The configured provider could not complete the request"); }
    }

    internal static string? UpstreamPath(string method, string path, bool chatGpt) => (method, path) switch
    {
        ("GET", "/v1/models") => "/models",
        ("POST", "/v1/responses") => "/responses",
        ("POST", "/v1/chat/completions") => chatGpt ? "/responses" : "/chat/completions",
        ("POST", "/v1/images/generations") when !chatGpt => "/images/generations",
        ("POST", "/v1/images/edits") when !chatGpt => "/images/edits",
        _ => null,
    };

    internal static JObject? PrepareChatGptBody(JObject body)
    {
        if (body["model"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)body["model"]) || body["input"] is not JArray input ||
            input.Count == 0 || input.Any(item => item.Type != JTokenType.Object || (string?)item["role"] is not ("user" or "assistant" or "developer")))
            return null;
        var payload = new JObject { ["model"] = body["model"], ["input"] = input, ["stream"] = true, ["store"] = false };
        if (body["instructions"] is { Type: JTokenType.String } instructions) payload["instructions"] = instructions;
        return payload;
    }

    internal static JObject ChatGptModelList(JObject body, IEnumerable<string> selected)
    {
        var names = new HashSet<string>(selected, StringComparer.Ordinal);
        var models = (body["models"] as JArray ?? new JArray()).OfType<JObject>()
            .Where(model => (string?)model["visibility"] == "list" && (string?)model["slug"] is { } id && names.Contains(id))
            .Select(model => new JObject
            {
                ["id"] = model["slug"], ["object"] = "model", ["owned_by"] = "openai", ["created"] = 0,
            });
        return new JObject { ["object"] = "list", ["data"] = new JArray(models) };
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string message) => new(status)
    {
        Content = new StringContent(new JObject { ["error"] = new JObject { ["message"] = message } }.ToString(Formatting.None),
            Encoding.UTF8, "application/json"),
    };
}
