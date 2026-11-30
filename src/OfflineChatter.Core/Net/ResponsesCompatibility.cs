using System;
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

namespace OfflineChatter.Core.Net;

/// <summary>Text and image input for local clients using the Chat Completions envelope.</summary>
internal static class ResponsesCompatibility
{
    internal static JObject? ConvertRequest(JObject body)
    {
        if (body["messages"] is not JArray messages || body["tools"] is JArray { Count: > 0 } ||
            ((int?)body["n"] ?? 1) != 1) return null;
        var input = new JArray();
        foreach (var message in messages.OfType<JObject>())
        {
            var role = (string?)message["role"];
            if (role == "system") role = "developer";
            if (role is not ("user" or "developer" or "assistant") || message["tool_calls"] != null) return null;
            JToken? content = message["content"];
            if (content is JArray array)
            {
                var parts = new JArray();
                foreach (var part in array.OfType<JObject>())
                {
                    if ((string?)part["type"] == "text" && part["text"]?.Type == JTokenType.String)
                        parts.Add(new JObject { ["type"] = role == "assistant" ? "output_text" : "input_text", ["text"] = part["text"] });
                    else if (role == "user" && (string?)part["type"] == "image_url" && part["image_url"]?["url"]?.Type == JTokenType.String)
                        parts.Add(new JObject { ["type"] = "input_image", ["image_url"] = part["image_url"]!["url"], ["detail"] = "auto" });
                    else return null;
                }
                if (parts.Count != array.Count) return null;
                content = parts;
            }
            if (content == null || content.Type is not (JTokenType.String or JTokenType.Array)) return null;
            input.Add(new JObject { ["role"] = role, ["content"] = content });
        }
        return input.Count == messages.Count ? ProviderRelay.PrepareChatGptBody(new JObject { ["model"] = body["model"], ["input"] = input }) : null;
    }

    internal static async Task<HttpResponseMessage> ConvertResponseAsync(HttpResponseMessage upstream, string model, bool stream, CancellationToken ct)
    {
        if (!upstream.IsSuccessStatusCode) return upstream;
        try
        {
            var source = await upstream.Content.ReadAsStreamAsync().ConfigureAwait(false);
            if (stream)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CompletionStream(source, upstream, model)) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return response;
            }
            using (upstream)
            using (var registration = ct.Register(source.Dispose))
            {
                var reader = new SseReader(source);
                var text = new StringBuilder();
                while (await reader.ReadAsync(ct).ConfigureAwait(false) is { } next)
                {
                    var evt = Parse(next.Data);
                    if (evt == null) continue;
                    if (Delta(evt) is { } delta) text.Append(delta);
                    if (Failed(evt) is { } error) return Error(error);
                    if ((string?)evt["type"] == "response.completed")
                    {
                        var result = Chunk("chatcmpl-" + Guid.NewGuid().ToString("N"), model, "chat.completion", new JObject
                        {
                            ["index"] = 0, ["finish_reason"] = "stop",
                            ["message"] = new JObject { ["role"] = "assistant", ["content"] = text.ToString() },
                        });
                        if (Usage(evt) is { } usage) result["usage"] = usage;
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(result.ToString(Formatting.None), Encoding.UTF8, "application/json"),
                        };
                    }
                }
                return Error("ChatGPT stream ended before completion");
            }
        }
        catch { upstream.Dispose(); throw; }
    }

    private static JObject? Parse(string data) => data.TrimStart().StartsWith("{", StringComparison.Ordinal) ? JObject.Parse(data) : null;
    private static string? Delta(JObject evt) =>
        (string?)evt["type"] is "response.output_text.delta" or "response.refusal.delta" ? (string?)evt["delta"] : null;
    private static string? Failed(JObject evt) =>
        (string?)evt["type"] is "response.failed" or "response.incomplete" or "error"
            ? (string?)(evt["response"]?["error"]?["message"] ?? evt["response"]?["incomplete_details"]?["reason"] ?? evt["message"]) ?? "ChatGPT response interrupted"
            : null;

    private static JObject? Usage(JObject evt) => evt["response"]?["usage"] is JObject usage ? new JObject
    {
        ["prompt_tokens"] = usage["input_tokens"], ["completion_tokens"] = usage["output_tokens"], ["total_tokens"] = usage["total_tokens"],
    } : null;

    private static JObject Chunk(string id, string model, string type, JObject choice) => new()
    {
        ["id"] = id, ["model"] = model, ["object"] = type, ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["choices"] = new JArray(choice),
    };

    private static JObject ErrorBody(string message) => new() { ["error"] = new JObject { ["message"] = message } };
    private static HttpResponseMessage Error(string message) => new(HttpStatusCode.BadGateway)
    {
        Content = new StringContent(ErrorBody(message).ToString(Formatting.None), Encoding.UTF8, "application/json"),
    };

    private sealed class CompletionStream : Stream
    {
        private readonly HttpResponseMessage _response;
        private readonly string _model;
        private readonly SseReader _reader;
        private readonly string _id = "chatcmpl-" + Guid.NewGuid().ToString("N");
        private byte[] _pending = Array.Empty<byte>();
        private int _offset;
        private bool _finished;

        public CompletionStream(Stream source, HttpResponseMessage response, string model)
        {
            _reader = new SseReader(source);
            _response = response;
            _model = model;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            if (count == 0) return 0;
            while (_offset == _pending.Length)
            {
                if (_finished) return 0;
                using var registration = ct.Register(_response.Dispose);
                var eventData = await _reader.ReadAsync(ct).ConfigureAwait(false);
                var evt = eventData is { } next ? Parse(next.Data) : null;
                var done = (string?)evt?["type"] == "response.completed";
                var error = eventData == null ? "ChatGPT stream ended before completion" : evt != null ? Failed(evt) : null;
                var delta = evt != null ? Delta(evt) : null;
                if (delta == null && !done && error == null) continue;
                var content = new JObject();
                if (delta != null) { content["role"] = "assistant"; content["content"] = delta; }
                var chunk = error != null ? ErrorBody(error) : Chunk(_id, _model, "chat.completion.chunk", new JObject
                {
                    ["index"] = 0, ["delta"] = content, ["finish_reason"] = done ? new JValue("stop") : JValue.CreateNull(),
                });
                _finished = done || error != null;
                _pending = Encoding.UTF8.GetBytes("data: " + chunk.ToString(Formatting.None) + "\n\n" + (_finished ? "data: [DONE]\n\n" : ""));
                _offset = 0;
            }
            var read = Math.Min(_pending.Length - _offset, count);
            Buffer.BlockCopy(_pending, _offset, buffer, offset, read);
            _offset += read;
            return read;
        }

        protected override void Dispose(bool disposing) { if (disposing) _response.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
