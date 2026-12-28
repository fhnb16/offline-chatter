using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Tools;

namespace OfflineChatter.Core.Chat;

/// <summary>Запрос к модели.</summary>
public sealed class ChatRequest
{
    public string? Model { get; set; }
    public List<ChatMessage> Messages { get; set; } = new();
    public double? Temperature { get; set; }
    public double? TopP { get; set; }
    public int? TopK { get; set; }
    public double? MinP { get; set; }
    public double? RepeatPenalty { get; set; }
    public int? MaxTokens { get; set; }
    public int? Seed { get; set; }

    /// <summary>Упрощённо: true — средний уровень размышлений, false — выключить, null — как решит модель.</summary>
    public bool? Thinking
    {
        get => Reasoning switch { ReasoningLevel.Auto => null, ReasoningLevel.Off => false, _ => true };
        set => Reasoning = value switch { null => ReasoningLevel.Auto, true => ReasoningLevel.Medium, false => ReasoningLevel.Off };
    }

    /// <summary>Уровень размышлений.</summary>
    public ReasoningLevel Reasoning { get; set; } = ReasoningLevel.Auto;

    /// <summary>Как модель включает размышления (Auto — определить).</summary>
    public ReasoningStyle ReasoningStyle { get; set; } = ReasoningStyle.Auto;

    /// <summary>Шаблон чата модели (из /props llama-server) — для точного определения стиля.</summary>
    public string? ChatTemplate { get; set; }

    /// <summary>Описания инструментов в формате OpenAI (этап 9).</summary>
    public JArray? Tools { get; set; }

    /// <summary>Слот llama-server (для сохранения KV-кэша чата).</summary>
    public int? SlotId { get; set; }
}

/// <summary>Порция потокового ответа.</summary>
public sealed class ChatDelta
{
    public string? Content { get; set; }
    public string? Reasoning { get; set; }
    public List<ToolCall>? ToolCalls { get; set; }
}

public sealed class ChatResult
{
    // Текст копится в StringBuilder (дописывать к строке по токену — O(n²)); строка строится при чтении и кэшируется
    private readonly StringBuilder _content = new();
    private readonly StringBuilder _reasoning = new();
    private string? _contentText, _reasoningText;
    private readonly object _gate = new();
    private volatile ChatGptPlanLimits? _chatGptLimits;

    public string Content
    {
        get { lock (_gate) return _contentText ??= _content.ToString(); }
        set { lock (_gate) { _content.Clear().Append(value); _contentText = value ?? string.Empty; } }
    }

    public string Reasoning
    {
        get { lock (_gate) return _reasoningText ??= _reasoning.ToString(); }
        set { lock (_gate) { _reasoning.Clear().Append(value); _reasoningText = value ?? string.Empty; } }
    }

    internal int ContentLength { get { lock (_gate) return _content.Length; } }
    internal int ReasoningLength { get { lock (_gate) return _reasoning.Length; } }

    internal void AppendContent(string text)
    {
        lock (_gate) { _content.Append(text); _contentText = null; }
    }

    internal void AppendReasoning(string text)
    {
        lock (_gate) { _reasoning.Append(text); _reasoningText = null; }
    }

    public List<ToolCall> ToolCalls { get; } = new();
    public GenerationStats Stats { get; } = new();
    public ChatGptPlanLimits? ChatGptLimits { get => _chatGptLimits; internal set => _chatGptLimits = value; }
}

/// <summary>
/// Клиент OpenAI-совместимого /chat/completions со стримингом (SSE).
/// Работает и с локальным llama-server (timings, reasoning_content, chat_template_kwargs), и с облачными API.
/// </summary>
public sealed class ChatClient
{
    private const string ToolNamespace = "offline_chatter";
    private readonly Func<Func<HttpRequestMessage>, HttpCompletionOption, CancellationToken, Task<HttpResponseMessage>> _send;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly ProviderQuirks _quirks;
    private readonly string _providerName;
    private Func<CancellationToken, Task<string>>? _chatGptToken;
    private readonly Dictionary<string, JArray> _responsesToolSteps = new(StringComparer.Ordinal);
    public bool UsesResponsesApi => _chatGptToken != null;
    public Dictionary<string, string> ModelNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Сколько ждать очередную порцию потока, прежде чем считать соединение зависшим.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Сколько ждать первую порцию. Для локального llama-server долгая обработка промпта — молчание: по умолчанию 600 с,
    /// для облаков — как <see cref="IdleTimeout"/>.
    /// </summary>
    public TimeSpan? FirstChunkTimeout { get; set; }

    private TimeSpan EffectiveFirstChunkTimeout => FirstChunkTimeout ?? (_quirks.IsLlamaCpp ? TimeSpan.FromSeconds(600) : IdleTimeout);

