using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OfflineChatter.Core.Chat;

/// <summary>
/// Читающая обёртка над потоком ответа: если очередное чтение не получает ни байта дольше заданного времени,
/// поток закрывается и чтение завершается <see cref="TimeoutException"/>. Без неё оборванный на полпути облачный
/// ответ висит до нажатия «Стоп» (у HttpService и LocalHttp таймаут чтения потока бесконечный).
/// Считается только ожидание данных от сервера: время обработки прочитанного таймером не учитывается.
/// </summary>
public sealed class IdleTimeoutStream : Stream
{
    private readonly Stream _inner;
    private readonly object _gate = new();
    private TaskCompletionSource<bool>? _current;
    private bool _timedOut;
    private bool _gotData;

    public IdleTimeoutStream(Stream inner, TimeSpan firstReadTimeout, TimeSpan idleTimeout)
    {
        _inner = inner;
        FirstReadTimeout = firstReadTimeout;
        IdleTimeout = idleTimeout;
    }

    /// <summary>Сколько ждать первых байтов (у локального сервера — обработка длинного промпта).</summary>
    public TimeSpan FirstReadTimeout { get; }

    /// <summary>Сколько ждать следующих байтов после первых.</summary>
    public TimeSpan IdleTimeout { get; }

    private TimeSpan Limit => _gotData ? IdleTimeout : FirstReadTimeout;

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_timedOut) throw NewTimeout();
            _current = expired;
        }
        var limit = Limit;
        // Таймер на каждое чтение: запоздавший колбэк прошлого чтения не может закрыть поток текущего
        using var timer = new Timer(_ => OnExpired(expired), null, limit > TimeSpan.Zero ? limit : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            var read = _inner.ReadAsync(buffer, offset, count, cancellationToken);
            var finished = await Task.WhenAny(read, expired.Task).ConfigureAwait(false);
            if (finished != read)
            {
                _ = read.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // результат уже не нужен
                throw NewTimeout();
            }
            var n = await read.ConfigureAwait(false);
            if (n > 0) _gotData = true;
            return n;
        }
        catch (Exception ex) when (ex is not TimeoutException && TimedOut)
        {
            // поток закрыт нашим таймером — настоящая причина в таймауте, а не в «объект удалён»
            throw NewTimeout();
        }
        finally
        {
            lock (_gate) { if (ReferenceEquals(_current, expired)) _current = null; }
        }
    }

    private bool TimedOut { get { lock (_gate) return _timedOut; } }

    private void OnExpired(TaskCompletionSource<bool> read)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, read)) return;
            _timedOut = true;
        }
        read.TrySetResult(true);
        try { _inner.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private TimeoutException NewTimeout() => new(FormattableString.Invariant($"No data from the server for {Limit.TotalSeconds:0.##} s"));

    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
