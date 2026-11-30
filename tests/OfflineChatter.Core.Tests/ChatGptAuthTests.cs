using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Storage;
using Xunit;

namespace OfflineChatter.Core.Tests;

public sealed class ChatGptAuthTests
{
    [Fact]
    public void Callback_Requires_Matching_State_And_Exact_Path()
    {
        var query = ChatGptAuth.ParseCallback("GET /auth/callback?state=one&code=a%2Bb&client_id=registered HTTP/1.1", "one");
        Assert.NotNull(query);
        Assert.Equal("a+b", query!["code"]);
        Assert.Null(ChatGptAuth.ParseCallback("GET /auth/callback?state=two HTTP/1.1", "one"));
        Assert.Null(ChatGptAuth.ParseCallback("GET /auth/callback?state=one&state=two HTTP/1.1", "one"));
        Assert.Null(ChatGptAuth.ParseCallback("GET /other?state=one HTTP/1.1", "one"));
        Assert.False(ChatGptAuth.HasPlanScope("openid resource.invoke"));
        Assert.True(ChatGptAuth.HasPlanScope("openid chatgpt.tokens.use.direct"));
    }

    [Fact]
    public void Identity_Requires_A_Valid_Signature_And_Bound_Claims()
    {
        const string client = "registered";
        const string nonce = "fresh";
        var now = DateTimeOffset.UtcNow;
        using var rsa = new RSACryptoServiceProvider(new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey });
        var publicKey = rsa.ExportParameters(false);
        var jwks = new JObject { ["keys"] = new JArray(new JObject
        {
            ["kid"] = "key", ["kty"] = "RSA", ["n"] = Encode(publicKey.Modulus!), ["e"] = Encode(publicKey.Exponent!),
        }) };
        var header = new JObject { ["alg"] = "RS256", ["kid"] = "key" };
        var claims = new JObject
        {
            ["iss"] = ChatGptAuth.Issuer, ["aud"] = client, ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
            ["nonce"] = nonce, ["sub"] = "account",
        };
        var input = Field(header) + "." + Field(claims);
        var jwt = input + "." + Encode(rsa.SignData(Encoding.ASCII.GetBytes(input), "SHA256"));
        Assert.Equal("account", (string?)ChatGptAuth.ValidateIdentity(jwt, jwks, client, nonce, now)["sub"]);
        Assert.Throws<HttpRequestException>(() => ChatGptAuth.ValidateIdentity(jwt, jwks, client, "other", now));
        Assert.Throws<HttpRequestException>(() => ChatGptAuth.ValidateIdentity(jwt, jwks, "other", nonce, now));
        Assert.Throws<HttpRequestException>(() => ChatGptAuth.ValidateIdentity(jwt, jwks, client, nonce, now.AddMinutes(10)));
        claims["sub"] = "forged";
        var tampered = Field(header) + "." + Field(claims) + "." + jwt.Split('.')[2];
        Assert.Throws<HttpRequestException>(() => ChatGptAuth.ValidateIdentity(tampered, jwks, client, nonce, now));
    }

    [Fact]
    public void Responses_Preserves_History_And_Uses_Plan_Compatible_Fields()
    {
        var request = new ChatRequest { Model = "test", Temperature = .8, MaxTokens = 123 };
        request.Messages.Add(new ChatMessage { Role = ChatRole.System, Content = "Instructions" });
        request.Messages.Add(new ChatMessage { Role = ChatRole.User, Attachments = { new ChatAttachment { Kind = AttachmentKind.Image, Data = "YQ==" } } });
        request.Messages.Add(new ChatMessage { Role = ChatRole.Assistant, Content = "Earlier answer" });
        var body = ChatClient.BuildResponsesBody(request);
        Assert.False((bool)body["store"]!);
        Assert.True((bool)body["stream"]!);
        Assert.Null(body["temperature"]);
        Assert.Null(body["max_output_tokens"]);
        Assert.Equal("developer", (string?)body["input"]![0]!["role"]);
        Assert.Equal("data:image/png;base64,YQ==", (string?)body["input"]![1]!["content"]![0]!["image_url"]);
        Assert.Equal("Earlier answer", (string?)body["input"]![2]!["content"]);
    }

    [Fact]
    public void Relay_Uses_An_Allowlist_And_Requires_Stateless_ChatGpt_Streaming()
    {
        Assert.Null(ProviderRelay.UpstreamPath("GET", "http://other/v1/models", false));
        Assert.Null(ProviderRelay.UpstreamPath("POST", "/v1/images/generations", true));
        Assert.Equal("/images/generations", ProviderRelay.UpstreamPath("POST", "/v1/images/generations", false));
        Assert.Equal("/responses", ProviderRelay.UpstreamPath("POST", "/v1/responses", true));
        Assert.Equal("/responses", ProviderRelay.UpstreamPath("POST", "/v1/chat/completions", true));
        var relayed = ProviderRelay.PrepareChatGptBody(JObject.Parse(
            "{\"model\":\"test\",\"input\":[{\"role\":\"user\",\"content\":\"Hello\"}],\"stream\":false,\"store\":true,\"previous_response_id\":\"blocked\"}"));
        Assert.NotNull(relayed);
        Assert.True((bool)relayed!["stream"]!);
        Assert.False((bool)relayed["store"]!);
        Assert.Null(relayed["previous_response_id"]);
        var models = ProviderRelay.ChatGptModelList(JObject.Parse(
            "{\"models\":[{\"slug\":\"test\",\"visibility\":\"list\"},{\"slug\":\"other\",\"visibility\":\"list\"}]}"), new[] { "test" });
        Assert.Equal("list", (string?)models["object"]);
        Assert.Equal(new[] { "test" }, models["data"]!.Select(model => (string?)model["id"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chat_Completions_Relay_Converts_Responses_Text(bool stream)
    {
        var payload = ResponsesCompatibility.ConvertRequest(JObject.Parse(
            "{\"model\":\"test\",\"messages\":[{\"role\":\"system\",\"content\":\"Guide\"},{\"role\":\"user\",\"content\":\"Hello\"}]}"));
        Assert.NotNull(payload);
        Assert.Equal("developer", (string?)payload!["input"]![0]!["role"]);
        var upstream = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hi\"}\n\n" +
                "data: {\"type\":\"response.completed\"}\n\n", Encoding.UTF8, "text/event-stream"),
        };
        using var response = await ResponsesCompatibility.ConvertResponseAsync(upstream, "test", stream, CancellationToken.None);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(stream ? "\"delta\":{\"role\":\"assistant\",\"content\":\"Hi\"}" : "\"message\":{\"role\":\"assistant\",\"content\":\"Hi\"}", body);
        if (stream) Assert.Contains("data: [DONE]", body);
    }

    [Fact]
    public void An_Explicitly_Empty_Model_Selection_Stays_Empty()
    {
        var provider = new ProviderConfig { Models = { "one", "two" } };
        Assert.Equal(new[] { "one", "two" }, provider.GetChatModels().ToArray());
        provider.HasModelSelection = true;
        Assert.Empty(provider.GetChatModels());
    }

    [Fact]
    public async Task Relay_Authenticates_Locally_And_Strips_Its_Key_From_Upstream_Requests()
    {
        var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var binding = deadline.Token.Register(upstream.Stop);
        using var transport = new HttpService(new NetworkSettings { ProxyMode = ProxyMode.None, TlsMode = TlsMode.System }, new TrustedRoots(), "test");
        var provider = new ProviderConfig { BaseUrl = "http://127.0.0.1:" + ((IPEndPoint)upstream.LocalEndpoint).Port + "/v1" };
        var port = EngineProcess.FreePort();
        using var relay = new ProviderRelay(port, () => "local-fixture-key", transport, new ChatGptAuth(transport, (_, _) => Task.CompletedTask), provider);
        Assert.Null(relay.Start());
        try
        {
            var fetch = Task.Run(async () =>
            {
                using var connection = await upstream.AcceptTcpClientAsync();
                var wire = connection.GetStream();
                var (head, rest) = await AuthProxy.ReadHeadAsync(wire, deadline.Token);
                if (rest.Length < 2)
                {
                    var body = new byte[2 - rest.Length];
                    for (var offset = 0; offset < body.Length;)
                    {
                        var read = await wire.ReadAsync(body, offset, body.Length - offset, deadline.Token);
                        if (read == 0) break;
                        offset += read;
                    }
                }
                var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\ne\r\ndata: [DONE]\n\n\r\n0\r\n\r\n");
                await wire.WriteAsync(bytes, 0, bytes.Length, deadline.Token);
                return head;
            });
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            var url = "http://127.0.0.1:" + port + "/v1/chat/completions";
            using var denied = await http.PostAsync(url, new StringContent("{}"), deadline.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent("{}") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "local-fixture-key");
            using var result = await http.SendAsync(request, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("data: [DONE]\n\n", await result.Content.ReadAsStringAsync());
            var received = await fetch;
            Assert.StartsWith("POST /v1/chat/completions", received);
            Assert.DoesNotContain("local-fixture-key", received);
        }
        finally { upstream.Stop(); }
    }

    private static string Field(JObject o) => Encode(Encoding.UTF8.GetBytes(o.ToString(Formatting.None)));
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
