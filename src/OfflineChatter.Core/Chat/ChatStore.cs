using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Storage;

namespace OfflineChatter.Core.Chat;

/// <summary>Хранилище чатов: по одному JSON-файлу на чат (chats/{id}.json), атомарная запись.</summary>
public sealed class ChatStore
{
    private readonly string _dir;
    private readonly object _gate = new();
    private readonly Dictionary<string, Write> _writes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _stamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<ChatSession, object> _deleted = new();
    private int _physicalWrites;

    /// <summary>Сколько раз файл чата реально записывался или удалялся (для проверки объединения записей).</summary>
    internal int PhysicalWrites => Volatile.Read(ref _physicalWrites);

    /// <summary>
    /// Одна запись чата в очереди. Пока она ещё не началась (ждёт предыдущую), новый снимок того же чата
    /// просто подменяет содержимое: в файл попадёт последнее состояние, а не каждое промежуточное.
    /// </summary>
    private sealed class Write
    {
        public Write(ChatSession session, ChatSession? snapshot)
        {
            Session = session;
            Snapshot = snapshot;
        }

        public ChatSession Session { get; set; }
        public ChatSession? Snapshot { get; set; }
        public bool Started { get; set; }
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> Completion => Done.Task;
    }

    public ChatStore(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
    }

    private string PathOf(string id) => Path.Combine(_dir, id + ".json");