    private Stream WithIdleTimeout(Stream stream) => new IdleTimeoutStream(stream, EffectiveFirstChunkTimeout, IdleTimeout);

    /// <param name="send">Отправка запроса: для облаков — через HttpService (прокси, TLS-уровни), для локального сервера — прямой HttpClient.</param>
    public ChatClient(Func<Func<HttpRequestMessage>, HttpCompletionOption, CancellationToken, Task<HttpResponseMessage>> send,
        string baseUrl, string? apiKey, ProviderQuirks quirks, string providerName)
    {
        _send = send;
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        _quirks = quirks;
        _providerName = providerName;
    }

    public static ChatClient ForHttpService(HttpService http, string baseUrl, string? apiKey, ProviderQuirks quirks, string name) =>
        new(http.SendAsync, baseUrl, apiKey, quirks, name);

    public static ChatClient ForLocal(HttpClient client, string baseUrl, string? apiKey, string name, bool modular = false) =>
        new((make, opt, ct) => client.SendAsync(make(), opt, ct), baseUrl, apiKey,
            modular ? new ProviderQuirks { SupportsTopK = true, SupportsMinP = true, EchoReasoning = true } : ProviderPresets.LocalLlama, name)
        { FirstChunkTimeout = modular ? TimeSpan.FromMinutes(10) : null };

    public static ChatClient ForChatGpt(HttpService http, Func<CancellationToken, Task<string>> token, string name) =>
        ForChatGpt(http.SendAsync, token, name);

    internal static ChatClient ForChatGpt(Func<Func<HttpRequestMessage>, HttpCompletionOption, CancellationToken, Task<HttpResponseMessage>> send,
        Func<CancellationToken, Task<string>> token, string name) =>
        new(send, ChatGptAuth.Api, null, ProviderPresets.Get("chatgpt").Quirks, name) { _chatGptToken = token };

    public JObject BuildBody(ChatRequest r, bool stream)
    {
        if (UsesResponsesApi) return BuildResponsesBody(r, _responsesToolSteps);
        var body = new JObject { ["stream"] = stream };
        if (!string.IsNullOrEmpty(r.Model)) body["model"] = r.Model;
        // Рассуждения возвращаем модели только внутри текущего цикла инструментов (после последнего вопроса):
        // так её учили, и без них Qwen 3.x после результата инструмента сбивается с формата ответа
        var lastUser = r.Messages.FindLastIndex(m => m.Role == ChatRole.User);
        body["messages"] = new JArray(r.Messages.Select((m, i) => SerializeMessage(m, echoReasoning: _quirks.EchoReasoning && i > lastUser)));
        if (r.Temperature is { } t && _quirks.SupportsTemperature) body["temperature"] = t;
        if (r.TopP is { } tp && _quirks.SupportsTemperature) body["top_p"] = tp;
        if (r.TopK is { } tk && _quirks.SupportsTopK) body["top_k"] = tk;
        if (r.MinP is { } mp && _quirks.SupportsMinP) body["min_p"] = mp;
        if (r.RepeatPenalty is { } rp && _quirks.IsLlamaCpp && Math.Abs(rp - 1.0) > 1e-6) body["repeat_penalty"] = rp;
        if (r.MaxTokens is > 0) body[_quirks.MaxTokensField] = r.MaxTokens;
        if (r.Seed is { } seed) body["seed"] = seed;
        if (stream && _quirks.IncludeUsage) body["stream_options"] = new JObject { ["include_usage"] = true };
        if (r.Tools is { Count: > 0 } && _quirks.SupportsTools) body["tools"] = r.Tools;
        if (_quirks.IsLlamaCpp)
        {
            body["cache_prompt"] = true;
            // timings в каждом чанке: число токенов и скорость видны во время генерации и не теряются при остановке
            body["timings_per_token"] = stream;
            if (r.SlotId is { } slot) body["id_slot"] = slot;
        }
        AppliedReasoningStyle = Reasoning.Apply(body, r.ReasoningStyle, r.Reasoning, r.Model, r.ChatTemplate, _quirks.IsLlamaCpp, _baseUrl);
        return body;
    }

