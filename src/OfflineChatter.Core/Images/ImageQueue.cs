using System;
using System.Collections.Generic;
using System.Linq;

namespace OfflineChatter.Core.Images;

public enum ImageJobState { Waiting, Running, Retrying, Completed, Failed, Cancelled }

public sealed class ImageJob<T>
{
    internal ImageJob(T input, bool retry, long bytes)
    {
        Input = input;
        MaxAttempts = retry ? 3 : 1;
        Bytes = bytes;
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public T Input { get; }
    public int MaxAttempts { get; }
    public int Attempt { get; internal set; }
    public ImageJobState State { get; internal set; }
    public string? Error { get; internal set; }
    public DateTime? RetryAt { get; internal set; }
    public bool Finished => State is ImageJobState.Completed or ImageJobState.Cancelled or ImageJobState.Failed;
    internal long Bytes { get; }
}

/// <summary>Owned by one dispatcher. Retrying jobs yield the device to ready jobs during backoff.</summary>
public sealed class ImageQueue<T>
{
    private const long MaxBytes = 192L * 1024 * 1024;
    private readonly List<ImageJob<T>> _jobs = new();
    public IReadOnlyList<ImageJob<T>> Jobs => _jobs;
    public ImageJob<T>? Active { get; private set; }

    public bool Paused { get; set; }

    public bool MoveNext(string id)
    {
        var job = _jobs.FirstOrDefault(j => j.Id == id && j != Active && !j.Finished);
        if (job == null) return false;
        _jobs.Remove(job);
        var index = _jobs.FindIndex(j => !j.Finished && j != Active);
        _jobs.Insert(index < 0 ? _jobs.Count : index, job);
        return true;
    }

    public ImageJob<T>? Add(T input, bool retry, long bytes)
    {
        if (bytes < 0 || bytes > MaxBytes || _jobs.Count(j => !j.Finished) >= 32) return null;
        if (_jobs.Where(j => !j.Finished).Sum(j => j.Bytes) + bytes > MaxBytes) return null;
        while (_jobs.Sum(j => j.Bytes) + bytes > MaxBytes)
            _jobs.Remove(_jobs.First(j => j.Finished));
        var job = new ImageJob<T>(input, retry, bytes);
        _jobs.Add(job);
        return job;
    }

    public ImageJob<T>? StartNext(DateTime utcNow)
    {
        if (Paused || Active != null) return null;
        var job = _jobs.FirstOrDefault(j => !j.Finished && (j.RetryAt == null || j.RetryAt <= utcNow));
        if (job == null) return null;
        // Keep the running job ahead of all pending jobs, including those in backoff.
        var first = _jobs.First(j => !j.Finished);
        if (job != first)
        {
            _jobs.Remove(job);
            _jobs.Insert(_jobs.IndexOf(first), job);
        }
        Active = job;
        job.State = ImageJobState.Running;
        job.Attempt++;
        job.RetryAt = null;
        job.Error = null;
        return job;
    }

    public void Finish(DateTime utcNow, string? error = null, bool retryable = false, bool cancelled = false)
    {
        var job = Active ?? throw new InvalidOperationException();
        Active = null;
        job.Error = cancelled ? null : error;
        if (cancelled) job.State = ImageJobState.Cancelled;
        else if (error == null) job.State = ImageJobState.Completed;
        else if (retryable && job.Attempt < job.MaxAttempts)
        {
            job.State = ImageJobState.Retrying;
            job.RetryAt = utcNow.AddSeconds(job.Attempt == 1 ? 3 : 10);
        }
        else job.State = ImageJobState.Failed;
        if (job.Finished) RecordCompletion(job);
    }

    public bool CancelPending(string id)
    {
        var job = _jobs.FirstOrDefault(j => j.Id == id && j != Active && !j.Finished);
        if (job == null) return false;
        job.State = ImageJobState.Cancelled;
        job.RetryAt = null;
        job.Error = null;
        RecordCompletion(job);
        return true;
    }

    private void RecordCompletion(ImageJob<T> job)
    {
        _jobs.Remove(job);
        var next = _jobs.FindIndex(j => !j.Finished);
        _jobs.Insert(next < 0 ? _jobs.Count : next, job);
        while (_jobs.Count(j => j.Finished) > 16)
            _jobs.Remove(_jobs.First(j => j.Finished));
    }
}
