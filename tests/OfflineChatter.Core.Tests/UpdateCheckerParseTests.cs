using System;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Net;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class UpdateCheckerParseTests
{
    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("release-1.2.3-beta", "1.2.3")]
    public void ParseVersion_Reads_Tags(string tag, string expected) =>
        Assert.Equal(Version.Parse(expected), UpdateChecker.ParseVersion(tag));

    [Theory]
    [InlineData("v99999999999.1")]
    [InlineData("1.99999999999")]
    [InlineData("1.2.99999999999")]
    [InlineData("nightly")]
    public void ParseVersion_Overflow_Or_Garbage_Is_Null(string tag) =>
        Assert.Null(UpdateChecker.ParseVersion(tag));

    [Fact]
    public void Pick_Skips_Prereleases()
    {
        var releases = JArray.Parse(@"[
          {""tag_name"":""v0.5.0-rc1"",""draft"":false,""prerelease"":true,""assets"":[]},
          {""tag_name"":""v0.4.0"",""draft"":false,""prerelease"":false,""assets"":[]}
        ]");
        var info = UpdateChecker.Pick(releases, UpdateChecker.Repo, new Version(0, 3, 0));
        Assert.True(info.Available);
        Assert.Equal("v0.4.0", info.LatestTag);

        var onlyPre = JArray.Parse(@"[{""tag_name"":""v0.5.0"",""prerelease"":true,""assets"":[]}]");
        Assert.False(UpdateChecker.Pick(onlyPre, UpdateChecker.Repo, new Version(0, 3, 0)).Available);
    }
}
