using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Storage;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace OfflineChatter.Core.Chat;

public sealed record ChatGptSession(string ClientId, string Subject, string? Email,
    string? AccessToken, string? RefreshToken, string? IdToken, string Scope, DateTimeOffset ExpiresAt)
{
    public bool CanUsePlan => !string.IsNullOrWhiteSpace(AccessToken) && ChatGptAuth.HasPlanScope(Scope);
}

/// <summary>Sign in with ChatGPT for an open-source desktop client.</summary>
public sealed class ChatGptAuth
{
    internal const string Issuer = "https://auth.openai.com";
    public const string Api = "https://api.openai.com/v1";
    public const string UsageSettings = "https://chatgpt.com/settings/usage";
    private const string Accounts = Issuer + "/api/accounts";
    private const string TokenUrl = Accounts + "/oauth/token";
    private const string DynamicClient = "dynamic_agent_client";
    private const string PlanScope = "chatgpt.tokens.use.direct";
    private const string Scope = "openid profile email offline_access resource.invoke " + PlanScope;
    private readonly HttpService _http;
    private readonly Func<ProviderConfig, ChatGptSession, Task> _save;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public ChatGptAuth(HttpService http, Func<ProviderConfig, ChatGptSession, Task> save)
    {
        _http = http;
        _save = save;
    }

    public static ChatGptSession? Read(ProviderConfig provider)
    {
        var json = Secrets.UnprotectOrEmpty(provider.ChatGptSessionProtected);
        if (json.Length == 0) return null;
        try { return JsonConvert.DeserializeObject<ChatGptSession>(json); }
        catch (JsonException) { return null; }
    }

    public static string Protect(ChatGptSession session) => Secrets.Protect(JsonConvert.SerializeObject(session));
    internal static bool HasPlanScope(string? scope) => (scope ?? "").Split(' ').Contains(PlanScope, StringComparer.Ordinal);

