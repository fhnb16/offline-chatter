using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using OfflineChatter.Core.Images;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class WebpPluginTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oc-webp-" + Guid.NewGuid().ToString("N"));

    public WebpPluginTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string MakeZip(string entryName, string content)
    {
        var zip = Path.Combine(_dir, "test.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            var e = archive.CreateEntry(entryName);
            using var w = new StreamWriter(e.Open());
            w.Write(content);
        }
        return zip;
    }

    [Fact]
    public void Extracts_Only_Cwebp_From_Official_Layout()
    {
        var zip = MakeZip(WebpPlugin.ZipEntry, "exe");
        var target = Path.Combine(_dir, "out");
        Directory.CreateDirectory(target);
        WebpPlugin.ExtractCwebp(zip, target);
        Assert.Equal("exe", File.ReadAllText(Path.Combine(target, "cwebp.exe")));
        Assert.Single(Directory.GetFiles(target));
        Assert.True(new WebpPlugin(target).IsInstalled);
    }

    [Fact]
    public void Rejects_Archive_Without_Cwebp()
    {
        var zip = MakeZip("other/bin/dwebp.exe", "x");
        Assert.Throws<InvalidDataException>(() => WebpPlugin.ExtractCwebp(zip, _dir));
        Assert.False(File.Exists(Path.Combine(_dir, "cwebp.exe")));
    }

    [Fact]
    public void Hash_Check_Is_Case_Insensitive_And_Strict()
    {
        var file = Path.Combine(_dir, "a.bin");
        File.WriteAllText(file, "hello");
        using var sha = SHA256.Create();
        var hex = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes("hello"))).Replace("-", "");
        Assert.True(WebpPlugin.HashMatches(file, hex.ToLowerInvariant()));
        Assert.True(WebpPlugin.HashMatches(file, hex));
        Assert.False(WebpPlugin.HashMatches(file, WebpPlugin.Sha256));
    }

    [Fact]
    public void Args_Quote_Paths_And_Clamp_Quality()
    {
        var args = WebpPlugin.BuildArgs(@"C:\My Images\a.png", @"D:\out dir\b.webp", 150);
        Assert.Contains("-q 100", args);
        Assert.Contains("\"C:\\My Images\\a.png\"", args);
        Assert.EndsWith("-o \"D:\\out dir\\b.webp\"", args);
        Assert.Contains("-q 0", WebpPlugin.BuildArgs("a", "b", -5));
    }

    [Fact]
    public void Remove_Deletes_Folder_And_Missing_Folder_Is_Fine()
    {
        var folder = Path.Combine(_dir, "webp");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "cwebp.exe"), "x");
        var plugin = new WebpPlugin(folder);
        plugin.Remove();
        Assert.False(plugin.IsInstalled);
        plugin.Remove();
    }
}
