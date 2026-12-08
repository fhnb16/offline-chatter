using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Net;
using OfflineChatter.Core.Storage;
using Xunit;

namespace OfflineChatter.Core.Tests;

/// <summary>Отмена во время паузы между повторами, сохранение очереди и If-Range при докачке.</summary>
public class DownloadResilienceTests
{
    private delegate Task Responder(int number, Dictionary<string, string> headers, Stream stream);

    /// <summary>Сервер со сценарием: каждый запрос получает свой номер и сам пишет ответ в сокет.</summary>
    private sealed class ScriptedServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Responder _responder;
        private readonly List<Dictionary<string, string>> _requests = new();

        public ScriptedServer(Responder responder)
        {
            _responder = responder;
            _listener.Start();
            _ = Task.Run(Loop);
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/file.bin";

        public int Count
        {
            get { lock (_requests) return _requests.Count; }
        }

        public Dictionary<string, string> Request(int number)
        {
            lock (_requests) return _requests[number - 1];
        }

        private async Task Loop()
        {
            while (true)
            {
                TcpClient c;
                try { c = await _listener.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(() => Handle(c));
            }
        }

        private async Task Handle(TcpClient c)
        {
            using (c)
            {
                try
                {
                    var s = c.GetStream();
                    var reader = new StreamReader(s, Encoding.ASCII);
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    string? line;
                    await reader.ReadLineAsync(); // request line
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        var i = line!.IndexOf(':');
                        if (i > 0) headers[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                    }
                    int number;
                    lock (_requests)
                    {
                        _requests.Add(headers);
                        number = _requests.Count;
                    }
                    await _responder(number, headers, s);
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        }

        public void Dispose() => _listener.Stop();
    }

    private static async Task Write(Stream s, string head, byte[]? body = null, int count = -1)
    {
        var hb = Encoding.ASCII.GetBytes(head);
        await s.WriteAsync(hb, 0, hb.Length);
        if (body != null) await s.WriteAsync(body, 0, count < 0 ? body.Length : count);
        await s.FlushAsync();
    }

    private static async Task HoldUntilClosed(Stream s)
    {
        var buf = new byte[16];
        try { while (await s.ReadAsync(buf, 0, buf.Length) > 0) { } }
        catch (IOException) { }
    }

    private static (DownloadManager, HttpService) Create(string? stateFile = null)
    {
        var settings = new NetworkSettings { ProxyMode = ProxyMode.None, TlsMode = TlsMode.System, TimeoutSeconds = 10 };
        var http = new HttpService(settings, new TrustedRoots(), "test");
        return (new DownloadManager(http, settings, stateFile), http);
    }

    private static byte[] Data(int size, int seed)
    {
        var d = new byte[size];
        new Random(seed).NextBytes(d);
        return d;
    }

    private static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 5000)
    {
        for (var t = 0; t < timeoutMs; t += 20)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    private static Responder Always503 => (_, _, s) => Write(s, "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

    [Fact]
    public async Task Cancel_During_Retry_Backoff_Is_Not_Lost()
    {
        using var tmp = new TempDir();
        using var server = new ScriptedServer(Always503);
        var (dm, http) = Create();
        using var _ = http;

        var job = dm.Enqueue(new DownloadJob(server.Url, tmp.Combine("c.bin"), "c.bin"));
        Assert.True(await Eventually(() => server.Count >= 1));
        await Task.Delay(300); // уже в паузе перед повтором (минимум 4 с)

        dm.Cancel(job);

        var done = await Task.WhenAny(job.WhenFinished, Task.Delay(2000));
        Assert.Same(job.WhenFinished, done);
        Assert.False(await job.WhenFinished);
        Assert.Equal(DownloadState.Canceled, job.State);

        await Task.Delay(500);
        Assert.Equal(1, server.Count);
        Assert.Equal(DownloadState.Canceled, job.State);
        Assert.False(File.Exists(job.PartPath));
        Assert.False(File.Exists(tmp.Combine("c.bin")));
    }

    [Fact]
    public async Task Pause_During_Retry_Backoff_Stops_And_Resume_Retries()
    {
        using var tmp = new TempDir();
        var data = Data(100_000, 1);
        using var server = new ScriptedServer((n, _, s) => n == 1
            ? Always503(n, new(), s)
            : Write(s, $"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n", data));
        var (dm, http) = Create();
        using var _ = http;

        var job = dm.Enqueue(new DownloadJob(server.Url, tmp.Combine("p.bin"), "p.bin"));
        Assert.True(await Eventually(() => server.Count >= 1));
        await Task.Delay(300);

        dm.Pause(job);

        Assert.True(await Eventually(() => job.State == DownloadState.Paused, 2000));
        await Task.Delay(500);
        Assert.Equal(1, server.Count);
        Assert.Equal(DownloadState.Paused, job.State);

        dm.Resume(job);
        Assert.True(await job.WhenFinished, job.Error);
        Assert.Equal(data, File.ReadAllBytes(tmp.Combine("p.bin")));
    }

    [Fact]
    public async Task Restart_Restores_Paused_Job_And_Resumes_With_IfRange_Then_Fresh_200_Replaces_Part()
    {
        using var tmp = new TempDir();
        var state = tmp.Combine("cache", "downloads.json");
        var oldData = Data(1_000_000, 1);
        var newData = Data(800_000, 2);
        const int sent = 300_000;

        using var server = new ScriptedServer(async (n, _, s) =>
        {
            if (n == 1)
            {
                // Первая отдача: ETag "a", часть тела, затем молчание — докачка будет по Range
                await Write(s, $"HTTP/1.1 200 OK\r\nContent-Length: {oldData.Length}\r\nETag: \"a\"\r\nConnection: close\r\n\r\n", oldData, sent);
                await HoldUntilClosed(s);
            }
            else
            {
                // Файл сменился: на If-Range не совпавший ETag сервер отвечает 200 целиком
                await Write(s, $"HTTP/1.1 200 OK\r\nContent-Length: {newData.Length}\r\nETag: \"b\"\r\nConnection: close\r\n\r\n", newData);
            }
        });

        var (dm1, http1) = Create(state);
        using var _1 = http1;
        var job1 = new DownloadJob(server.Url, tmp.Combine("out", "m.bin"), "m.bin") { Group = "grp", Resumable = true };
        job1.Headers["Authorization"] = "Bearer super-secret-token";
        dm1.Enqueue(job1);
        Assert.True(await Eventually(() => job1.Received >= sent), "no data received");
        dm1.Pause(job1);
        Assert.True(await Eventually(() => job1.State == DownloadState.Paused, 3000));
        Assert.Equal("\"a\"", job1.ETag);
        dm1.Flush();

        var json = File.ReadAllText(state);
        Assert.DoesNotContain("super-secret-token", json);
        Assert.False(Directory.GetFiles(Path.GetDirectoryName(state)!, "*.tmp").Any());

        // «Перезапуск»: новый менеджер на том же файле
        var (dm2, http2) = Create(state);
        using var _2 = http2;
        dm2.AuthHeaderProvider = () => new Dictionary<string, string> { ["Authorization"] = "Bearer fresh" };
        var job2 = Assert.Single(dm2.Jobs);
        Assert.Equal(job1.Id, job2.Id);
        Assert.Equal(DownloadState.Paused, job2.State);
        Assert.Equal(job1.Url, job2.Url);
        Assert.Equal(job1.TargetPath, job2.TargetPath);
        Assert.Equal("m.bin", job2.DisplayName);
        Assert.Equal("grp", job2.Group);
        Assert.Equal("\"a\"", job2.ETag);
        Assert.True(job2.UsesAuth);
        Assert.True(job2.Received > 0);
        Assert.Equal(new FileInfo(job2.PartPath).Length, job2.Received);
        Assert.Equal(oldData.Length, job2.Total);
        await Task.Delay(300);
        Assert.Equal(1, server.Count); // сам не стартовал

        dm2.Resume(job2);
        Assert.True(await job2.WhenFinished, job2.Error);

        Assert.Equal(2, server.Count);
        var req = server.Request(2);
        Assert.StartsWith("bytes=", req["Range"]);
        Assert.Equal("\"a\"", req["If-Range"]);
        Assert.Equal("Bearer fresh", req["Authorization"]);
        Assert.Equal(newData, File.ReadAllBytes(job2.TargetPath)); // без склейки старой и новой версии
        Assert.False(File.Exists(job2.PartPath));
        Assert.Equal("\"b\"", job2.ETag);
    }

    [Fact]
    public async Task Finished_Jobs_Are_Not_Persisted()
    {
        using var tmp = new TempDir();
        var state = tmp.Combine("downloads.json");
        var data = Data(50_000, 3);
        using var server = new ScriptedServer((_, _, s) => Write(s, $"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n", data));
        var (dm, http) = Create(state);
        using var _ = http;

        var done = dm.Enqueue(new DownloadJob(server.Url, tmp.Combine("done.bin"), "done.bin") { Resumable = true });
        Assert.True(await done.WhenFinished, done.Error);
        var canceled = new DownloadJob(server.Url, tmp.Combine("x.bin"), "x.bin") { Resumable = true };
        dm.Enqueue(canceled);
        dm.Cancel(canceled);
        dm.Flush();

        var (dm2, http2) = Create(state);
        using var _2 = http2;
        Assert.Empty(dm2.Jobs);
    }

    [Fact]
    public async Task Non_Resumable_Jobs_Are_Not_Persisted_And_Restored_Group_Completes_Once()
    {
        using var tmp = new TempDir();
        var state = tmp.Combine("downloads.json");
        var a = Data(60_000, 4);
                // Первые три запроса (менеджер 1) отдают часть тела и зависают до паузы; остальные — целиком
        using var server = new ScriptedServer(async (n, _, s) =>
        {
            if (n <= 3)
            {
                await Write(s, $"HTTP/1.1 200 OK\r\nContent-Length: {a.Length}\r\nConnection: close\r\n\r\n", a, 1000);
                await HoldUntilClosed(s);
            }
            else await Write(s, $"HTTP/1.1 200 OK\r\nContent-Length: {a.Length}\r\nConnection: close\r\n\r\n", a);
        });
        var (dm1, http1) = Create(state);
        using var _1 = http1;

        var j1 = new DownloadJob(server.Url, tmp.Combine("m", "a.gguf"), "a.gguf") { Group = "model:x/y", Resumable = true };
        var j2 = new DownloadJob(server.Url, tmp.Combine("m", "mmproj-a.gguf"), "mmproj-a.gguf") { Group = "model:x/y", Resumable = true };
        var plain = new DownloadJob(server.Url, tmp.Combine("m", "engine.zip"), "engine.zip") { Group = "engine" };
        var all = new[] { j1, j2, plain };
        foreach (var j in all) dm1.Enqueue(j);
        Assert.True(await Eventually(() => j1.Received >= 1000), "no data received");
        foreach (var j in all) dm1.Pause(j);
        Assert.True(await Eventually(() => all.All(j => j.State == DownloadState.Paused), 3000));
        dm1.Flush();
        var json = File.ReadAllText(state);
        Assert.Contains("a.gguf", json);
        Assert.DoesNotContain("engine.zip", json);

        var (dm2, http2) = Create(state);
        using var _2 = http2;
        Assert.Equal(2, dm2.Jobs.Count);
        var raised = new List<RestoredGroupCompletedEventArgs>();
        dm2.RestoredGroupCompleted += (_, e) => { lock (raised) raised.Add(e); };

        foreach (var j in dm2.Jobs) dm2.Resume(j);
        foreach (var j in dm2.Jobs) Assert.True(await j.WhenFinished, j.Error);
        Assert.True(await Eventually(() => { lock (raised) return raised.Count >= 1; }));
        await Task.Delay(300);

        lock (raised)
        {
            var e = Assert.Single(raised);
            Assert.Equal("model:x/y", e.Group);
            Assert.Equal(2, e.CompletedPaths.Count);
            Assert.Contains(tmp.Combine("m", "a.gguf"), e.CompletedPaths);
            Assert.Contains(tmp.Combine("m", "mmproj-a.gguf"), e.CompletedPaths);
        }
    }

    [Fact]
    public void Corrupt_State_File_Is_Ignored()
    {
        using var tmp = new TempDir();
        var state = tmp.Combine("downloads.json");
        File.WriteAllText(state, "{ not json");
        var (dm, http) = Create(state);
        using var _ = http;
        Assert.Empty(dm.Jobs);
    }
}
