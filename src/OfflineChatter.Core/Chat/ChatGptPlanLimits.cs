using System;
using System.Globalization;
using System.Linq;
using System.Net.Http.Headers;
using Newtonsoft.Json.Linq;

namespace OfflineChatter.Core.Chat;

public sealed record ChatGptPlanLimits(double? FiveHourRemaining, double? WeeklyRemaining)
{
    internal bool HasData => FiveHourRemaining.HasValue || WeeklyRemaining.HasValue;

    internal static ChatGptPlanLimits Read(HttpResponseHeaders headers)
    {
        return FromWindows(ReadHeaders("x-codex-primary-"), ReadHeaders("x-codex-secondary-"));

        (int Minutes, double? Remaining) ReadHeaders(string prefix) =>
            ReadWindow(Header(prefix + "window-minutes"), Header(prefix + "used-percent"));

        string? Header(string name) => headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }

    internal static ChatGptPlanLimits? ReadEvent(JObject evt)
    {
        var family = Scalar(evt["metered_limit_name"]) ?? Scalar(evt["limit_name"]);
        if (family != null && !string.Equals(family, "codex", StringComparison.OrdinalIgnoreCase)) return null;
        if (evt["rate_limits"] is not JObject limits) return null;
        return FromWindows(ReadJson(limits["primary"] as JObject), ReadJson(limits["secondary"] as JObject));

        static (int Minutes, double? Remaining) ReadJson(JObject? window) =>
            ReadWindow(Scalar(window?["window_minutes"]), Scalar(window?["used_percent"]));

        static string? Scalar(JToken? value) =>
            value is JValue { Value: { } scalar } ? Convert.ToString(scalar, CultureInfo.InvariantCulture) : null;
    }

    private static ChatGptPlanLimits FromWindows((int Minutes, double? Remaining) primary, (int Minutes, double? Remaining) secondary)
    {
        // Use the advertised duration. Some plans have only one window or use different durations.
        return new ChatGptPlanLimits(Find(5 * 60), Find(7 * 24 * 60));

        double? Find(int minutes) =>
            (primary.Minutes == minutes ? primary.Remaining : null) ?? (secondary.Minutes == minutes ? secondary.Remaining : null);
    }

    private static (int Minutes, double? Remaining) ReadWindow(string? duration, string? usedPercent)
    {
        if (!int.TryParse(duration, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
            || !double.TryParse(usedPercent, NumberStyles.Float, CultureInfo.InvariantCulture, out var used)
            || double.IsNaN(used) || double.IsInfinity(used) || used < 0)
            return default;

        return (minutes, Math.Max(0, 100 - used));
    }
}
