using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Net;

namespace OfflineChatter.Core.Chat;

/// <summary>Account quota reported by the LMQ control panel.</summary>
public static class LmqQuotaClient
{
    public const string DefaultAdminUrl = "http://127.0.0.1:8801";

    public static bool TryGetAdminRoot(string? address, out Uri root)
    {
        root = null!;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && (uri.Scheme != Uri.UriSchemeHttp || !uri.IsLoopback))
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        root = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        return true;
    }

    public static async Task<ChatGptPlanLimits?> ReadAsync(HttpService http, Uri root, string token, CancellationToken ct)
    {
        var uri = new Uri(root, "admin/api/chatgpt");
        using var response = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        }, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpStatusException(response.StatusCode, uri.AbsoluteUri, string.Empty);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return Parse(JObject.Parse(body), DateTimeOffset.UtcNow);
    }

    internal static ChatGptPlanLimits? Parse(JObject payload, DateTimeOffset now)
    {
        if (payload["accounts"] is not JArray { Count: 1 } accounts || accounts[0] is not JObject account
            || (account["needs_login"] as JValue)?.Value is true || account["limits"] is not JObject limits)
            return null;

        var primary = ReadWindow(limits["primary"] as JObject, now);
        var secondary = ReadWindow(limits["secondary"] as JObject, now);
        return new ChatGptPlanLimits(Remaining(300), Remaining(10080));

        double? Remaining(int minutes) => primary?.Minutes == minutes ? primary?.Remaining
            : secondary?.Minutes == minutes ? secondary?.Remaining : null;
    }

    private static (long Minutes, double Remaining)? ReadWindow(JObject? window, DateTimeOffset now)
    {
        if (window?["window_minutes"] is not JValue { Value: long minutes }
            || window["used_percent"] is not JValue { Type: JTokenType.Float or JTokenType.Integer } value
            || !double.TryParse(value.ToString(Newtonsoft.Json.Formatting.None), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var used)
            || double.IsNaN(used) || double.IsInfinity(used) || used < 0)
            return null;
        if (window["resets_at"] is JValue { Value: long reset } && reset > 0 && reset <= now.ToUnixTimeMilliseconds()) return null;
        return (minutes, Math.Max(0, 100 - used));
    }
}
