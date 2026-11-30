using System.Collections.Concurrent;
using DicomTestKit.Operations;

namespace DicomTestKit.Web;

public sealed record JobLine(int Seq, string Level, string Text, DateTime At);

/// <summary>A long-running operation started from the web UI; its log is polled incrementally.</summary>
public sealed class Job : IOpLog
{
    private const int MaxLines = 20000;
    private readonly List<JobLine> _lines = [];
    private readonly Lock _gate = new();

    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public DateTime StartedAt { get; } = DateTime.Now;
    public DateTime? FinishedAt { get; private set; }
    public string Status { get; private set; } = "running";
    public object? Result { get; private set; }
    public CancellationTokenSource Cancel { get; } = new();

    public void Line(string text, OpLevel level = OpLevel.Info)
    {
        lock (_gate)
        {
            if (_lines.Count >= MaxLines) _lines.RemoveAt(0);
            _lines.Add(new JobLine(_lines.Count == 0 ? 1 : _lines[^1].Seq + 1, level.ToString().ToLowerInvariant(), text, DateTime.Now));
        }
    }

    public List<JobLine> Since(int seq) { lock (_gate) return _lines.Where(l => l.Seq > seq).ToList(); }

    public void Finish(string status, object? result = null)
    {
        Result = result;
        FinishedAt = DateTime.Now;
        Status = status;
    }

    public object Summary() => new
    {
        id = Id, kind = Kind, title = Title, status = Status, startedAt = StartedAt, finishedAt = FinishedAt,
        lines = Since(0).Count,
    };
}

public sealed class JobManager
{
    private readonly ConcurrentDictionary<string, Job> _jobs = new();

    public IEnumerable<Job> All => _jobs.Values.OrderByDescending(j => j.StartedAt);
    public Job? Get(string id) => _jobs.GetValueOrDefault(id);

    /// <summary>Runs <paramref name="work"/> in the background. It returns (exit code, result object).</summary>
    public Job Start(string kind, string title, Func<Job, CancellationToken, Task<(int Code, object? Result)>> work)
    {
        var job = new Job { Id = Guid.NewGuid().ToString("N")[..10], Kind = kind, Title = title };
        _jobs[job.Id] = job;
        foreach (var old in _jobs.Values.OrderByDescending(j => j.StartedAt).Skip(50)) _jobs.TryRemove(old.Id, out _);
        _ = Task.Run(async () =>
        {
            try
            {
                var (code, result) = await work(job, job.Cancel.Token);
                job.Finish(code == 0 ? "succeeded" : "failed", result);
            }
            catch (OperationCanceledException)
            {
                job.Line("Cancelled", OpLevel.Warn);
                job.Finish("cancelled");
            }
            catch (Exception ex)
            {
                job.Line(ex.Message, OpLevel.Error);
                job.Finish("failed");
            }
        });
        return job;
    }
}
