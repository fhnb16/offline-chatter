using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OfflineChatter.Core.Chat;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Models;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class ModularEngineTests
{
    private static EngineInstall Installed(EngineFamily family, string? shape = null) =>
        new(Path.Combine(Path.GetTempPath(), family.ToString()), new EngineManifest
        {
            Family = family, Shape = shape, Tag = "v0.1.1", Backend = EngineBackend.Cuda, BackendVersion = "13"
        }, false);

    private static EngineRelease Release(EngineFamily family, params string[] names)
    {
        var repo = family == EngineFamily.Strata ? ModularReleases.Strata : ModularReleases.Tundra;
        return new EngineRelease("v0.2.44", DateTime.UtcNow, false, names.Select(name =>
            new ReleaseAsset(name, 100, $"https://github.com/{repo}/releases/download/v0.2.44/{name}", new string('a',64))).ToArray())
        { Family = family };
    }

    [Fact]
    public void TundraUsesVerifiedPortablePython()
    {
        var r = Release(EngineFamily.Tundra, "tundra-0.1.0-windows-x86_64-cuda12.8.zip");
        var v = Assert.Single(AssetMatcher.WindowsVariants(ModularReleases.WithPackages(r, null)));
        Assert.Equal("12.8", v.BackendVersion);
        Assert.Equal(64, v.Controller!.Sha256!.Length);
        Assert.True(v.TotalSize > v.Asset.Size);
        Assert.False(ModularReleases.HasWindowsBuild(r with { Assets = new[] { v.Asset with { Sha256 = null } } }));
        Assert.False(ModularReleases.HasWindowsBuild(r with { Assets = new[] { v.Asset with { DownloadUrl = "https://example.com/run.zip" } } }));
    }

    [Fact]
    public void StrataUpdatesMatchShapeAndDriverBranch()
    {
        var r = Release(EngineFamily.Strata,"strata-control-0.1.96-windows-x86_64.zip","strata-feed.json");
        var package = new JObject
        {
            ["platform"]="windows-x86_64", ["format"]="tar.gz", ["shape"]="inkling2", ["backend"]="cuda",
            ["variant"]="cuda13", ["version"]="0.1.94", ["size"]=12345, ["sha256"]=new string('b',64),
            ["url"]="https://github.com/Niko1221/Strata/releases/download/v0.2.43/strata-inkling-0.1.94-windows-x86_64-cuda13.tar.gz"
        };
        var bad = (JObject)package.DeepClone();
        bad["url"]="https://example.com/bad.tar.gz";
        bad["shape"]="bad";
        var feed = new JObject { ["shape_engines"]=new JObject { ["packages"]=new JArray(bad,package) } };
        var release = ModularReleases.WithPackages(r,feed);
        var variant = Assert.Single(AssetMatcher.WindowsVariants(release));
        Assert.Equal("inkling2",variant.Shape);
        Assert.NotNull(EngineUpdates.Find(Installed(EngineFamily.Strata,"inkling2"),new[] {release}));
        Assert.Null(EngineUpdates.Find(Installed(EngineFamily.Strata,"qwen"),new[] {release}));
        Assert.Null(EngineUpdates.Find(Installed(EngineFamily.Tundra),new[] {release}));
        var old = Installed(EngineFamily.Strata,"inkling2");
        old.Manifest.BackendVersion = "12";
        Assert.Null(EngineUpdates.Find(old,new[] {release}));
        Assert.Empty(EngineUpdates.CleanupCandidates(new[] { old, Installed(EngineFamily.Strata,"qwen"), Installed(EngineFamily.Tundra) }, null));
    }

    [Fact]
    public void OptionsSurviveSaveAndCloneIndependently()
    {
        var a = new LaunchProfile();
        a.Tundra["Scale"] = "-0.5";
        a.Strata["Devices"] = "0,1";
        var b = JsonConvert.DeserializeObject<LaunchProfile>(JsonConvert.SerializeObject(a))!.Clone();
        Assert.Empty(ProfileDiff.Compare(a,b));
        b.Strata["Devices"] = "1,0";
        Assert.Equal("Strata.Devices",Assert.Single(ProfileDiff.Compare(a,b)).Field);
        var c = a.Clone();
        c.Tundra.Clear();
        Assert.Single(a.Tundra);
        Assert.Empty(JsonConvert.DeserializeObject<LaunchProfile>("{}")!.Strata);
    }

    [Fact]
    public void TundraVectorsAndParallelismAreSeparateFromAuthentication()
    {
        var options = new ServerLaunchOptions { ModelPath=@"D:\Модели\qwen.gguf", Modular = new ModularSettings
        {
            ["Split"]="ep", ["Devices"]="1,0", ["Placement"]="nvme", ["Cvec"]=@"D:\вектор 1.gguf;D:\2.gguf",
            ["Scale"]="-0,75", ["Layers"]="4:24", ["NativeArgs"]="--foo \"two words\""
        }};
        var plan = ModularLaunch.Create(Installed(EngineFamily.Tundra),options,"127.0.0.1",8765);
        Assert.Contains("--ep 2 --offload nvme",plan.Preview);
        Assert.Equal(2,plan.Serve.Count(s=>s=="-0.75"));
        Assert.Equal(2,plan.Serve.Count(s=>s=="4:24"));
        Assert.Equal("two words",plan.Native.Last());
        var psi = new System.Diagnostics.ProcessStartInfo { UseShellExecute=false, Arguments=ModularLaunch.HostArguments() };
        Assert.Throws<InvalidDataException>(()=>plan.Configure(psi,"none"));
        plan.Configure(psi,"test-secret");
        Assert.DoesNotContain("test-secret",psi.Arguments);
        Assert.DoesNotContain("test-secret",psi.EnvironmentVariables["OC_PLAN"]);
        Assert.Equal("test-secret",psi.EnvironmentVariables["STRATA_API_KEY"]);
        Assert.True(psi.Arguments.Length < 32000);
        options.Modular["Projection"]="off";
        Assert.DoesNotContain("--cvec",ModularLaunch.Create(Installed(EngineFamily.Tundra),options,"127.0.0.1",1).Serve);
    }

    [Theory]
    [InlineData("0,0","layers","18")]
    [InlineData("0,1","layers","24,8")]
    [InlineData("0,1,2","layers","18,18")]
    [InlineData("0,1,2","tp","")]
    [InlineData("0,1","tp","20")]
    [InlineData("0,-2","auto","")]
    public void RejectsBadSplits(string devices,string mode,string cuts)
    {
        var options = new ServerLaunchOptions { Modular=new ModularSettings {["Devices"]=devices, ["Split"]=mode, ["LayerSplit"]=cuts} };
        Assert.Throws<InvalidDataException>(()=>ModularLaunch.Create(Installed(EngineFamily.Tundra),options,"127.0.0.1",42));
    }

    [Fact]
    public void HelperComesFirstAndLingUsesTierC()
    {
        var opts = new ServerLaunchOptions { Modular=new ModularSettings
        { ["Devices"]="1,0", ["Split"]="layers", ["LayerSplit"]="18", ["Placement"]="nvme", ["NoRemote"]="true" } };
        var plan = ModularLaunch.Create(Installed(EngineFamily.Strata,"qwen"),opts,"127.0.0.1",42);
        Assert.Contains("--gpu-roles 1=helper,0=main --layer-split 18 --no-remote-expert-opt",plan.Preview);
        Assert.Contains("--low-ram mmap",plan.Preview);
        opts.Modular = new ModularSettings { ["Placement"]="nvme", ["Turbo"]="true" };
        Assert.Contains("--tier C --turbo-ssd",ModularLaunch.Create(Installed(EngineFamily.Strata,"ling32"),opts,"127.0.0.1",42).Preview);
    }

    [Theory]
    [InlineData("NV4","NVLink")]
    [InlineData("PHB","PCIe")]
    public void ReportsRealPeerConnection(string code,string display)
    {
        var info = GpuTopology.Describe("0, RTX A, 24 MiB\n1, RTX B, 16 MiB",$" GPU0 GPU1\nGPU0 X {code}\nGPU1 {code} X");
        Assert.Contains(display,info);
        Assert.DoesNotContain("PCIe",GpuTopology.Describe("0, GPU, 8 MiB",""));
        Assert.Null(GpuTopology.Describe("",""));
    }

    private static HfFile FileOf(string path) => new(path, 100, null);

    [Fact]
    public void SelectionKeepsRequiredNgramSeparateFromOptionalVectorsAndVision()
    {
        var kit = ModularCatalog.Models.First(m=>m.Engine==EngineFamily.Tundra && m.Shape=="q4_lite");
        var files = new[] { FileOf("Qwen4-35B-IQ3_S-00001-of-00002.gguf"), FileOf("mmproj-F16.gguf"),
            FileOf("qwen4-cvec-nht.gguf"), FileOf("dflash2-q4.pack"), FileOf("../ngram/evil.gguf") };
        Assert.Empty(ModularCatalog.Select(kit,files).Weights.Quants);
        var bundle = ModularCatalog.Select(kit,files.Append(FileOf("ngram/Qwen4-ngram-IQ4_NL.gguf")));
        Assert.Single(bundle.Required);
        Assert.Single(bundle.Weights.Mmproj);
        Assert.Equal(2,bundle.Optional.Length);
        Assert.Equal(files[0],Assert.Single(bundle.Weights.Quants).Primary);
    }

    [Fact]
    public void RejectIncompleteShardSetsAndIncompatibleArtemis()
    {
        var kit = ModularCatalog.Models.First(m=>m.Engine==EngineFamily.Strata && m.Matches("ISTA-DASLab/Qwen3.8"));
        var file = FileOf("IQ3_S/Qwen3.8-Flash-Next-IQ3_S-00001-of-00002.gguf");
        Assert.Empty(ModularCatalog.Select(kit,new[]{file}).Weights.Quants);
        Assert.Single(ModularCatalog.Select(kit,new[]{file,FileOf(file.Path.Replace("00001","00002"))}).Weights.Quants);
        var dense = new LocalModel { Architecture="qwen35", Path="Artemis.gguf", MmprojPath="mmproj.gguf" };
        Assert.Null(ModularCatalog.Incompatibility(Installed(EngineFamily.Llama),dense));
        Assert.Equal("qwen35",ModularCatalog.Incompatibility(Installed(EngineFamily.Tundra),dense));
        Assert.Equal("qwen35",ModularCatalog.Incompatibility(Installed(EngineFamily.Strata,"qwen"),dense));
    }

    [Fact]
    public void LocalModularChatUsesOpenAiStreamingWithoutLlamaSlotFields()
    {
        using var http = new HttpClient();
        var client = ChatClient.ForLocal(http,"http://127.0.0.1:42/v1","key","Strata",modular:true);
        var body = client.BuildBody(new ChatRequest { Model="test",SlotId=3 },true);
        Assert.Null(body["id_slot"]);
        Assert.Null(body["timings_per_token"]);
        Assert.True((bool)body["stream"]!);
    }
}
