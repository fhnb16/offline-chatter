using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Net;
using Xunit;

namespace OfflineChatter.Core.Tests;

public sealed class ChatGptPlanLimitsTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData((HttpStatusCode)429)]
    public async Task Responses_Attach_Reported_Plan_Windows(HttpStatusCode status)
    {
        var client = ChatClient.ForChatGpt((_, _, _) =>
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(status == HttpStatusCode.OK
                    ? "data: {\"type\":\"response.completed\",\"response\":{}}\n\n"
                    : "{\"error\":{\"code\":\"subscription_sharing_usage_limit_exceeded\"}}"),
            };
            response.Headers.Add("x-codex-primary-window-minutes", "10080");
            response.Headers.Add("x-codex-primary-used-percent", "12.5");
            response.Headers.Add("x-codex-secondary-window-minutes", "300");
            response.Headers.Add("x-codex-secondary-used-percent", "100");
            return Task.FromResult(response);
        }, _ => Task.FromResult("token"), "ChatGPT");

        var result = new ChatResult();
        Task<ChatResult> Stream() => client.StreamAsync(new ChatRequest(), _ => { }, CancellationToken.None, result);
        if (status == HttpStatusCode.OK) await Stream();
        else await Assert.ThrowsAsync<HttpStatusException>(Stream);

        Assert.Equal(new ChatGptPlanLimits(0, 87.5), result.ChatGptLimits);
    }

    [Fact]
    public async Task Streaming_Updates_Arrive_Before_Text_And_Preserve_The_Other_Window()
    {
        var client = ChatClient.ForChatGpt((_, _, _) =>
        {
            var events = new[]
            {
                """{"type":"codex.rate_limits","rate_limits":{"primary":{"used_percent":16.5,"window_minutes":300}}}""",
                """{"type":"codex.rate_limits","metered_limit_name":"another_bucket","rate_limits":{"primary":{"used_percent":99,"window_minutes":300}}}""",
                """{"type":"response.output_text.delta","delta":"Hi"}""",
                """{"type":"response.completed","response":{}}""",
            };
            var response = new HttpResponseMessage
            {
                Content = new StringContent(string.Concat(events.Select(evt => "data: " + evt + "\n\n"))),
            };
            response.Headers.Add("x-codex-primary-window-minutes", "300");
            response.Headers.Add("x-codex-primary-used-percent", "10");
            response.Headers.Add("x-codex-secondary-window-minutes", "10080");
            response.Headers.Add("x-codex-secondary-used-percent", "20");
            return Task.FromResult(response);
        }, _ => Task.FromResult("token"), "ChatGPT");

        var result = new ChatResult();
        ChatGptPlanLimits? duringStream = null;
        await client.StreamAsync(new ChatRequest(), _ => duringStream = result.ChatGptLimits, CancellationToken.None, result);

        Assert.Equal("Hi", result.Content);
        Assert.Equal(new ChatGptPlanLimits(83.5, 80), duringStream);
        Assert.Equal(duringStream, result.ChatGptLimits);
    }

    [Fact]
    public async Task Responses_Without_Plan_Data_Leave_Both_Windows_Unknown()
    {
        var client = ChatClient.ForChatGpt((_, _, _) =>
        {
            var response = new HttpResponseMessage
            {
                Content = new StringContent("data: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":100}}}\n\n"),
            };
            response.Headers.Add("x-ratelimit-remaining-tokens", "50000");
            return Task.FromResult(response);
        }, _ => Task.FromResult("token"), "ChatGPT");

        var result = await client.StreamAsync(new ChatRequest(), _ => { }, CancellationToken.None);

        Assert.Equal(100, result.Stats.PromptTokens);
        Assert.Equal(new ChatGptPlanLimits(null, null), result.ChatGptLimits);
    }

    [Theory]
    [InlineData("300", "0", 100)]
    [InlineData("300", "130", 0)]
    [InlineData("300", "NaN", null)]
    [InlineData("300", "Infinity", null)]
    [InlineData("300", "-5", null)]
    [InlineData("300", "invalid", null)]
    [InlineData(null, "50", null)]
    [InlineData("1440", "50", null)]
    public void Missing_Or_Unrelated_Windows_Stay_Unknown(string? minutes, string used, int? remaining)
    {
        using var response = new HttpResponseMessage();
        if (minutes != null) response.Headers.Add("x-codex-primary-window-minutes", minutes);
        response.Headers.Add("x-codex-primary-used-percent", used);
        response.Headers.Add("x-ratelimit-remaining-tokens", "50000");

        Assert.Equal(new ChatGptPlanLimits(remaining, null), ChatGptPlanLimits.Read(response.Headers));
    }
}