    internal static JObject BuildResponsesBody(ChatRequest request, IReadOnlyDictionary<string, JArray>? toolSteps = null)
    {
        var input = new JArray();
        foreach (var message in ToolHistory.ForRequest(request.Messages, string.Empty))
        {
            if (message.Role == ChatRole.Tool)
            {
                input.Add(new JObject { ["type"] = "function_call_output", ["call_id"] = message.ToolCallId, ["output"] = message.Content });
                continue;
            }
            // В рамках текущей генерации повторяем исходные элементы Responses, включая зашифрованные рассуждения.
            if (message.ToolCalls.Count > 0 && toolSteps?.TryGetValue(message.ToolCalls[0].Id, out var step) == true &&
                step.Where(item => (string?)item["type"] == "function_call").Select(item => (string?)item["call_id"])
                    .SequenceEqual(message.ToolCalls.Select(call => call.Id), StringComparer.Ordinal))
            {
                foreach (var item in step) input.Add(item.DeepClone());
                continue;
            }
            var role = message.Role == ChatRole.System ? "developer" : message.Role.ToString().ToLowerInvariant();
            var text = message.Content;
            foreach (var file in message.Attachments.Where(a => a.Kind == AttachmentKind.Text))
                text += $"\n\n--- {file.Name} ---\n{file.Data}";
            JToken content = new JValue(text);
            if (message.Role == ChatRole.User && message.Attachments.Any(a => a.Kind == AttachmentKind.Image))
            {
                var parts = new JArray();
                if (text.Length > 0) parts.Add(new JObject { ["type"] = "input_text", ["text"] = text });
                foreach (var image in message.Attachments.Where(a => a.Kind == AttachmentKind.Image))
                    parts.Add(new JObject { ["type"] = "input_image", ["image_url"] = image.DataUri, ["detail"] = "auto" });
                content = parts;
            }
            if (text.Length > 0 || content is JArray)
                input.Add(new JObject { ["role"] = role, ["content"] = content });

            foreach (var call in message.ToolCalls)
                input.Add(new JObject
                {
                    ["type"] = "function_call", ["namespace"] = ToolNamespace, ["call_id"] = call.Id,
                    ["name"] = call.Name, ["arguments"] = call.Arguments,
                });
        }
        var body = new JObject { ["model"] = request.Model, ["input"] = input, ["store"] = false, ["stream"] = true };
        if (request.Tools is { Count: > 0 } tools)
        {
            var functions = new JArray(tools.OfType<JObject>().Where(tool => (string?)tool["type"] == "function")
                .Select(tool => tool["function"]).OfType<JObject>().Select(function => new JObject
                {
                    ["type"] = "function", ["name"] = function["name"], ["description"] = function["description"],
                    ["parameters"] = function["parameters"], ["strict"] = false,
                }));
            if (functions.Count > 0)
                body["tools"] = new JArray(new JObject
                {
                    ["type"] = "namespace", ["name"] = ToolNamespace, ["tools"] = functions,
                    ["description"] = "Tools provided by Offline Chatter, including web research and other tools enabled by the user.",
                });
        }
        return body;
    }

    /// <summary>Какой стиль размышлений применился в последнем запросе (для подсказки в интерфейсе).</summary>
    public ReasoningStyle AppliedReasoningStyle { get; private set; }

    private JObject SerializeMessage(ChatMessage m, bool echoReasoning = false)
    {
        var o = new JObject { ["role"] = m.Role.ToString().ToLowerInvariant() };
        var images = m.Attachments.Where(a => a.Kind == AttachmentKind.Image).ToList();
        var texts = m.Attachments.Where(a => a.Kind == AttachmentKind.Text).ToList();
        var text = m.Content;
        foreach (var t in texts)
            text += $"\n\n--- {t.Name} ---\n```\n{t.Data}\n```";

        if (images.Count > 0 && _quirks.SupportsVision)
        {
            var parts = new JArray();
            if (!string.IsNullOrEmpty(text)) parts.Add(new JObject { ["type"] = "text", ["text"] = text });
            foreach (var img in images)
                parts.Add(new JObject { ["type"] = "image_url", ["image_url"] = new JObject { ["url"] = img.DataUri } });
            o["content"] = parts;
        }
        else
        {
            o["content"] = text;
        }

        if (m.Role == ChatRole.Assistant && m.ToolCalls.Count > 0)
        {
            o["tool_calls"] = new JArray(m.ToolCalls.Select(tc => new JObject
            {
                ["id"] = tc.Id,
                ["type"] = "function",
                ["function"] = new JObject { ["name"] = tc.Name, ["arguments"] = tc.Arguments },
            }));
            if (echoReasoning && !string.IsNullOrEmpty(m.Reasoning)) o["reasoning_content"] = m.Reasoning;
        }
        if (m.Role == ChatRole.Tool) o["tool_call_id"] = m.ToolCallId;
        return o;
    }

    /// <summary>Потоковая генерация. <paramref name="onDelta"/> вызывается из фонового потока.</summary>
    /// <param name="result">
    /// Куда складывать ответ. Вызывающий может передать свой объект: тогда текст, рассуждения и статистика
    /// (в том числе живые числа токенов) доступны во время генерации и остаются при остановке или ошибке.
    /// </param>
    public async Task<ChatResult> StreamAsync(ChatRequest request, Action<ChatDelta> onDelta, CancellationToken ct, ChatResult? result = null)
    {
        var body = BuildBody(request, stream: true);
        result ??= new ChatResult();
        result.ChatGptLimits = null;
        result.Stats.Provider = _providerName;
        result.Stats.Model = request.Model;
        var timing = new StreamTiming();
        try
        {
            if (_chatGptToken == null) await StreamCoreAsync(body.ToString(Formatting.None), onDelta, result, timing, ct).ConfigureAwait(false);
            else await StreamResponsesAsync(body, onDelta, result, timing, ct).ConfigureAwait(false);
        }
        finally
        {
            // И при остановке, и при обрыве связи: время, скорость и число токенов — по тому, что успело прийти
            FinishStats(request, result, timing);
        }
        return result;
    }

