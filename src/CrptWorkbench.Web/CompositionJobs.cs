using System.Data.Common;
using System.Text;
using CrptWorkbench.Application;
using CrptWorkbench.Domain;
using CrptWorkbench.Infrastructure;

namespace CrptWorkbench.Web;

public enum CompositionJobState { Queued, Running, Completed, Canceled, Failed }

public sealed record CompositionJobStatus(Guid Id, CompositionJobState State, int Inputs, int CheckedContents,
    string Progress, DateTimeOffset? ExpiresAt, string? Error);

public sealed class CompositionJobs(TimeProvider time)
{
    private readonly object _gate = new();
    private readonly Dictionary<ComparisonScope, Job> _jobs = [];

    public async Task<CompositionJobStatus> StartAsync(ComparisonScope scope, Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(bytes, ct)) > 0)
        {
            if (buffer.Length + read > CompositionComparison.MaxBytes)
                throw new InvalidDataException("Допустим TXT UTF-8 размером до 2 МиБ.");
            buffer.Write(bytes, 0, read);
        }
        var text = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        using var lines = new StringReader(text.TrimStart('\uFEFF'));
        var inputs = new List<string>();
        var number = 0;
        while (lines.ReadLine() is { } line)
        {
            number++;
            var value = MarkingCodeInput.TrimAfterGroupSeparator(line.Trim()).Trim();
            if (value.Length == 0) continue;
            if (!CompositionComparison.ValidCode(value))
                throw new InvalidDataException($"Строка {number}: укажите один код от 18 до 74 символов.");
            if (inputs.Count == CompositionComparison.MaxInput)
                throw new InvalidDataException("Допустимо до 10 000 входных кодов за одну сверку.");
            inputs.Add(value);
        }
        if (inputs.Count == 0) throw new InvalidDataException("Добавьте хотя бы один код.");
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Expire();
            if (_jobs.ContainsKey(scope)) throw new InvalidOperationException("Сначала очистите предыдущую сверку.");
            if (_jobs.Count >= 12) throw new InvalidOperationException("Достигнут предел временных сверок. Освободите место и повторите.");
            var job = new Job(scope, inputs);
            _jobs.Add(scope, job);
            return job.Status;
        }
    }

    public CompositionJobStatus? Get(ComparisonScope scope)
    {
        lock (_gate)
        {
            Expire();
            return _jobs.GetValueOrDefault(scope)?.Status;
        }
    }

    public CompositionReport? Read(ComparisonScope scope, Guid id)
    {
        lock (_gate)
        {
            Expire();
            return _jobs.TryGetValue(scope, out var job) && job.Status.Id == id ? job.Report : null;
        }
    }

    public void Cancel(ComparisonScope scope, Guid id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(scope, out var job) || job.Status.Id != id) return;
            if (job.Status.State == CompositionJobState.Queued) Finish(job, CompositionJobState.Canceled);
            if (job.Status.State == CompositionJobState.Running) job.Cancellation.Cancel();
        }
    }

    public void Clear(ComparisonScope scope, Guid id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(scope, out var job) || job.Status.Id != id || job.Status.ExpiresAt is null) return;
            _jobs.Remove(scope);
            job.Cancellation.Dispose();
        }
    }

    internal Job? Claim()
    {
        lock (_gate)
        {
            Expire();
            var job = _jobs.Values.FirstOrDefault(job => job.Status.State == CompositionJobState.Queued);
            if (job is not null) job.Status = job.Status with { State = CompositionJobState.Running, Progress = "Чтение источников" };
            return job;
        }
    }

    internal void Update(Job job, string progress)
    {
        lock (_gate) job.Status = job.Status with { Progress = progress };
    }

    internal void Finish(Job job, CompositionJobState state, CompositionReport? report = null, string? error = null)
    {
        lock (_gate)
        {
            if (job.Cancellation.IsCancellationRequested)
            {
                state = CompositionJobState.Canceled;
                report = null;
                error = null;
            }
            job.Report = report;
            job.Inputs.Clear();
            job.Status = job.Status with { State = state, CheckedContents = report?.CheckedContents ?? 0,
                Error = error, ExpiresAt = time.GetUtcNow().AddHours(24) };
        }
    }

    private void Expire()
    {
        var now = time.GetUtcNow();
        foreach (var job in _jobs.Values.Where(job => job.Status.ExpiresAt <= now).ToArray())
        {
            _jobs.Remove(job.Scope);
            job.Cancellation.Dispose();
        }
    }

    internal sealed class Job(ComparisonScope scope, List<string> inputs)
    {
        public ComparisonScope Scope { get; } = scope;
        public List<string> Inputs { get; } = inputs;
        public CancellationTokenSource Cancellation { get; } = new();
        public CompositionJobStatus Status { get; set; } =
            new(Guid.NewGuid(), CompositionJobState.Queued, inputs.Count, 0, "Ожидает запуска", null, null);
        public CompositionReport? Report { get; set; }
    }
}

