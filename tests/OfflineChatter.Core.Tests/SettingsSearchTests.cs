using OfflineChatter.Core.Text;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class SettingsSearchTests
{
    [Theory]
    [InlineData("Proxy type", "proxy", true)]
    [InlineData("Proxy type", "PROXY", true)]
    [InlineData("Тип прокси", "ПРОКСИ", true)]
    [InlineData("Тип прокси", "прокси", true)]
    [InlineData("Ёмкость контекста", "емкость", true)]
    [InlineData("Proxy type", "type proxy", true)]
    [InlineData("Proxy type", "proxy port", false)]
    [InlineData("Proxy type", "", true)]
    [InlineData("Proxy type", "   ", true)]
    [InlineData("Proxy type", null, true)]
    [InlineData("", "proxy", false)]
    [InlineData(null, "proxy", false)]
    public void Matches_Words_Ignoring_Case(string? text, string? query, bool expected) =>
        Assert.Equal(expected, SettingsSearch.Matches(text, query));
}
