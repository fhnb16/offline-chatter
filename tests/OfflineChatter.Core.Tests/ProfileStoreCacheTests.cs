using System.IO;
using System.Linq;
using OfflineChatter.Core.Engine;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class ProfileStoreCacheTests
{
    [Fact]
    public void Repeated_Get_Reads_Disk_Once()
    {
        using var tmp = new TempDir();
        var store = new ProfileStore(tmp.Path);
        store.Get("fast");
        var before = store.DiskReads;
        for (var i = 0; i < 5; i++) Assert.Equal("fast", store.Get("fast").Id);
        Assert.Equal(before, store.DiskReads);
    }

    [Fact]
    public void Save_Invalidates_And_Returned_Profiles_Are_Copies()
    {
        using var tmp = new TempDir();
        var store = new ProfileStore(tmp.Path);
        var p = store.Get("balanced");
        p.ContextSize = 1234; // правка копии не должна попасть в кэш без Save
        Assert.Null(store.Get("balanced").ContextSize);

        store.Save(p);
        Assert.Equal(1234, store.Get("balanced").ContextSize);

        var custom = new LaunchProfile { Id = "mine", Name = "Mine" };
        store.Save(custom);
        Assert.Contains(store.List(), x => x.Id == "mine");
        store.Delete(custom);
        Assert.DoesNotContain(store.List(), x => x.Id == "mine");
    }

    [Fact]
    public void External_Edit_Is_Picked_Up()
    {
        using var tmp = new TempDir();
        var store = new ProfileStore(tmp.Path);
        Assert.Null(store.Get("quality").ContextSize);

        var file = tmp.Combine("quality.json");
        var text = File.ReadAllText(file).Replace("\"Preset\": \"quality\"", "\"Preset\": \"quality\",\n  \"ContextSize\": 777");
        File.WriteAllText(file, text);
        Assert.Equal(777, store.Get("quality").ContextSize);
    }
}
