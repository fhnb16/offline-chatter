using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OfflineChatter.Core.Chat;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class ChatStoreCoalesceTests
{
    [Fact]
    public async Task Rapid_Saves_Are_Coalesced_And_Last_Snapshot_Wins()
    {
        using var tmp = new TempDir();
        var store = new ChatStore(tmp.Path);
        var chat = new ChatSession { Title = "t0" };
        chat.Append(new ChatMessage { Role = ChatRole.User, Content = "q" });

        var tasks = Enumerable.Range(1, 10).Select(i =>
        {
            chat.Title = "t" + i;
            return store.SaveAsync(chat);
        }).ToArray();
        Assert.All(await Task.WhenAll(tasks), ok => Assert.True(ok));
        Assert.True(await store.FlushAsync());

        Assert.InRange(store.PhysicalWrites, 1, 2);
        Assert.Equal("t10", Assert.Single(new ChatStore(tmp.Path).LoadAll()).Title);
    }

    [Fact]
    public async Task Unchanged_Chat_Is_Not_Written_Again()
    {
        using var tmp = new TempDir();
        var store = new ChatStore(tmp.Path);
        var chat = new ChatSession { Title = "same" };
        Assert.True(await store.SaveAsync(chat));
        Assert.Equal(1, store.PhysicalWrites);

        Assert.True(await store.SaveAsync(chat));
        Assert.True(await store.SaveAsync(chat));
        Assert.Equal(1, store.PhysicalWrites);

        chat.Append(new ChatMessage { Role = ChatRole.User, Content = "new" });
        Assert.True(await store.SaveAsync(chat));
        Assert.Equal(2, store.PhysicalWrites);
    }

    [Fact]
    public async Task Written_Json_Is_Compact_And_Old_Indented_Files_Still_Load()
    {
        using var tmp = new TempDir();
        var store = new ChatStore(tmp.Path);
        var chat = new ChatSession { Title = "compact" };
        chat.Append(new ChatMessage { Role = ChatRole.User, Content = "q" });
        Assert.True(await store.SaveAsync(chat));
        var text = File.ReadAllText(tmp.Combine(chat.Id + ".json"));
        Assert.DoesNotContain("\n", text);

        // Старый файл с отступами
        var old = new ChatSession { Title = "indented" };
        File.WriteAllText(tmp.Combine(old.Id + ".json"), "{\n  \"Title\": \"indented\",\n  \"Messages\": []\n}");
        Assert.Contains(new ChatStore(tmp.Path).LoadAll(), c => c.Title == "indented");
    }

    [Fact]
    public async Task Late_Save_After_Delete_Does_Not_Resurrect()
    {
        using var tmp = new TempDir();
        var store = new ChatStore(tmp.Path);
        var chat = new ChatSession { Title = "x" };
        await store.SaveAsync(chat);
        chat.Title = "y";
        var save = store.SaveAsync(chat);
        var delete = store.DeleteAsync(chat);
        chat.Title = "z";
        await store.SaveAsync(chat);
        await Task.WhenAll(save, delete);
        Assert.True(await store.FlushAsync());
        Assert.Empty(new ChatStore(tmp.Path).LoadAll());
    }

    [Fact]
    public void Find_Index_Follows_Mutations()
    {
        var chat = new ChatSession();
        var a = chat.Append(new ChatMessage { Role = ChatRole.User, Content = "a" });
        Assert.Same(a, chat.Find(a.Id));
        var b = new ChatMessage { Role = ChatRole.Assistant, Content = "b", ParentId = a.Id };
        chat.Messages.Add(b); // мимо Append
        Assert.Same(b, chat.Find(b.Id));
        chat.Remove(b);
        Assert.Null(chat.Find(b.Id));
        a.Id = "renamed";
        Assert.Same(a, chat.Find("renamed"));
        Assert.Null(chat.Find("missing"));

        // Снимок не делит индекс с оригиналом
        var copy = chat.Messages.Count; Assert.Equal(1, copy);
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(chat, Storage.JsonFile.Settings);
        Assert.DoesNotContain("_index", json);
        Assert.DoesNotContain("Index", json);
    }

    [Fact]
    public void Active_Path_On_Long_Chat_Is_Correct()
    {
        var chat = new ChatSession();
        for (var i = 0; i < 3000; i++)
            chat.Append(new ChatMessage { Role = i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, Content = i.ToString() });
        var path = chat.ActivePath();
        Assert.Equal(3000, path.Count);
        Assert.Equal("0", path[0].Content);
        Assert.Equal("2999", path[^1].Content);
    }
}
