using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Storage;
using Xunit;

namespace OfflineChatter.Core.Tests;

public sealed class LmqQuotaClientTests
{
    [Fact]
    public async Task Quota_Read_Uses_The_Lmq_Admin_Endpoint_And_Its_Own_Token()
    {
        using var site = new WebToolsTests.Site();
        site.Add("/admin/api/chatgpt", """
            {"accounts":[{"limits":{"primary":{"used_percent":47,"window_minutes":300},
                                    "secondary":{"used_percent":23,"window_minutes":10080}}}]}
            """, "application/json");
        using var http = new HttpService(new NetworkSettings { ProxyMode = ProxyMode.None }, new TrustedRoots(), "test");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var limits = await LmqQuotaClient.ReadAsync(http, new Uri(site.Url + "/"), "panel-token", deadline.Token);

        Assert.Equal(new ChatGptPlanLimits(53, 77), limits);
        var request = Assert.Single(site.Requests);
        Assert.StartsWith("GET /admin/api/chatgpt ", request);
        Assert.Contains("Authorization: Bearer panel-token", request, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Reads_Used_Percent_From_Lmq_And_Matches_Windows_By_Duration()
    {
        var response = JObject.Parse("""
            {
                "accounts": [{
                    "needs_login": false,
                    "limits": {
                        "primary": {"used_percent": 23, "window_minutes": 10080, "resets_at": 2000000000000},
                        "secondary": {"used_percent": 47.5, "window_minutes": 300, "resets_at": null}
                    }
                }]
            }
            """);

        Assert.Equal(new ChatGptPlanLimits(52.5, 77), LmqQuotaClient.Parse(response, DateTimeOffset.FromUnixTimeSeconds(1900000000)));
    }

    [Theory]
    [InlineData(true, 2000000000000, null)]
    [InlineData(false, 1900000000000, null)]
    [InlineData(false, 2000000000000, 77)]
    public void Handles_Weekly_Only_Plans_Expired_Data_And_Signed_Out_Accounts(bool needsLogin, long reset, int? remaining)
    {
        var response = new JObject
        {
            ["accounts"] = new JArray(new JObject
            {
                ["needs_login"] = needsLogin,
                ["limits"] = new JObject
                {
                    ["primary"] = new JObject { ["used_percent"] = 23, ["window_minutes"] = 10080, ["resets_at"] = reset },
                },
            }),
        };
        var limits = LmqQuotaClient.Parse(response, DateTimeOffset.FromUnixTimeSeconds(1900000000));
        Assert.Null(limits?.FiveHourRemaining);
        Assert.Equal((double?)remaining, limits?.WeeklyRemaining);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8801", true)]
    [InlineData("https://proxy.example/management", true)]
    [InlineData("http://proxy.example", false)]
    [InlineData("https://user@proxy.example", false)]
    [InlineData("https://proxy.example/?token=secret", false)]
    [InlineData("file:///C:/", false)]
    public void Admin_Token_Requires_A_Local_Or_Secure_Http_Address(string address, bool valid)
    {
        Assert.Equal(valid, LmqQuotaClient.TryGetAdminRoot(address, out var root));
        if (valid) Assert.EndsWith("/admin/api/chatgpt", new Uri(root, "admin/api/chatgpt").AbsoluteUri);
    }

    [Fact]
    public async Task Quota_Read_Uses_Http_Service_Offline_Mode()
    {
        using var http = new HttpService(new NetworkSettings { OfflineMode = true }, new TrustedRoots(), "test");
        await Assert.ThrowsAsync<OfflineModeException>(() => LmqQuotaClient.ReadAsync(
            http, new Uri("http://127.0.0.1:8801/"), "token", CancellationToken.None));
    }
}
