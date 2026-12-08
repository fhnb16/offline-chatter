using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Chat;
using Xunit;

namespace OfflineChatter.Core.Tests;

public class ChatIdleTimeoutTests
{
    /// <summary>Отдаёт заготовленные байты, затем «зависает», пока поток не закроют.</summary>
    private sealed class StallingStream : Stream
    {
        private readonly byte[] _data;
        private int _pos;
        private readonly TaskCompletionSource<int> _stall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _delayBeforeFirstMs;

        public StallingStream(string head, int delayBeforeFirstMs = 0)
        {
            _data = Encoding.UTF8.GetBytes(head);
            _delayBeforeFirstMs = delayBeforeFirstMs;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_pos == 0 && _delayBeforeFirstMs > 0) await Task.Delay(_delayBeforeFirstMs).ConfigureAwait(false);
            if (_pos < _data.Length)
            {
                var n = Math.Min(count, _data.Length - _pos);
                Array.Copy(_data, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            return await _stall.Task.ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            _stall.TrySetException(new ObjectDisposedException(nameof(StallingStream)));
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static ChatClient Client(Stream body, ProviderQuirks quirks)
    {
        Task<HttpResponseMessage> Send(Func<HttpRequestMessage> make, HttpCompletionOption opt, CancellationToken ct)
        {
            var content = new StreamContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
        return new ChatClient(Send, "http://127.0.0.1:1/v1", "k", quirks, "test");
    }

    private const string FirstChunk = "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}\n\n";

    private static ChatRequest Request() => new() { Model = "m", Messages = { new ChatMessage { Role = ChatRole.User, Content = "q" } } };

    [Fact]
    public async Task Stalled_Remote_Stream_Times_Out_Quickly()
    {
        var client = Client(new StallingStream(FirstChunk), new ProviderQuirks());
        client.IdleTimeout = TimeSpan.FromMilliseconds(300);
        var result = new ChatResult();

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => client.StreamAsync(Request(), _ => { }, CancellationToken.None, result));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Contains("No data from the server", ex.Message);
        Assert.Equal("Hi", result.Content); // что успело прийти — сохраняется
    }

    [Fact]
    public async Task Local_Server_Waits_Longer_Before_First_Chunk()
    {
        // Молчание до первого чанка дольше IdleTimeout, но короче FirstChunkTimeout: не ошибка
        var client = Client(new StallingStream(FirstChunk, delayBeforeFirstMs: 600), ProviderPresets.LocalLlama);
        client.IdleTimeout = TimeSpan.FromMilliseconds(300);
        client.FirstChunkTimeout = TimeSpan.FromSeconds(20);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => client.StreamAsync(Request(), _ => { }, CancellationToken.None));
        // таймаут сработал уже после первого чанка (по IdleTimeout), а не до него
        Assert.Contains("0.3", ex.Message);
    }

    [Fact]
    public async Task User_Cancel_Still_Reports_Cancellation()
    {
        var client = Client(new StallingStream(FirstChunk), new ProviderQuirks());
        using var cts = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.StreamAsync(Request(), _ => { }, cts.Token));
    }

    [Fact]
    public void ChatResult_Accumulates_And_Reads_Lazily()
    {
        var r = new ChatResult();
        for (var i = 0; i < 1000; i++) { r.AppendContent("a"); r.AppendReasoning("b"); }
        Assert.Equal(1000, r.Content.Length);
        r.AppendContent("z");
        Assert.EndsWith("az", r.Content);
        r.Content = "x";
        r.AppendContent("y");
        Assert.Equal("xy", r.Content);
        Assert.Equal(1000, r.Reasoning.Length);
    }
}
