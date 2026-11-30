using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CrptWorkbench.Domain;
using Microsoft.Data.Sqlite;

namespace CrptWorkbench.Infrastructure;

public sealed class ListComparisonStore : IListComparisonStore, IDisposable
{
    public const long MaxFileBytes = 512L * 1024 * 1024;
    public const long MaxRows = 1_000_000;
    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, Source> _sources = new();
    private readonly ConcurrentDictionary<Guid, Job> _jobs = new();
    private readonly SemaphoreSlim _processor = new(1);
    private bool _disposed;
    private sealed record Source(ComparisonScope Scope, ComparisonSource Info, string Path, DateTimeOffset Created)
    {
        public readonly SemaphoreSlim Gate = new(1);
    }
    private sealed class Job(ComparisonScope scope, Guid a, ComparisonSourceOptions oa, Guid b, ComparisonSourceOptions ob, ComparisonMode mode, DateTimeOffset created)
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly ComparisonScope Scope = scope;
        public readonly Guid A = a, B = b;
        public readonly ComparisonSourceOptions OptionsA = oa, OptionsB = ob;
        public readonly ComparisonMode Mode = mode;
        public readonly DateTimeOffset Created = created;
        public readonly CancellationTokenSource Cancellation = new();
        public readonly SemaphoreSlim Gate = new(1);
        public readonly object Sync = new();
        public string State = "Queued", Stage = "В очереди";
        public long RowsA, RowsB, SkippedA, SkippedB;
        public string? Error;
        public DateTimeOffset? Expires;
        public IReadOnlyDictionary<ComparisonGroup, long> Counts = EmptyCounts();
        public bool Clearing;
    }
    private static IReadOnlyDictionary<ComparisonGroup, long> EmptyCounts() => Enum.GetValues<ComparisonGroup>().ToDictionary(x => x, _ => 0L);

    public ListComparisonStore(string dataDirectory, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        var root = Path.GetFullPath(Path.Combine(dataDirectory, "list-comparison-temp"));
        Directory.CreateDirectory(root);
        foreach (var directory in Directory.EnumerateDirectories(root))
            if (Guid.TryParseExact(Path.GetFileName(directory), "N", out _) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                DeleteGeneratedDirectory(directory);
        _directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public async Task<ComparisonSource> UploadAsync(ComparisonScope scope, string name, Stream source, CancellationToken cancellationToken)
    {
        CheckScope(scope);
        var format = ComparisonSourceReader.Format(name);
        var id = Guid.NewGuid(); var path = PathFor(id, ".source");
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                var buffer = new byte[65536]; long size = 0; int n;
                while ((n = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    size += n;
                    if (size > MaxFileBytes) throw new FormatException("Размер источника превышает 512 МиБ.");
                    await output.WriteAsync(buffer.AsMemory(0, n), cancellationToken);
                }
            }
            var info = new ComparisonSource(id, Path.GetFileName(name)[..Math.Min(Path.GetFileName(name).Length, 260)], format);
            _sources[id] = new(scope, info, path, _time.GetUtcNow());
            return info;
        }
        catch { File.Delete(path); throw; }
    }

    public async Task<ComparisonInspection> InspectAsync(ComparisonScope scope, Guid sourceId, ComparisonSourceOptions options, CancellationToken cancellationToken)
    {
        var source = FindSource(scope, sourceId); ComparisonSourceReader.Validate(source.Info, options);
        await source.Gate.WaitAsync(cancellationToken);
        try { return await Task.Run(() =>
        {
            var reader = new ComparisonSourceReader(); IReadOnlyList<string> sheets = [];
            var scratch = PathFor(Guid.NewGuid(), ".scratch");
            try
            {
                if (source.Info.Format == "xlsx")
                {
                    using var zip = System.IO.Compression.ZipFile.OpenRead(source.Path);
                    sheets = reader.Sheets(zip).Select(x => x.Name).ToArray();
                    reader = new ComparisonSourceReader();
                }
                var preview = new List<string>(); var columns = 1; var seen = 0; string? error = null;
                if (source.Info.Format == "xlsx") columns = new ComparisonSourceReader().InspectColumns(source.Path, options.Sheet, cancellationToken);
                try
                {
                    foreach (var row in reader.Read(source.Path, options, scratch, cancellationToken))
                    {
                        columns = Math.Max(columns, row.Columns);
                        if (options.SkipHeader && row.Number == 1) continue;
                        ValidateValue(row.Value, row.Number);
                        preview.Add(row.Value);
                        if (++seen >= 20) break;
                    }
                }
                catch (FormatException ex) { error = ex.Message; }
                return new ComparisonInspection(sheets, Enumerable.Range(1, Math.Max(columns, options.Column)).Select(x => new ComparisonColumn(x, $"Столбец {ColumnLabel(x)}")).ToArray(), preview, error);
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or DecoderFallbackException)
            { throw new FormatException("Не удалось прочитать источник. Проверьте формат файла и кодировку UTF-8."); }
            finally { DeleteDatabase(scratch); }
        }, cancellationToken); }
        finally { source.Gate.Release(); }
    }

    public Task<Guid> StartAsync(ComparisonScope scope, Guid sourceA, ComparisonSourceOptions optionsA, Guid sourceB, ComparisonSourceOptions optionsB, ComparisonMode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(mode)) throw new FormatException("Неизвестный режим сравнения.");
        ComparisonSourceReader.Validate(FindSource(scope, sourceA).Info, optionsA);
        ComparisonSourceReader.Validate(FindSource(scope, sourceB).Info, optionsB);
        var job = new Job(scope, sourceA, optionsA, sourceB, optionsB, mode, _time.GetUtcNow());
        _jobs[job.Id] = job;
        return Task.FromResult(job.Id);
    }

    public Task<ComparisonStatus?> GetAsync(ComparisonScope scope, Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested(); CheckScope(scope);
        if (!TryJob(scope, id, out var job)) return Task.FromResult<ComparisonStatus?>(null);
        lock (job.Sync)
            return Task.FromResult<ComparisonStatus?>(new(job.Id, job.State, job.Stage, Interlocked.Read(ref job.RowsA), Interlocked.Read(ref job.RowsB), Interlocked.Read(ref job.SkippedA), Interlocked.Read(ref job.SkippedB), job.Expires, job.Error, job.Counts,
                job.State == "Completed" && job.Counts[ComparisonGroup.OnlyA] == 0 && job.Counts[ComparisonGroup.OnlyB] == 0 && job.Counts[ComparisonGroup.DifferentCount] == 0, job.Mode));
    }

    public async Task<ComparisonPage> PageAsync(ComparisonScope scope, Guid id, ComparisonGroup group, string? cursor, CancellationToken cancellationToken)
    {
        var job = FindJob(scope, id);
        await job.Gate.WaitAsync(cancellationToken);
        try
        {
            EnsureCompleted(job);
            return await Task.Run(() =>
            {
                using var db = Open(id);
                using var command = db.CreateCommand();
                command.CommandText = $"SELECT Key,A,B FROM Entries WHERE {Condition(group)} AND ($cursor IS NULL OR Key > $cursor COLLATE BINARY) ORDER BY Key COLLATE BINARY LIMIT 101";
                command.Parameters.AddWithValue("$cursor", (object?)cursor ?? DBNull.Value);
                using var rows = command.ExecuteReader(); var result = new List<ComparisonRow>();
                while (rows.Read()) { cancellationToken.ThrowIfCancellationRequested(); result.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2))); }
                var next = result.Count > 100 ? result[99].Key : null;
                if (result.Count > 100) result.RemoveAt(100);
                return new ComparisonPage(result, next, job.Counts[group]);
            }, cancellationToken);
        }
        finally { job.Gate.Release(); }
    }

    public async Task WriteExportAsync(ComparisonScope scope, Guid id, ComparisonGroup group, bool csv, Stream output, CancellationToken cancellationToken)
    {
        var job = FindJob(scope, id);
        await job.Gate.WaitAsync(cancellationToken);
        try
        {
            EnsureCompleted(job);
            await Task.Run(async () =>
            {
                using var db = Open(id); using var command = db.CreateCommand();
                command.CommandText = $"SELECT Key,A,B FROM Entries WHERE {Condition(group)} ORDER BY Key COLLATE BINARY";
                using var rows = command.ExecuteReader();
                await using var writer = new StreamWriter(output, new UTF8Encoding(csv), 65536, leaveOpen: true);
                if (csv) await writer.WriteLineAsync("Код;Количество в А;Количество в Б;Разница А − Б".AsMemory(), cancellationToken);
                while (rows.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested(); var value = rows.GetString(0);
                    var line = csv ? $"\"{CsvText(value).Replace("\"", "\"\"")}\";{rows.GetInt64(1).ToString(CultureInfo.InvariantCulture)};{rows.GetInt64(2).ToString(CultureInfo.InvariantCulture)};{(rows.GetInt64(1) - rows.GetInt64(2)).ToString(CultureInfo.InvariantCulture)}" : value;
                    await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
                }
                await writer.FlushAsync(cancellationToken);
            }, cancellationToken);
        }
        finally { job.Gate.Release(); }
    }

    public Task CancelAsync(ComparisonScope scope, Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested(); var job = FindJob(scope, id); job.Cancellation.Cancel();
        lock (job.Sync)
            if (job.State == "Queued") { job.State = "Canceled"; job.Stage = "Отменено"; job.Expires = _time.GetUtcNow().AddHours(24); }
        return Task.CompletedTask;
    }

    public async Task ClearAsync(ComparisonScope scope, Guid id, CancellationToken cancellationToken)
    {
        CheckScope(scope);
        if (!_jobs.TryGetValue(id, out var job) || job.Scope != scope) return;
        job.Cancellation.Cancel();
        lock (job.Sync) job.Clearing = true;
        await job.Gate.WaitAsync(cancellationToken);
        try { _jobs.TryRemove(id, out _); DeleteDatabase(PathFor(id, ".db")); }
        finally { job.Gate.Release(); }
        await RemoveUnusedSourcesAsync(cancellationToken, [job.A, job.B]);
    }

    public async Task ProcessNextAsync(CancellationToken cancellationToken)
    {
        if (!await _processor.WaitAsync(0, cancellationToken)) return;
        try
        {
            var job = _jobs.Values.OrderBy(x => x.Created).FirstOrDefault(x => x.State == "Queued" && !x.Clearing);
            if (job is null) return;
            await job.Gate.WaitAsync(cancellationToken);
            try { await Task.Run(() => Run(job, cancellationToken), cancellationToken); }
            finally { job.Gate.Release(); }
        }
        finally { _processor.Release(); }
    }

    private void Run(Job job, CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.Cancellation.Token, stopping);
        var ct = linked.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            SetState(job, "Running", "Чтение списка А");
            using var db = Open(job.Id);
            using (var command = db.CreateCommand())
            {
                command.CommandText = "PRAGMA cache_size=-8192; PRAGMA temp_store=FILE; CREATE TABLE Entries(Key TEXT PRIMARY KEY COLLATE BINARY,A INTEGER NOT NULL,B INTEGER NOT NULL) WITHOUT ROWID";
                command.ExecuteNonQuery();
            }
            Import(job, db, true, ct);
            SetState(job, "Running", "Чтение списка Б"); Import(job, db, false, ct);
            SetState(job, "Running", "Подготовка результата");
            var counts = new Dictionary<ComparisonGroup, long>();
            foreach (var group in Enum.GetValues<ComparisonGroup>())
            {
                ct.ThrowIfCancellationRequested(); using var command = db.CreateCommand();
                command.CommandText = $"SELECT COUNT(*) FROM Entries WHERE {Condition(group)}";
                counts[group] = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            lock (job.Sync) { ct.ThrowIfCancellationRequested(); job.Counts = counts; job.State = "Completed"; job.Stage = "Завершено"; job.Expires = _time.GetUtcNow().AddHours(24); }
        }
        catch (OperationCanceledException) { SetState(job, "Canceled", "Отменено"); DeleteDatabase(PathFor(job.Id, ".db")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or FormatException or InvalidDataException or System.Xml.XmlException or DecoderFallbackException or ArgumentException or InvalidOperationException)
        {
            lock (job.Sync)
            {
                job.State = "Failed"; job.Stage = "Ошибка"; job.Expires = _time.GetUtcNow().AddHours(24);
                job.Error = ex is FormatException ? ex.Message : "Не удалось прочитать или сохранить сверку. Проверьте файлы, кодировку UTF-8 и свободное место на диске.";
            }
            DeleteDatabase(PathFor(job.Id, ".db"));
        }
        finally { lock (job.Sync) job.Expires ??= _time.GetUtcNow().AddHours(24); }
    }

    private void Import(Job job, SqliteConnection db, bool sideA, CancellationToken ct)
    {
        var source = FindSource(job.Scope, sideA ? job.A : job.B); var options = sideA ? job.OptionsA : job.OptionsB;
        var scratch = PathFor(Guid.NewGuid(), ".scratch");
        SqliteTransaction? transaction = null;
        try
        {
            transaction = db.BeginTransaction();
            using var command = db.CreateCommand(); command.Transaction = transaction;
            command.CommandText = sideA ? "INSERT INTO Entries VALUES($key,1,0) ON CONFLICT(Key) DO UPDATE SET A=A+1" : "INSERT INTO Entries VALUES($key,0,1) ON CONFLICT(Key) DO UPDATE SET B=B+1";
            var key = command.Parameters.Add("$key", SqliteType.Text); command.Prepare(); long imported = 0;
            foreach (var row in new ComparisonSourceReader().Read(source.Path, options, scratch, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (options.SkipHeader && row.Number == 1) continue;
                var value = row.Value; ValidateValue(value, row.Number);
                if (string.IsNullOrWhiteSpace(value)) { if (sideA) Interlocked.Increment(ref job.SkippedA); else Interlocked.Increment(ref job.SkippedB); continue; }
                if (++imported > MaxRows) throw new FormatException($"Список {(sideA ? "А" : "Б")} содержит более 1 000 000 записей.");
                if (job.Mode == ComparisonMode.BeforeGs && value.IndexOf('\u001d') is var gs && gs >= 0) value = value[..gs];
                key.Value = value; command.ExecuteNonQuery();
                if (sideA) Interlocked.Increment(ref job.RowsA); else Interlocked.Increment(ref job.RowsB);
                if (imported % 5000 == 0)
                {
                    transaction.Commit(); transaction.Dispose(); transaction = db.BeginTransaction(); command.Transaction = transaction;
                }
            }
            transaction.Commit();
        }
        catch (FormatException ex) { throw new FormatException($"Список {(sideA ? "А" : "Б")}: {ex.Message}"); }
        finally { transaction?.Dispose(); DeleteDatabase(scratch); }
    }

    public async Task MaintainAsync(CancellationToken cancellationToken)
    {
        foreach (var job in _jobs.Values)
            if (job.Expires is { } expires && expires <= _time.GetUtcNow())
                await ClearAsync(job.Scope, job.Id, cancellationToken);
        await RemoveUnusedSourcesAsync(cancellationToken);
    }
    private async Task RemoveUnusedSourcesAsync(CancellationToken ct, IReadOnlyCollection<Guid>? cleared = null)
    {
        foreach (var source in _sources.Values)
        {
            if (source.Created.AddHours(24) > _time.GetUtcNow() && cleared?.Contains(source.Info.Id) != true) continue;
            await source.Gate.WaitAsync(ct);
            try
            {
                if (_jobs.Values.Any(j => j.A == source.Info.Id || j.B == source.Info.Id)) continue;
                File.Delete(source.Path);
                _sources.TryRemove(source.Info.Id, out _);
            }
            finally { source.Gate.Release(); }
        }
    }
    private Source FindSource(ComparisonScope scope, Guid id)
    {
        CheckScope(scope);
        if (!_sources.TryGetValue(id, out var source) || source.Scope != scope || source.Created.AddHours(24) <= _time.GetUtcNow() && !_jobs.Values.Any(j => j.A == id || j.B == id))
            throw new InvalidOperationException("Источник недоступен или срок его хранения истёк.");
        return source;
    }
    private bool TryJob(ComparisonScope scope, Guid id, out Job job)
    {
        if (_jobs.TryGetValue(id, out var found) && found.Scope == scope && !found.Clearing && !(found.Expires is { } expires && expires <= _time.GetUtcNow()))
        { job = found; return true; }
        job = null!; return false;
    }
    private Job FindJob(ComparisonScope scope, Guid id)
    {
        CheckScope(scope);
        return TryJob(scope, id, out var job) ? job : throw new InvalidOperationException("Сверка недоступна или срок её хранения истёк.");
    }
    private static void EnsureCompleted(Job job)
    {
        lock (job.Sync) if (job.State != "Completed" || job.Clearing) throw new InvalidOperationException("Результат доступен после завершения сверки.");
    }
    private static string Condition(ComparisonGroup group) => group switch
    {
        ComparisonGroup.OnlyA => "A>0 AND B=0", ComparisonGroup.OnlyB => "B>0 AND A=0",
        ComparisonGroup.Common => "A>0 AND B>0", ComparisonGroup.DifferentCount => "A>0 AND B>0 AND A<>B",
        _ => throw new ArgumentException("Неизвестная группа результата.")
    };
    // This prefix is only a CSV presentation escape. Stored keys and raw TXT are unchanged.
    private static string CsvText(string value)
    {
        var first = 0;
        while (first < value.Length && (char.IsWhiteSpace(value[first]) || char.IsControl(value[first]))) first++;
        return first < value.Length && value[first] is '=' or '+' or '-' or '@' ? "'" + value : value;
    }
    private static void SetState(Job job, string state, string stage) { lock (job.Sync) { job.State = state; job.Stage = stage; } }
    private static void CheckScope(ComparisonScope scope)
    {
        if (scope.ProfileId == Guid.Empty || !Enum.IsDefined(scope.Mode) || string.IsNullOrWhiteSpace(scope.TabId) || scope.TabId.Length > 128) throw new InvalidOperationException("Неверный контекст сверки.");
    }
    private static void ValidateValue(string value, long row)
    {
        if (value.Length > 4096 || value.IndexOfAny(['\r', '\n', '\0']) >= 0) throw new FormatException($"Строка {row}: значение должно занимать одну строку и содержать не более 4096 символов.");
        for (var i = 0; i < value.Length; i++)
            if (char.IsSurrogate(value[i]) && (!char.IsHighSurrogate(value[i]) || ++i >= value.Length || !char.IsLowSurrogate(value[i])))
                throw new FormatException($"Строка {row}: неверная последовательность Unicode.");
    }
    private static string ColumnLabel(int n) { var s = ""; while (n > 0) { n--; s = (char)('A' + n % 26) + s; n /= 26; } return s; }
    private string PathFor(Guid id, string suffix) => Path.Combine(_directory, id.ToString("N") + suffix);
    private SqliteConnection Open(Guid id)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = PathFor(id, ".db"), Pooling = false }.ToString());
        connection.Open(); return connection;
    }
    private static void DeleteDatabase(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            try { File.Delete(path + suffix); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    private static void DeleteGeneratedDirectory(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
            if (Guid.TryParseExact(Path.GetFileName(file).Split('.')[0], "N", out _) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                DeleteDatabase(file);
        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        foreach (var job in _jobs.Values) job.Cancellation.Cancel();
        // The host stops and awaits its worker before disposing this singleton.
        DeleteGeneratedDirectory(_directory);
    }
}