    /// <summary>
    /// Все чаты: закреплённые, затем новые сверху. Файлы разбираются параллельно (до 4 потоков): при сотнях чатов
    /// с длинной историей это основная часть времени запуска. Вызывать вне UI-потока (<see cref="LoadAllAsync"/>).
    /// </summary>
    public IReadOnlyList<ChatSession> LoadAll()
    {
        var files = Directory.GetFiles(_dir, "*.json");
        var loaded = new ChatSession?[files.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount)) };
        Parallel.For(0, files.Length, options, i => loaded[i] = TryLoad(files[i]));
        return loaded.Where(c => c != null).Select(c => c!)
            .OrderByDescending(c => c.Pinned).ThenByDescending(c => c.UpdatedAt).ToList();
    }

    public Task<IReadOnlyList<ChatSession>> LoadAllAsync() => Task.Run(LoadAll);

    private static ChatSession? TryLoad(string f)
    {
        try
        {
            var chat = JsonFile.Read<ChatSession>(f);
            if (chat == null) return null;
            chat.Id = Path.GetFileNameWithoutExtension(f);
            chat.Messages ??= new List<ChatMessage>();
            foreach (var m in chat.Messages) m.Stats?.FixLegacyPromptCount();
            return chat;
        }
        catch (Exception ex) when (ex is IOException or Newtonsoft.Json.JsonException or UnauthorizedAccessException)
        {
            Log.Warn("Chats", "Cannot read chat " + f, ex);
            return null;
        }
    }

    public void Save(ChatSession chat) => SaveAsync(chat).GetAwaiter().GetResult();

    public void Delete(ChatSession chat) => DeleteAsync(chat).GetAwaiter().GetResult();

    public Task<bool> SaveAsync(ChatSession chat)
    {
        lock (_gate)
        {
            // Позднее завершение генерации не должно вернуть удалённый экземпляр чата.
            if (_deleted.TryGetValue(chat, out _)) return Task.FromResult(true);

            // Ничего не изменилось с прошлой записи — снимок и запись не нужны
            var stamp = Stamp(chat);
            if (_stamps.TryGetValue(chat.Id, out var last) && last == stamp)
                return _writes.TryGetValue(chat.Id, out var pending) ? pending.Completion : Task.FromResult(true);

            _stamps[chat.Id] = stamp;
            return QueueWrite(chat, chat.Snapshot());
        }
    }

    public Task<bool> DeleteAsync(ChatSession chat)
    {
        lock (_gate)
        {
            _deleted.GetValue(chat, _ => new object());
            _stamps.Remove(chat.Id);
            return QueueWrite(chat, null);
        }
    }

    public async Task<bool> FlushAsync()
    {
        lock (_gate)
        {
            foreach (var failed in _writes.Values.Where(w => w.Completion.Status == TaskStatus.RanToCompletion).ToArray())
                QueueWrite(failed.Session, failed.Snapshot);
        }

        while (true)
        {
            Task<bool>[] pending;
            lock (_gate)
            {
                if (_writes.Count == 0) return true;
                pending = _writes.Values.Select(w => w.Completion).Where(task => !task.IsCompleted).ToArray();
                if (pending.Length == 0) return false;
            }
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    // Вызывается под _gate
    private Task<bool> QueueWrite(ChatSession chat, ChatSession? snapshot)
    {
        var id = chat.Id;
        _writes.TryGetValue(id, out var previous);
        if (previous is { Started: false })
        {
            // Предыдущая запись ещё не началась — последний снимок побеждает
            previous.Session = chat;
            previous.Snapshot = snapshot;
            return previous.Completion;
        }

        var write = new Write(chat, snapshot);
        _writes[id] = write;
        _ = Task.Run(() => RunWriteAsync(id, write, previous));
        return write.Completion;
    }

    private async Task RunWriteAsync(string id, Write write, Write? previous)
    {
        try
        {
            if (previous != null) await previous.Completion.ConfigureAwait(false);
            ChatSession session;
            ChatSession? snapshot;
            lock (_gate)
            {
                write.Started = true;
                session = write.Session;
                snapshot = write.Snapshot;
                if (snapshot != null && _deleted.TryGetValue(session, out _))
                {
                    if (_writes.TryGetValue(id, out var current) && current == write) _writes.Remove(id);
                    write.Done.TrySetResult(false);
                    return;
                }
            }

            try
            {
                Interlocked.Increment(ref _physicalWrites);
                if (snapshot == null) File.Delete(PathOf(id));
                // Без отступов: чат бывает на мегабайты, а читается тот же JSON (старые файлы с отступами тоже читаются)
                else JsonFile.WriteAllTextAtomic(PathOf(id), JsonConvert.SerializeObject(snapshot, Formatting.None, JsonFile.Settings));
                lock (_gate)
                {
                    if (_writes.TryGetValue(id, out var current) && current == write) _writes.Remove(id);
                }
                write.Done.TrySetResult(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Error("Chats", "Cannot persist chat " + id, ex);
                lock (_gate) _stamps.Remove(id); // следующее сохранение обязано записать заново
                write.Done.TrySetResult(false);
            }
        }
        catch (Exception ex)
        {
            write.Done.TrySetException(ex);
        }
    }

    /// <summary>
    /// Дешёвая сверка «менялся ли чат»: хэш всего, что попадает в файл (текст сообщений хэшируется, а не копируется).
    /// Нужна только внутри процесса, поэтому подходит обычный string.GetHashCode.
    /// </summary>
    private static long Stamp(ChatSession c)
    {
        long h = 17;
        void Add(long v) => h = unchecked(h * 1000003 ^ v);
        void AddS(string? s) => Add(s == null ? -1 : s.GetHashCode() ^ ((long)s.Length << 32));

        Add(c.UpdatedAt.Ticks);
        Add(c.CreatedAt.Ticks);
        AddS(c.Title);
        Add(c.TitlePending ? 1 : 0);
        Add(c.Pinned ? 1 : 0);
        AddS(c.Folder);
        foreach (var t in c.Tags) AddS(t);
        AddS(c.ModelRef);
        AddS(c.SystemPrompt);
        Add(c.Thinking == null ? -1 : c.Thinking.Value ? 1 : 0);
        Add(c.Reasoning == null ? -1 : (int)c.Reasoning.Value);
        Add(c.ReasoningStyle == null ? -1 : (int)c.ReasoningStyle.Value);
        Add(c.Tools == null ? -1 : c.Tools.Value ? 1 : 0);
        Add(c.ToolPreset == null ? -1 : (int)c.ToolPreset.Value);
        if (c.ToolIds != null) foreach (var t in c.ToolIds) AddS(t);
        Add(c.Temperature == null ? -1 : c.Temperature.Value.GetHashCode());
        Add(c.MaxTokens ?? -1);
        AddS(c.ActiveLeafId);
        Add(c.Messages.Count);
        foreach (var m in c.Messages)
        {
            AddS(m.Id);
            AddS(m.ParentId);
            Add((int)m.Role);
            AddS(m.Content);
            AddS(m.Reasoning);
            AddS(m.ToolCallId);
            AddS(m.Error);
            Add(m.CreatedAt.Ticks);
            Add(m.Attachments.Count);
            foreach (var a in m.Attachments) { AddS(a.Name); Add(a.Data?.Length ?? -1); }
            Add(m.ToolCalls.Count);
            foreach (var t in m.ToolCalls) { AddS(t.Id); AddS(t.Name); AddS(t.Arguments); AddS(t.Result); Add(t.IsError ? 1 : 0); Add(t.Images?.Count ?? -1); }
            if (m.Stats is { } s)
            {
                AddS(s.FinishReason);
                Add(s.CompletionTokens);
                Add(s.PromptTokens);
                Add(s.TotalMs.GetHashCode());
            }
            else Add(-1);
        }
        return h;
    }

    /// <summary>Совпадает ли чат с поисковой строкой (заголовок и текст всех сообщений).</summary>
    public static bool Matches(ChatSession chat, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var q = query.Trim();
        return chat.Title.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0
               || chat.Messages.Any(m => m.Content.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0);
    }
}