public sealed class CompositionWorker(CompositionJobs jobs, IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            while (!stoppingToken.IsCancellationRequested && jobs.Claim() is { } job)
                await ProcessAsync(job, stoppingToken);
    }

    private async Task ProcessAsync(CompositionJobs.Job job, CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.Cancellation.Token);
        var ct = cancellation.Token;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var options = services.GetRequiredService<CrptIntegrationOptions>();
            var profile = await services.GetRequiredService<IProfileRepository>().GetAsync(job.Scope.ProfileId, ct);
            if (profile is null || options.Mode != job.Scope.Mode)
            {
                jobs.Finish(job, CompositionJobState.Failed, error: "Профиль или режим сверки больше недоступен.");
                return;
            }
            ICompositionSource trace;
            if (options.Mode == CrptIntegrationMode.Mock) trace = new MockTraceCompositionSource();
            else
            {
                var connection = await services.GetRequiredService<ISecretStore>()
                    .GetAsync($"profile:{profile.Id}:tracex:connection-string", ct);
                trace = string.IsNullOrWhiteSpace(connection) ? new UnavailableTrace("Подключение TraceX не настроено.")
                    : new TraceXCompositionSource(services.GetRequiredService<ITraceXDbConnectionFactory>(),
                        profile.TraceXDatabaseProvider, connection);
            }
            var trueApi = new TrueApiCompositionSource(services.GetRequiredService<ITrueApiClient>(), profile, job.Status.Id);
            var report = await CompositionComparison.CompareAsync(job.Inputs, new TraceWithErrors(trace), trueApi,
                progress => jobs.Update(job, progress), ct);
            jobs.Finish(job, CompositionJobState.Completed, report);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { jobs.Finish(job, CompositionJobState.Canceled); }
        catch (CompositionLimitException error) { jobs.Finish(job, CompositionJobState.Failed, error: error.Message); }
        catch (Exception) { jobs.Finish(job, CompositionJobState.Failed, error: "Не удалось выполнить сверку."); }
    }

    private sealed class TraceWithErrors(ICompositionSource source) : ICompositionSource
    {
        private UnavailableTrace? _failure;
        public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ReadChildrenAsync(string[] codes, CancellationToken ct)
        {
            try { return await (_failure ?? source).ReadChildrenAsync(codes, ct); }
            catch (Exception error) when (IsReadFailure(error, ct))
            {
                return new Dictionary<string, IReadOnlyList<string>>();
            }
        }

        public async Task<IReadOnlyDictionary<string, CompositionNode>> ReadAsync(string[] codes, CancellationToken ct)
        {
            try { return await (_failure ?? source).ReadAsync(codes, ct); }
            catch (Exception error) when (IsReadFailure(error, ct))
            {
                _failure = new("Не удалось прочитать состав из TraceX. Проверьте подключение, схему и права чтения.");
                return await _failure.ReadAsync(codes, ct);
            }
        }

        private static bool IsReadFailure(Exception error, CancellationToken ct) =>
            error is DbException or TimeoutException or InvalidCastException or InvalidOperationException ||
            (error is OperationCanceledException && !ct.IsCancellationRequested);
    }

    private sealed class UnavailableTrace(string reason) : ICompositionSource
    {
        public Task<IReadOnlyDictionary<string, CompositionNode>> ReadAsync(string[] codes, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, CompositionNode>>(codes.ToDictionary(
                code => code, code => CompositionNode.Unavailable(code, reason), StringComparer.Ordinal));
    }
}