    public async Task<ChatGptSession> SignInAsync(ProviderConfig provider, string hostId, Action<string> openBrowser, string browserDone, CancellationToken ct)
    {
        var gate = Gate(provider);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_http.Settings.OfflineMode) throw new OfflineModeException("auth.openai.com");
            var previous = Read(provider);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            var token = deadline.Token;
            var state = RandomValue();
            var nonce = RandomValue();
            var pkce = RandomValue();
            using var sha = SHA256.Create();
            var challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(pkce)));
            var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
            listener.Start();
            using var cancelListener = token.Register(listener.Stop);
            var redirect = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/auth/callback";
            var authorization = new Dictionary<string, string>
            {
                ["client_id"] = previous?.ClientId ?? DynamicClient, ["ext_agent_host_id"] = hostId,
                ["response_type"] = "code", ["redirect_uri"] = redirect, ["scope"] = Scope, ["resource"] = Api,
                ["state"] = state, ["nonce"] = nonce, ["code_challenge_method"] = "S256", ["code_challenge"] = challenge,
            };
            if (previous == null) authorization["agent_name_hint"] = "Offline Chatter";
            else if (previous.IdToken != null && !previous.CanUsePlan) authorization["prompt"] = "consent";
            Dictionary<string, string> query;
            try
            {
                openBrowser(Accounts + "/authorize?" + string.Join("&", authorization.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value))));
                query = await ReceiveAsync(listener, state, browserDone, token).ConfigureAwait(false);
            }
            finally { listener.Stop(); }
            if (!query.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                throw new HttpRequestException("ChatGPT authorization was declined or did not return a code");
            query.TryGetValue("client_id", out var issuedClient);
            var clientId = previous?.ClientId ?? issuedClient;
            if (string.IsNullOrWhiteSpace(clientId) || clientId == DynamicClient || (issuedClient != null && issuedClient != clientId))
                throw new HttpRequestException("Unexpected OAuth client registration");

            var http = Transport(provider);
            var reply = await PostAsync(http, TokenUrl, new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["client_id"] = clientId!, ["code"] = code,
                ["code_verifier"] = pkce, ["redirect_uri"] = redirect, ["resource"] = Api,
            }, token).ConfigureAwait(false);
            var identityToken = Required(reply, "id_token");
            var keys = await http.GetJsonAsync(Issuer + "/.well-known/jwks.json", token).ConfigureAwait(false);
            var claims = ValidateIdentity(identityToken, keys, clientId!, nonce, DateTimeOffset.UtcNow);
            var subject = Required(claims, "sub");
            if (previous != null && previous.Subject != subject)
                throw new HttpRequestException("The selected ChatGPT account does not match this registration");
            var session = new ChatGptSession(clientId!, subject, (string?)claims["email"], null, null,
                identityToken, string.Empty, DateTimeOffset.MinValue);
            session = ReadTokenReply(reply, session);
            await _save(provider, session).ConfigureAwait(false);
            return session;
        }
        finally { gate.Release(); }
    }

    public async Task<string> GetAccessTokenAsync(ProviderConfig provider, CancellationToken ct)
    {
        var gate = Gate(provider);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = Read(provider);
            if (session == null || !session.CanUsePlan) throw new HttpRequestException("Connect ChatGPT and enable plan usage in API providers");
            if (session.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return session.AccessToken!;
            if (string.IsNullOrWhiteSpace(session.RefreshToken)) throw new HttpRequestException("Sign in to ChatGPT again");
            var reply = await PostAsync(Transport(provider), TokenUrl, new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["client_id"] = session.ClientId,
                ["refresh_token"] = session.RefreshToken!, ["resource"] = Api,
            }, ct).ConfigureAwait(false);
            var renewed = ReadTokenReply(reply, session);
            await _save(provider, renewed).ConfigureAwait(false);
            if (!renewed.CanUsePlan) throw new HttpRequestException("ChatGPT plan usage is not enabled");
            return renewed.AccessToken!;
        }
        finally { gate.Release(); }
    }

    public async Task<bool> SignOutAsync(ProviderConfig provider, CancellationToken ct)
    {
        var gate = Gate(provider);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = Read(provider);
            if (session == null) return true;
            var revoked = string.IsNullOrEmpty(session.RefreshToken);
            try
            {
                if (!revoked)
                {
                    var http = Transport(provider);
                    var discovery = await http.GetJsonAsync(Issuer + "/.well-known/openid-configuration", ct).ConfigureAwait(false);
                    var url = new Uri(Required(discovery, "revocation_endpoint"));
                    if (url.GetLeftPart(UriPartial.Authority) != Issuer) throw new HttpRequestException("Untrusted revocation endpoint");
                    await PostAsync(http, url.AbsoluteUri, new Dictionary<string, string>
                    {
                        ["token"] = session.RefreshToken!, ["token_type_hint"] = "refresh_token", ["client_id"] = session.ClientId,
                    }, ct).ConfigureAwait(false);
                    revoked = true;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException or UriFormatException) { }
            await _save(provider, session with { AccessToken = null, RefreshToken = null, IdToken = null, Scope = "" }).ConfigureAwait(false);
            return revoked;
        }
        finally { gate.Release(); }
    }

    private SemaphoreSlim Gate(ProviderConfig p) => _gates.GetOrAdd(p.Id, _ => new SemaphoreSlim(1, 1));
    private HttpService Transport(ProviderConfig p) => _http.WithRoute(p.NetworkRoute, allowRedirects: false);

    private static async Task<JObject> PostAsync(HttpService http, string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(http.Settings.TimeoutSeconds));
        using var response = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form),
        }, HttpCompletionOption.ResponseContentRead, deadline.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = response.StatusCode == HttpStatusCode.BadRequest ? " Reconnect the ChatGPT account in API providers." : "";
            throw new HttpRequestException($"ChatGPT authorization failed (HTTP {(int)response.StatusCode})." + code);
        }
        return string.IsNullOrWhiteSpace(body) ? new JObject() : JObject.Parse(body);
    }

    private static ChatGptSession ReadTokenReply(JObject reply, ChatGptSession previous)
    {
        var scope = (string?)reply["scope"] ?? previous.Scope;
        if (!HasPlanScope(scope)) return previous with { Scope = scope, AccessToken = null, RefreshToken = null };
        if (reply["expires_in"]?.Type != JTokenType.Integer || (long)reply["expires_in"]! is not (> 0 and <= 86400 * 30))
            throw new HttpRequestException("Unexpected ChatGPT access token lifetime");
        return previous with
        {
            Scope = scope, AccessToken = Required(reply, "access_token"),
            RefreshToken = (string?)reply["refresh_token"] ?? previous.RefreshToken,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds((long)reply["expires_in"]!),
        };
    }

    internal static JObject ValidateIdentity(string jwt, JToken jwks, string clientId, string nonce, DateTimeOffset now)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) throw new HttpRequestException("Invalid ChatGPT identity token");
        var headers = JObject.Parse(Encoding.UTF8.GetString(DecodeBase64Url(parts[0])));
        if ((string?)headers["alg"] != "RS256") throw new HttpRequestException("Unsupported ChatGPT identity signature");
        var kid = Required(headers, "kid");
        var key = (jwks["keys"] as JArray)?.FirstOrDefault(k => (string?)k["kid"] == kid && (string?)k["kty"] == "RSA");
        if (key == null) throw new HttpRequestException("ChatGPT identity signing key not found");
        var rsa = new RsaKeyParameters(false, new BigInteger(1, DecodeBase64Url(Required(key, "n"))),
            new BigInteger(1, DecodeBase64Url(Required(key, "e"))));
        var verifier = SignerUtilities.GetSigner("SHA256withRSA");
        verifier.Init(false, rsa);
        var bytes = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        verifier.BlockUpdate(bytes, 0, bytes.Length);
        if (!verifier.VerifySignature(DecodeBase64Url(parts[2]))) throw new HttpRequestException("Invalid ChatGPT identity signature");
        var claims = JObject.Parse(Encoding.UTF8.GetString(DecodeBase64Url(parts[1])));
        var audience = claims["aud"] is JArray array ? array.Values<string>().ToArray() : new[] { (string?)claims["aud"] };
        var seconds = now.ToUnixTimeSeconds();
        if ((string?)claims["iss"] != Issuer || !audience.Contains(clientId, StringComparer.Ordinal) ||
            (audience.Length > 1 && (string?)claims["azp"] != clientId) ||
            claims["exp"]?.Type != JTokenType.Integer || (long)claims["exp"]! < seconds - 5 ||
            (claims["nbf"] is { } nbf && (nbf.Type != JTokenType.Integer || (long)nbf > seconds + 5)) ||
            (string?)claims["nonce"] != nonce)
            throw new HttpRequestException("Invalid ChatGPT identity claims");
        return claims;
    }

    private static async Task<Dictionary<string, string>> ReceiveAsync(TcpListener listener, string state, string done, CancellationToken ct)
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ct.IsCancellationRequested && ex is SocketException or ObjectDisposedException or InvalidOperationException)
            { throw new OperationCanceledException(ct); }
            using (client)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var cancelClient = timeout.Token.Register(client.Close);
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var count = 0;
                    var end = -1;
                    while (count < buffer.Length && end < 0)
                    {
                        var n = await stream.ReadAsync(buffer, count, buffer.Length - count, timeout.Token).ConfigureAwait(false);
                        if (n == 0) break;
                        end = Array.IndexOf(buffer, (byte)'\n', count, n);
                        count += n;
                    }
                    var query = end >= 0 ? ParseCallback(Encoding.ASCII.GetString(buffer, 0, end).TrimEnd('\r'), state) : null;
                    var body = Encoding.UTF8.GetBytes(query != null ? done : "Invalid callback");
                    var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(query != null ? "200 OK" : "400 Bad Request")}\r\nContent-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, 0, head.Length, timeout.Token).ConfigureAwait(false);
                    await stream.WriteAsync(body, 0, body.Length, timeout.Token).ConfigureAwait(false);
                    if (query != null) return query;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
            }
        }
    }

    internal static Dictionary<string, string>? ParseCallback(string line, string state)
    {
        const string prefix = "GET /auth/callback?";
        if (!line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith(" HTTP/1.1", StringComparison.Ordinal)) return null;
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in line.Substring(prefix.Length, line.Length - prefix.Length - 9).Split('&'))
        {
            var pair = field.Split(new[] { '=' }, 2);
            if (pair.Length == 2)
            {
                var key = WebUtility.UrlDecode(pair[0]);
                if (query.ContainsKey(key)) return null;
                query.Add(key, WebUtility.UrlDecode(pair[1]));
            }
        }
        return query.TryGetValue("state", out var actual) && actual == state ? query : null;
    }

    private static string Required(JToken value, string field) =>
        value[field] is { Type: JTokenType.String } t && !string.IsNullOrWhiteSpace((string?)t)
            ? (string)t! : throw new HttpRequestException("Missing ChatGPT authorization field: " + field);
    private static string RandomValue()
    {
        var bytes = new byte[32];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return Base64Url(bytes);
    }
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] DecodeBase64Url(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));
}
