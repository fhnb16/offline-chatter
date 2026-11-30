using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Storage;
using OfflineChatter.Core.Tools;
using Xunit;

namespace OfflineChatter.Core.Tests;

public sealed class ChatGptToolsTests
{
    [Fact]
    public async Task WebSearch_Call_And_Result_Are_Replayed_In_The_Same_Turn()
    {
        using var search = new WebToolsTests.Site();
        search.Add("/search", "{\"results\":[{\"title\":\"Example source\",\"url\":\"https://example.com/article\"}]}", "application/json");
        using var http = new HttpService(new NetworkSettings { ProxyMode = ProxyMode.None }, new TrustedRoots(), "test");
        var settings = new ToolsSettings { SearxngUrl = search.Url };
        settings.Web.Engine = SearchEngine.Searxng;
        using var registry = new ToolRegistry(settings, http);
        var request = new ChatRequest
        {
            Model = "test",
            Tools = registry.ToOpenAiTools(tool => tool.Id == ToolRegistry.WebSearchId),
            Messages = { new ChatMessage { Role = ChatRole.User, Content = "Search the web for the source" } },
        };
        const string source = "[1] Example source\nhttps://example.com/article";
        var call = FunctionCall("web_search", "offline_chatter");
        var reasoning = new JObject
        {
            ["type"] = "reasoning", ["id"] = "rs_test", ["summary"] = new JArray(), ["encrypted_content"] = "opaque",
        };
        var count = 0;
        var client = ChatClient.ForChatGpt(async (make, option, ct) =>
        {
            using var message = make();
            Assert.Equal("https://api.openai.com/v1/responses", message.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpCompletionOption.ResponseHeadersRead, option);
            var body = JObject.Parse(await message.Content!.ReadAsStringAsync());
            var toolNamespace = Assert.Single((JArray)body["tools"]!);
            Assert.Equal("namespace", (string?)toolNamespace["type"]);
            Assert.Equal("offline_chatter", (string?)toolNamespace["name"]);
            var tool = Assert.Single((JArray)toolNamespace["tools"]!);
            Assert.Equal("web_search", (string?)tool["name"]);
            Assert.False((bool)tool["strict"]!);
            Assert.Equal("string", (string?)tool["parameters"]?["properties"]?["query"]?["type"]);
            var input = (JArray)body["input"]!;
            if (count++ == 0)
            {
                Assert.Equal("user", (string?)Assert.Single(input)["role"]);
                return Stream(Completed(reasoning, call));
            }
            Assert.Equal(4, input.Count);
            Assert.True(JToken.DeepEquals(reasoning, input[1]));
            Assert.True(JToken.DeepEquals(call, input[2]));
            Assert.Equal("function_call_output", (string?)input[3]["type"]);
            Assert.Equal("call_search", (string?)input[3]["call_id"]);
            Assert.Equal(source, ((string)input[3]["output"]!).Replace("\r", ""));
            return Stream(new JObject { ["type"] = "response.output_text.delta", ["delta"] = "I found a source." }, Completed());
        }, _ => Task.FromResult("test-token"), "ChatGPT");

        var first = await client.StreamAsync(request, _ => { }, CancellationToken.None);
        var inv = Assert.Single(first.ToolCalls);
        Assert.Equal("tool_calls", first.Stats.FinishReason);
        Assert.Equal("web_search", inv.Name);
        Assert.Equal("sample query", (string?)JObject.Parse(inv.Arguments)["query"]);
        var searchTool = registry.Find(inv.Name)!;
        Assert.Equal(ConsentMode.Ask, registry.ConsentFor(searchTool));
        var outcome = await registry.ExecuteWithImagesAsync(searchTool, inv.Arguments, CancellationToken.None);
        Assert.False(outcome.IsError, outcome.Text);
        Assert.Contains("sample query", Uri.UnescapeDataString(Assert.Single(search.Requests)));
        request.Messages.Add(new ChatMessage { Role = ChatRole.Assistant, ToolCalls = { inv } });
        request.Messages.Add(new ChatMessage { Role = ChatRole.Tool, ToolCallId = inv.Id, Content = outcome.Text });

        var second = await client.StreamAsync(request, _ => { }, CancellationToken.None);
        Assert.Equal("I found a source.", second.Content);
        Assert.Empty(second.ToolCalls);
        Assert.Equal("stop", second.Stats.FinishReason);
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData("web_search", "offline_chatter", false)]
    [InlineData("web_search", "another_namespace", true)]
    [InlineData("disabled_tool", "offline_chatter", true)]
    public async Task Only_Offered_Functions_Can_Be_Executed(string name, string toolNamespace, bool enabled)
    {
        var network = new NetworkSettings { OfflineMode = !enabled };
        using var http = new HttpService(network, new TrustedRoots(), "test");
        using var registry = new ToolRegistry(new ToolsSettings(), http);
        var request = new ChatRequest { Model = "test", Tools = registry.ToOpenAiTools(tool => tool.Id == ToolRegistry.WebSearchId) };
        var client = ChatClient.ForChatGpt(async (make, _, _) =>
        {
            using var message = make();
            var body = JObject.Parse(await message.Content!.ReadAsStringAsync());
            Assert.Equal(enabled, body["tools"] != null);
            return Stream(Completed(FunctionCall(name, toolNamespace)));
        }, _ => Task.FromResult("test-token"), "ChatGPT");
        var result = await client.StreamAsync(request, _ => { }, CancellationToken.None);
        Assert.Empty(result.ToolCalls);
    }

    [Fact]
    public async Task Interrupted_Stream_Does_Not_Execute_A_Completed_Output_Item()
    {
        using var http = new HttpService(new NetworkSettings(), new TrustedRoots(), "test");
        using var registry = new ToolRegistry(new ToolsSettings(), http);
        var request = new ChatRequest { Model = "test", Tools = registry.ToOpenAiTools(tool => tool.Id == ToolRegistry.WebSearchId) };
        var client = ChatClient.ForChatGpt((_, _, _) => Task.FromResult(Stream(new JObject
        {
            ["type"] = "response.output_item.done", ["item"] = FunctionCall("web_search", "offline_chatter"),
        })), _ => Task.FromResult("test-token"), "ChatGPT");
        var result = new ChatResult();
        await Assert.ThrowsAsync<EndOfStreamException>(() => client.StreamAsync(request, _ => { }, CancellationToken.None, result));
        Assert.Empty(result.ToolCalls);
    }

    private static JObject FunctionCall(string name, string toolNamespace) => new()
    {
        ["type"] = "function_call", ["id"] = "fc_search", ["call_id"] = "call_search", ["name"] = name,
        ["namespace"] = toolNamespace, ["arguments"] = "{\"query\":\"sample query\"}", ["status"] = "completed",
    };

    private static JObject Completed(params JObject[] items) => new()
    {
        ["type"] = "response.completed", ["response"] = new JObject { ["output"] = new JArray(items) },
    };

    private static HttpResponseMessage Stream(params JObject[] events) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(events.Select(evt => "data: " + evt.ToString(Formatting.None) + "\n\n")),
            Encoding.UTF8, "text/event-stream"),
    };
}