    private async Task StreamResponsesAsync(JObject body, Action<ChatDelta> onDelta, ChatResult result, StreamTiming timing, CancellationToken ct)
    {
        var token = await _chatGptToken!(ct).ConfigureAwait(false);
        using var response = await _send(() => new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/responses")
        {
            Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"),
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token), Accept = { new MediaTypeWithQualityHeaderValue("text/event-stream") } },
        }, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode || response.StatusCode == (HttpStatusCode)429)
            result.ChatGptLimits = ChatGptPlanLimits.Read(response.Headers);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new HttpStatusException(response.StatusCode, _baseUrl + "/responses", error);
        }
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var registration = ct.Register(() => { try { stream.Dispose(); } catch (IOException) { } });
        try
        {
            var reader = new SseReader(WithIdleTimeout(stream));
            while (await reader.ReadAsync(ct).ConfigureAwait(false) is { } next)
            {
                if (TryParseObject(next.Data) is not { } evt) continue;
                switch ((string?)evt["type"])
                {
                    case "codex.rate_limits":
                        if (ChatGptPlanLimits.ReadEvent(evt) is { HasData: true } limits)
                        {
                            var previous = result.ChatGptLimits;
                            result.ChatGptLimits = new ChatGptPlanLimits(limits.FiveHourRemaining ?? previous?.FiveHourRemaining,
                                limits.WeeklyRemaining ?? previous?.WeeklyRemaining);
                        }
                        break;
                    case "response.output_text.delta":
                    case "response.refusal.delta":
                        var text = (string?)evt["delta"];
                        if (string.IsNullOrEmpty(text)) break;
                        timing.FirstToken ??= timing.Clock.Elapsed.TotalMilliseconds;
                        result.AppendContent(text!);
                        onDelta(new ChatDelta { Content = text });
                        break;
                    case "response.completed":
                        var usage = evt["response"]?["usage"];
                        result.Stats.PromptTokens = Int(usage?["input_tokens"]) ?? 0;
                        result.Stats.CompletionTokens = Int(usage?["output_tokens"]) ?? 0;
                        result.Stats.CachedTokens = Int(usage?["input_tokens_details"]?["cached_tokens"]);
                        result.Stats.ReasoningTokens = Int(usage?["output_tokens_details"]?["reasoning_tokens"]);
                        if (evt["response"]?["output"] is JArray output && body["tools"]?[0]?["tools"] is JArray functions)
                            ReadResponsesToolCalls(output, functions, result);
                        result.Stats.FinishReason = result.ToolCalls.Count > 0 ? "tool_calls" : "stop";
                        return;
                    case "error":
                    case "response.failed":
                    case "response.incomplete":
                        var reason = evt["response"]?["error"]?["message"] ?? evt["response"]?["error"]?["code"]
                            ?? evt["response"]?["incomplete_details"]?["reason"] ?? evt["message"] ?? evt["type"];
                        throw new HttpRequestException("ChatGPT: " + reason);
                }
            }
            ct.ThrowIfCancellationRequested();
            throw new EndOfStreamException("ChatGPT stream ended without response.completed");
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is IOException or ObjectDisposedException or HttpRequestException)
        { throw new OperationCanceledException(ct); }
    }

    private void ReadResponsesToolCalls(JArray output, JArray functions, ChatResult result)
    {
        var offered = new HashSet<string?>(functions.Select(function => (string?)function["name"]), StringComparer.Ordinal);
        var calls = output.OfType<JObject>().Where(item => (string?)item["type"] == "function_call").ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            if ((string?)call["namespace"] is not (null or ToolNamespace) || (string?)call["status"] is not (null or "completed") ||
                (string?)call["name"] is not { Length: > 0 } name || !offered.Contains(name) ||
                (string?)call["call_id"] is not { Length: > 0 } id || !seen.Add(id) ||
                call["arguments"] is not JValue { Type: JTokenType.String, Value: string arguments }) continue;
            result.ToolCalls.Add(new ToolCall { Id = id, Name = name, Arguments = arguments });
        }
        if (result.ToolCalls.Count > 0 && result.ToolCalls.Count == calls.Count)
            _responsesToolSteps[result.ToolCalls[0].Id] = new JArray(output.OfType<JObject>().Where(item =>
                (string?)item["type"] is "message" or "function_call" ||
                (string?)item["type"] == "reasoning" && (string?)item["encrypted_content"] is { Length: > 0 }));
    }

    /// <summary>Вызов инструмента в процессе сборки: аргументы приходят по кусочкам, копим в StringBuilder.</summary>
    private sealed class ToolAcc
    {
        public readonly ToolCall Call = new() { Arguments = string.Empty };
        public readonly StringBuilder Args = new();
    }

    private sealed class StreamTiming
    {
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public double? FirstToken;
        public double? ReasoningEnd;
    }

    private void FinishStats(ChatRequest request, ChatResult result, StreamTiming timing)
    {
        var s = result.Stats;
        s.TotalMs = timing.Clock.Elapsed.TotalMilliseconds;
        s.TimeToFirstTokenMs = timing.FirstToken ?? s.TotalMs;
        if (timing.ReasoningEnd is { } re) s.ReasoningMs = re - (timing.FirstToken ?? 0);
        else if (result.Reasoning.Length > 0) s.ReasoningMs = s.TotalMs - (timing.FirstToken ?? 0);

        // Провайдер не прислал usage (не умеет, выключено или поток оборван) — оцениваем по тексту
        var generated = result.Content.Length > 0 || result.Reasoning.Length > 0 || result.ToolCalls.Count > 0;
        if (s.CompletionTokens <= 0 && generated)
        {
            s.CompletionTokens = TokenEstimator.Estimate(result.Content) + TokenEstimator.Estimate(result.Reasoning)
                                 + result.ToolCalls.Sum(t => TokenEstimator.Estimate(t.Name) + TokenEstimator.Estimate(t.Arguments));
            s.Estimated = true;
        }
        if (s.PromptTokens <= 0 && timing.FirstToken != null)
        {
            s.PromptTokens = TokenEstimator.EstimatePrompt(request.Messages);
            s.Estimated = true;
        }

        // Облачные API не присылают timings — считаем скорость на клиенте
        if (s.TokensPerSecond == null && s.CompletionTokens > 0)
        {
            var genMs = s.TotalMs - s.TimeToFirstTokenMs;
            if (genMs > 50) s.TokensPerSecond = s.CompletionTokens / (genMs / 1000.0);
        }
    }

    private async Task StreamCoreAsync(string body, Action<ChatDelta> onDelta, ChatResult result, StreamTiming timing, CancellationToken ct)
    {
        var toolBuilders = new SortedDictionary<int, ToolAcc>();

        using var response = await _send(() =>
        {
            var m = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/chat/completions")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(_apiKey)) m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            m.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            return m;
        }, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new HttpStatusException(response.StatusCode, _baseUrl, ExtractError(err));
        }

        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var reg = ct.Register(() => { try { stream.Dispose(); } catch (IOException) { } });
        try
        {
            // Сервер или прокси проигнорировал stream=true и прислал обычный JSON: без этого разбора ответ был бы пустым
            var media = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (media.IndexOf("json", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                using var reader = new StreamReader(stream, new UTF8Encoding(false));
                var whole = await reader.ReadToEndAsync().ConfigureAwait(false);
                if (TryParseObject(whole) is { } single)
                {
                    ApplyChunk(single, onDelta, result, timing, toolBuilders);
                }
                else
                {
                    // Поток с неверным заголовком (SSE или JSON по строке) — читаем как поток
                    using var copy = new MemoryStream(Encoding.UTF8.GetBytes(whole));
                    await ReadEventsAsync(new SseReader(copy), onDelta, result, timing, toolBuilders, ct).ConfigureAwait(false);
                }
            }
            else
            {
                await ReadEventsAsync(new SseReader(WithIdleTimeout(stream)), onDelta, result, timing, toolBuilders, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is IOException or ObjectDisposedException or HttpRequestException)
        {
            throw new OperationCanceledException(ct);
        }

        foreach (var acc in toolBuilders.Values)
        {
            var b = acc.Call;
            b.Arguments = acc.Args.ToString();
            if (string.IsNullOrEmpty(b.Name)) continue; // обрывок без имени вызвать нельзя
            if (string.IsNullOrEmpty(b.Id)) b.Id = "call_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            if (string.IsNullOrWhiteSpace(b.Arguments)) b.Arguments = "{}";
            result.ToolCalls.Add(b);
        }
    }

    private async Task ReadEventsAsync(SseReader sse, Action<ChatDelta> onDelta, ChatResult result, StreamTiming timing,
        SortedDictionary<int, ToolAcc> toolBuilders, CancellationToken ct)
    {
        while (true)
        {
            var ev = await sse.ReadAsync(ct).ConfigureAwait(false);
            if (ev == null)
            {
                if (string.IsNullOrEmpty(result.Stats.FinishReason))
                    throw new EndOfStreamException("The response stream ended before generation completed");
                break;
            }
            var data = ev.Value.Data.Trim();
            if (data == "[DONE]") break;
            if (TryParseObject(data) is { } chunk) ApplyChunk(chunk, onDelta, result, timing, toolBuilders);
        }
    }

    private static JObject? TryParseObject(string text)
    {
        var t = text.Trim();
        if (t.Length == 0 || t[0] != '{') return null;
        try { return JObject.Parse(t); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Один чанк потока (или весь ответ без потока). Поля могут прийти как null или не того типа — разные
    /// «совместимые» серверы — поэтому всё читается без исключений: текст из delta, а если её нет — из message или text.
    /// </summary>
    private void ApplyChunk(JObject chunk, Action<ChatDelta> onDelta, ChatResult result, StreamTiming timing, SortedDictionary<int, ToolAcc> toolBuilders)
    {
        if (chunk["error"] is { Type: not JTokenType.Null } error)
            throw new HttpRequestException("Provider error: " + ((error as JObject)?["message"] ?? error));

        var sw = timing.Clock;
        var choice = (chunk["choices"] as JArray)?.FirstOrDefault() as JObject;
        var delta = choice?["delta"] as JObject ?? choice?["message"] as JObject;
        if (delta == null && Str(choice?["text"]) is { } legacyText) delta = new JObject { ["content"] = legacyText };
        if (delta != null)
        {
            var (content, thinking) = TextParts(delta["content"]);
            var d = new ChatDelta { Content = content, Reasoning = thinking };
            foreach (var f in _quirks.ReasoningFields)
                if (TextParts(delta[f]) is var (rv, rt) && (rv ?? rt) is { } r) d.Reasoning = (d.Reasoning ?? string.Empty) + r;

            if (delta["tool_calls"] is JArray tcs)
            {
                var position = 0;
                foreach (var tc in tcs.OfType<JObject>())
                {
                    // Без index (весь ответ без потока, часть серверов) — по порядку в массиве, а не все в один вызов
                    var idx = Int(tc["index"]) ?? position;
                    position++;
                    if (!toolBuilders.TryGetValue(idx, out var acc)) toolBuilders[idx] = acc = new ToolAcc();
                    var b = acc.Call;
                    var fn = tc["function"] as JObject;
                    if (Str(tc["id"]) is { Length: > 0 } id) b.Id = id;
                    if (Str(fn?["name"]) is { Length: > 0 } name) b.Name = name;
                    // Аргументы обычно строка JSON, но бывают и объектом
                    acc.Args.Append(fn?["arguments"] switch
                    {
                        JValue { Type: JTokenType.String } s => (string?)s,
                        JObject o => o.ToString(Formatting.None),
                        _ => null,
                    });
                }
            }

            if (!string.IsNullOrEmpty(d.Reasoning))
            {
                timing.FirstToken ??= sw.Elapsed.TotalMilliseconds;
                result.AppendReasoning(d.Reasoning!);
            }
            if (!string.IsNullOrEmpty(d.Content))
            {
                timing.FirstToken ??= sw.Elapsed.TotalMilliseconds;
                if (result.ReasoningLength > 0) timing.ReasoningEnd ??= sw.Elapsed.TotalMilliseconds;
                result.AppendContent(d.Content!);
            }
            if (toolBuilders.Count > 0) timing.FirstToken ??= sw.Elapsed.TotalMilliseconds;
            if (d.Content != null || d.Reasoning != null) onDelta(d);
        }

        if (Str(choice?["finish_reason"]) is { } fr) result.Stats.FinishReason = fr;
        if (Str(chunk["model"]) is { Length: > 0 } model) result.Stats.Model = model;
        ApplyUsage(chunk["usage"], result.Stats);
        ApplyTimings(chunk["timings"], result.Stats);
    }

    /// <summary>
    /// Текст поля: строка или массив частей ([{type:"text",text:"…"}], Mistral и прокси к мультимодальным API).
    /// Части с размышлениями (type thinking/reasoning) возвращаются отдельно.
    /// </summary>
    private static (string? text, string? thinking) TextParts(JToken? t)
    {
        if (t is JValue { Type: JTokenType.String } v) return ((string?)v, null);
        if (t is not JArray parts) return (null, null);
        StringBuilder? text = null, thinking = null;
        foreach (var p in parts)
        {
            if (p is JValue { Type: JTokenType.String } plain)
            {
                (text ??= new StringBuilder()).Append((string?)plain);
                continue;
            }
            if (p is not JObject o) continue;
            var type = Str(o["type"]) ?? "text";
            if (type is "thinking" or "reasoning")
            {
                var inner = o["thinking"] ?? o["reasoning"] ?? o["text"];
                var (it, ith) = TextParts(inner);
                if ((it ?? ith) is { } r) (thinking ??= new StringBuilder()).Append(r);
            }
            else if (Str(o["text"]) is { } s)
            {
                (text ??= new StringBuilder()).Append(s);
            }
        }
        return (text?.ToString(), thinking?.ToString());
    }

    private static string? Str(JToken? t) => t is JValue { Type: JTokenType.String } v ? (string?)v : null;

    private static int? Int(JToken? t) => t is JValue { Type: JTokenType.Integer or JTokenType.Float } v ? (int)Math.Round((double)v) : null;

    private static double? Dbl(JToken? t) => t is JValue { Type: JTokenType.Integer or JTokenType.Float } v ? (double)v : null;

    /// <summary>
    /// usage приходит в последнем чанке (OpenAI), в каждом чанке нарастающим итогом (Gemini, Anthropic) или отдельным
    /// чанком без choices. Числа за один запрос только растут, поэтому берём максимум: порядок чанков не важен.
    /// </summary>
    internal static void ApplyUsage(JToken? usage, GenerationStats s)
    {
        if (usage is not JObject u) return;
        var prompt = Int(u["prompt_tokens"]) ?? Int(u["input_tokens"]);
        var completion = Int(u["completion_tokens"]) ?? Int(u["output_tokens"]);
        var reasoning = Int((u["completion_tokens_details"] as JObject)?["reasoning_tokens"]);
        // Gemini не включает размышления в completion_tokens, но включает в total_tokens
        if (prompt is { } p && completion is { } c && Int(u["total_tokens"]) is { } total && total > p + c)
        {
            reasoning ??= total - p - c;
            completion = total - p;
        }
        if (prompt is { } pt) s.PromptTokens = Math.Max(s.PromptTokens, pt);
        if (completion is { } ct) s.CompletionTokens = Math.Max(s.CompletionTokens, ct);
        if (reasoning is > 0) s.ReasoningTokens = reasoning;
        var cached = Int((u["prompt_tokens_details"] as JObject)?["cached_tokens"]) ?? Int(u["prompt_cache_hit_tokens"]) ?? Int(u["cache_read_input_tokens"]);
        if (cached != null) s.CachedTokens = cached;
        if (prompt != null || completion != null) s.Estimated = false;
    }

    /// <summary>
    /// llama-server: timings (в каждом чанке при timings_per_token и в последнем). prompt_n — только заново
    /// обработанная часть промпта: при попадании в кэш это несколько токенов, а не весь промпт. Полный размер —
    /// cache_n + prompt_n (или usage.prompt_tokens у сборок без cache_n).
    /// </summary>
    internal static void ApplyTimings(JToken? timings, GenerationStats s)
    {
        if (timings is not JObject t) return;
        var evaluated = Int(t["prompt_n"]);
        var cached = Int(t["cache_n"]);
        if (evaluated is >= 0) s.PromptEvalTokens = evaluated;
        if (cached is >= 0) s.CachedTokens = cached;
        var prompt = Math.Max(0, evaluated ?? 0) + Math.Max(0, cached ?? 0);
        if (prompt > 0) s.PromptTokens = Math.Max(s.PromptTokens, prompt);
        if (Int(t["predicted_n"]) is { } predicted && predicted > 0) s.CompletionTokens = Math.Max(s.CompletionTokens, predicted);
        s.PromptTokensPerSecond = Dbl(t["prompt_per_second"]) ?? s.PromptTokensPerSecond;
        s.TokensPerSecond = Dbl(t["predicted_per_second"]) ?? s.TokensPerSecond;
        s.DraftTotal = Int(t["draft_n"]) ?? s.DraftTotal;
        s.DraftAccepted = Int(t["draft_n_accepted"]) ?? s.DraftAccepted;
        if (prompt > 0) s.Estimated = false;
    }

    /// <summary>
    /// Проверка связи с эндпоинтом: лёгкий запрос списка моделей с тем же ключом, прокси и TLS, что и чат.
    /// Исключений не бросает — причина сбоя возвращается в <see cref="EndpointStatus.Error"/>.
    /// </summary>
    public async Task<EndpointStatus> ProbeAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var response = await SendModelsRequestAsync(HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            var state = code switch
            {
                >= 200 and < 300 => EndpointState.Online,
                401 or 403 => EndpointState.Unauthorized,
                // Адрес отвечает, но списка моделей у него нет — для чата это не помеха
                404 or 405 => EndpointState.Online,
                _ => EndpointState.Error,
            };
            string? error = null;
            if (state is EndpointState.Unauthorized or EndpointState.Error)
            {
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                error = ExtractError(text);
                if (error.Length > 200) error = error.Substring(0, 200) + "…";
            }
            return new EndpointStatus(state, code, sw.Elapsed.TotalMilliseconds, error);
        }
        catch (OfflineModeException)
        {
            return new EndpointStatus(EndpointState.Offline, null, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new EndpointStatus(EndpointState.Unknown, null, null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            return new EndpointStatus(EndpointState.Unreachable, null, null, ex.GetBaseException().Message);
        }
    }

    private static string ExtractError(string body)
    {
        try
        {
            var o = JObject.Parse(body);
            return (string?)o["error"]?["message"] ?? (string?)o["error"] ?? (string?)o["message"] ?? body;
        }
        catch (JsonException)
        {
            return body;
        }
    }

    private async Task<HttpResponseMessage> SendModelsRequestAsync(HttpCompletionOption completion, CancellationToken ct)
    {
        var key = _chatGptToken == null ? _apiKey : await _chatGptToken(ct).ConfigureAwait(false);
        return await _send(() =>
        {
            var m = new HttpRequestMessage(HttpMethod.Get, _baseUrl + "/models");
            if (!string.IsNullOrEmpty(key)) m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            return m;
        }, completion, ct).ConfigureAwait(false);
    }

    /// <summary>Список моделей провайдера (/models).</summary>
    public async Task<List<string>> ListModelsAsync(CancellationToken ct)
    {
        using var response = await SendModelsRequestAsync(HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpStatusException(response.StatusCode, _baseUrl + "/models", _chatGptToken == null ? ExtractError(text) : text);
        var o = JToken.Parse(text);
        var arr = o is JArray a ? a : o["data"] as JArray ?? o["models"] as JArray ?? new JArray();
        if (_chatGptToken != null)
        {
            ModelNames.Clear();
            foreach (var model in arr.OfType<JObject>().Where(m => (string?)m["visibility"] == "list"))
            {
                var slug = (string?)model["slug"];
                if (!string.IsNullOrWhiteSpace(slug)) ModelNames[slug!] = (string?)model["display_name"] ?? slug!;
            }
            return ModelNames.Keys.ToList();
        }
        return arr.Select(x => (string?)x["id"] ?? (string?)x["name"] ?? (string?)x).Where(x => !string.IsNullOrEmpty(x))
                  .Select(x => x!.StartsWith("models/", StringComparison.Ordinal) ? x.Substring(7) : x)
                  .Distinct().OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>
/// Отделение рассуждений от ответа в тексте — для серверов и моделей, которые не выделяют их сами
/// (reasoning_content пустой). Поддерживаются обёртки:
/// &lt;think&gt;…&lt;/think&gt; (DeepSeek-R1, Qwen), &lt;thinking&gt;…&lt;/thinking&gt;,
/// &lt;|channel&gt;thought…&lt;channel|&gt; (Gemma 4), &lt;|channel|&gt;analysis&lt;|message|&gt;…&lt;|end|&gt; (GPT-OSS).
/// Пока закрывающего тега нет, весь текст считается рассуждениями (open = true).
/// </summary>
public static class ThinkSplitter
{
    private static readonly (string open, string close)[] Wrappers =
    {
        ("<think>", "</think>"),
        ("<thinking>", "</thinking>"),
        ("<|channel>thought", "<channel|>"),
        ("<|channel|>analysis<|message|>", "<|end|>"),
    };

    /// <summary>Похоже ли начало текста на обёртку рассуждений (для решения, разбирать ли поток).</summary>
    public static bool StartsWithWrapper(string text)
    {
        var t = text.TrimStart();
        return Wrappers.Any(w => t.StartsWith(w.open, StringComparison.Ordinal) || w.open.StartsWith(t, StringComparison.Ordinal) && t.Length > 0);
    }

    public static (string reasoning, string content, bool open) Split(string text)
    {
        foreach (var (openTag, closeTag) in Wrappers)
        {
            var start = text.IndexOf(openTag, StringComparison.Ordinal);
            if (start < 0 || text.Substring(0, start).Trim().Length > 0) continue;
            var end = text.IndexOf(closeTag, start + openTag.Length, StringComparison.Ordinal);
            if (end < 0) return (text.Substring(start + openTag.Length).TrimStart(), string.Empty, true);
            var content = StripFinalChannel(text.Substring(end + closeTag.Length).TrimStart());
            return (text.Substring(start + openTag.Length, end - start - openTag.Length).Trim(), content, false);
        }
        return (string.Empty, text, false);
    }

    /// <summary>GPT-OSS после рассуждений открывает канал ответа: «&lt;|start|&gt;assistant&lt;|channel|&gt;final&lt;|message|&gt;».</summary>
    private static string StripFinalChannel(string content)
    {
        const string marker = "<|channel|>final<|message|>";
        var i = content.IndexOf(marker, StringComparison.Ordinal);
        if (i >= 0 && i < 64) content = content.Substring(i + marker.Length);
        return content.Replace("<|return|>", string.Empty).TrimStart();
    }
}
