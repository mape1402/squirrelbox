using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace SquirrelBox.EntityFrameworkCore;

/// <summary>
/// Entity Framework Core implementation of <see cref="IInboxStore"/>.
/// </summary>
/// <typeparam name="TDbContext">The DbContext type used to persist inbox entries.</typeparam>
public sealed class EntityFrameworkInboxStore<TDbContext> : IInboxStore, IInboxDiagnosticsStore
    where TDbContext : DbContext
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ISquirrelBoxDbContextFactory<TDbContext> _dbContextFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="EntityFrameworkInboxStore{TDbContext}"/> class.
    /// </summary>
    /// <param name="dbContextFactory">The DbContext factory used to create short-lived SquirrelBox contexts.</param>
    internal EntityFrameworkInboxStore(ISquirrelBoxDbContextFactory<TDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EntityFrameworkInboxStore{TDbContext}"/> class.
    /// </summary>
    /// <param name="dbContextFactory">The DbContext factory used to create short-lived inbox contexts.</param>
    public EntityFrameworkInboxStore(IDbContextFactory<TDbContext> dbContextFactory)
        : this(new SquirrelBoxDbContextFactoryAdapter<TDbContext>(dbContextFactory))
    {
    }

    /// <inheritdoc />
    public async ValueTask<InboxOpenResult> TryOpenAsync(InboxEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        using var dbContext = _dbContextFactory.CreateDbContext();
        var existing = await FindByBusinessKeyAsync(dbContext, entry, cancellationToken);
        if (existing is not null)
            return await ResolveExistingAsync(dbContext, existing, entry, cancellationToken);

        var record = ToRecord(entry);
        SquirrelBoxInboxAttemptRecord attemptRecord = null;
        dbContext.Set<SquirrelBoxInboxEntryRecord>().Add(record);
        if (entry.CurrentAttempt is not null)
        {
            entry.CurrentAttempt.State = InboxOpenState.Opened;
            entry.CurrentAttempt.InboxEntryId = entry.Id;
            attemptRecord = ToAttemptRecord(entry.CurrentAttempt);
            dbContext.Set<SquirrelBoxInboxAttemptRecord>().Add(attemptRecord);
        }

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return new InboxOpenResult(InboxOpenState.Opened, entry: entry);
        }
        catch (DbUpdateException)
        {
            using var duplicateContext = _dbContextFactory.CreateDbContext();
            existing = await FindByBusinessKeyAsync(
                duplicateContext,
                entry,
                cancellationToken);

            if (existing is null)
                throw;

            return await ResolveExistingAsync(duplicateContext, existing, entry, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async ValueTask<InboxPayloadVerificationResult> AttachPayloadHashAsync(
        Ulid entryId,
        string payloadHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadHash);

        using var dbContext = _dbContextFactory.CreateDbContext();
        var record = await FindByIdAsync(dbContext, entryId, cancellationToken);

        if (string.IsNullOrWhiteSpace(record.PayloadHash))
        {
            record.PayloadHash = payloadHash;
            await dbContext.SaveChangesAsync(cancellationToken);
            return new InboxPayloadVerificationResult(InboxPayloadVerificationState.Attached, ToEntry(record));
        }

        var entry = ToEntry(record);
        return string.Equals(record.PayloadHash, payloadHash, StringComparison.Ordinal)
            ? new InboxPayloadVerificationResult(InboxPayloadVerificationState.Verified, entry)
            : new InboxPayloadVerificationResult(InboxPayloadVerificationState.PayloadConflict, entry);
    }

    /// <inheritdoc />
    public async ValueTask MarkCompletedAsync(
        Ulid entryId,
        InboxCompletion completion,
        DateTimeOffset completedOnUtc,
        CancellationToken cancellationToken = default)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        var record = await FindByIdAsync(dbContext, entryId, cancellationToken);
        record.Status = InboxStatus.Completed.ToString();
        record.CompletionJson = Serialize(completion ?? InboxCompletion.Empty);
        record.CompletedOnUtc = completedOnUtc;
        record.UpdatedOnUtc = completedOnUtc;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask MarkFailedAsync(
        Ulid entryId,
        InboxFailure failure,
        DateTimeOffset failedOnUtc,
        CancellationToken cancellationToken = default)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        var record = await FindByIdAsync(dbContext, entryId, cancellationToken);

        record.Status = InboxStatus.Failed.ToString();
        record.Failure = failure?.Details;
        record.FailureDetailsJson = Serialize(failure);
        record.UpdatedOnUtc = failedOnUtc;

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask MarkRetryingAsync(
        Ulid entryId,
        InboxFailure failure,
        DateTimeOffset retryingOnUtc,
        CancellationToken cancellationToken = default)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        var record = await FindByIdAsync(dbContext, entryId, cancellationToken);

        record.Status = InboxStatus.Retrying.ToString();
        record.Failure = failure?.Details;
        record.FailureDetailsJson = Serialize(failure);
        record.UpdatedOnUtc = retryingOnUtc;

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<InboxEntry> GetAsync(Ulid entryId, CancellationToken cancellationToken = default)
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        return ToEntry(await FindByIdAsync(dbContext, entryId, cancellationToken));
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<InboxEntry>> QueryAsync(
        InboxQuery query,
        CancellationToken cancellationToken = default)
    {
        query ??= new InboxQuery();

        using var dbContext = _dbContextFactory.CreateDbContext();
        var records = dbContext.Set<SquirrelBoxInboxEntryRecord>().AsNoTracking().AsQueryable();

        if (query.Status is { } status)
        {
            var statusName = status.ToString();
            records = records.Where(record => record.Status == statusName);
        }

        if (!string.IsNullOrWhiteSpace(query.Source))
            records = records.Where(record => record.Source == query.Source);

        if (!string.IsNullOrWhiteSpace(query.Operation))
            records = records.Where(record => record.Operation == query.Operation);

        if (!string.IsNullOrWhiteSpace(query.IdempotencyKey))
            records = records.Where(record => record.IdempotencyKey == query.IdempotencyKey);

        if (!string.IsNullOrWhiteSpace(query.CorrelationId))
            records = records.Where(record => record.CorrelationId == query.CorrelationId);

        var result = await records
            .OrderByDescending(record => record.CreatedOnUtc)
            .Take(Math.Max(1, query.Limit))
            .ToArrayAsync(cancellationToken);

        return result.Select(ToEntry).ToArray();
    }

    private static async Task<SquirrelBoxInboxEntryRecord> FindByBusinessKeyAsync(
        TDbContext dbContext,
        InboxEntry entry,
        CancellationToken cancellationToken)
        => await dbContext.Set<SquirrelBoxInboxEntryRecord>()
            .SingleOrDefaultAsync(
                record => record.Source == entry.Source &&
                          record.Operation == entry.Operation &&
                          record.IdempotencyKey == entry.IdempotencyKey,
                cancellationToken);

    private static InboxOpenResult RecoverCommittedOpen(
        SquirrelBoxInboxEntryRecord existing,
        InboxEntry incoming)
    {
        var entry = ToEntry(existing);
        if (incoming.CurrentAttempt is not null)
        {
            entry.CurrentAttempt = CloneAttempt(
                incoming.CurrentAttempt,
                existing.Id,
                InboxOpenState.Opened);
        }

        return new InboxOpenResult(InboxOpenState.Opened, entry: entry);
    }

    private static Task<InboxOpenResult> ResolveExistingAsync(
        TDbContext dbContext,
        SquirrelBoxInboxEntryRecord existing,
        InboxEntry incoming,
        CancellationToken cancellationToken)
        => existing.Id == incoming.Id
            ? Task.FromResult(RecoverCommittedOpen(existing, incoming))
            : ResolveDuplicateAsync(dbContext, existing, incoming, cancellationToken);

    private static async Task<SquirrelBoxInboxEntryRecord> FindByIdAsync(
        TDbContext dbContext,
        Ulid entryId,
        CancellationToken cancellationToken)
        => await dbContext.Set<SquirrelBoxInboxEntryRecord>()
            .SingleOrDefaultAsync(record => record.Id == entryId, cancellationToken)
            ?? throw new InboxEntryNotFoundException(entryId);

    private static async Task<InboxOpenResult> ResolveDuplicateAsync(
        TDbContext dbContext,
        SquirrelBoxInboxEntryRecord existing,
        InboxEntry incoming,
        CancellationToken cancellationToken)
    {
        var entry = ToEntry(existing);
        InboxOpenState state;

        var isExpired = IsExpired(entry, incoming.CreatedOnUtc);
        var isActiveTimedOut = IsActiveTimedOut(entry, incoming.CreatedOnUtc);
        var completedForever = IsCompletedForever(entry);

        if ((!isExpired || completedForever) &&
            !isActiveTimedOut &&
            !string.IsNullOrWhiteSpace(entry.PayloadHash) &&
            !string.IsNullOrWhiteSpace(incoming.PayloadHash) &&
            !string.Equals(entry.PayloadHash, incoming.PayloadHash, StringComparison.Ordinal))
        {
            state = InboxOpenState.PayloadConflict;
        }
        else if (ShouldReopen(entry, isExpired, isActiveTimedOut))
        {
            state = InboxOpenState.Opened;
            Reopen(existing, incoming, preserveCorrelation: entry.Status is InboxStatus.Failed && !isExpired);
            entry = ToEntry(existing);
        }
        else
        {
            state = MapDuplicateState(entry);
        }

        if (incoming.CurrentAttempt is not null)
        {
            var attempt = CloneAttempt(incoming.CurrentAttempt, entry.Id, state);
            existing.LastAttemptId = attempt.AttemptId;
            existing.LastTraceId = attempt.TraceId;
            existing.UpdatedOnUtc = incoming.CreatedOnUtc;
            dbContext.Set<SquirrelBoxInboxAttemptRecord>().Add(ToAttemptRecord(attempt));
            await dbContext.SaveChangesAsync(cancellationToken);

            entry.LastAttemptId = attempt.AttemptId;
            entry.LastTraceId = attempt.TraceId;
            entry.CurrentAttempt = attempt;
        }

        return new InboxOpenResult(state, entry: entry);
    }

    private static InboxOpenState MapDuplicateState(InboxEntry entry)
        => entry.Status switch
        {
            InboxStatus.Completed => InboxOpenState.DuplicateCompleted,
            InboxStatus.Failed => InboxOpenState.DuplicateFailed,
            InboxStatus.Expired => InboxOpenState.Expired,
            _ => InboxOpenState.DuplicateInProgress
        };

    private static bool IsExpired(InboxEntry entry, DateTimeOffset now)
        => !IsActive(entry) &&
           entry.ExpiresOnUtc is { } expiresOnUtc &&
           expiresOnUtc <= now;

    private static bool IsActive(InboxEntry entry)
        => entry.Status is InboxStatus.Started or InboxStatus.Retrying;

    private static bool IsActiveTimedOut(InboxEntry entry, DateTimeOffset now)
    {
        if (!IsActive(entry) ||
            entry.Deferred?.InProgressTimeout is not { } timeout ||
            timeout <= TimeSpan.Zero)
        {
            return false;
        }

        return entry.UpdatedOnUtc.Add(timeout) <= now;
    }

    private static bool IsCompletedForever(InboxEntry entry)
        => (entry.Status is InboxStatus.Completed ||
            (entry.Status is InboxStatus.Failed && entry.FailureDetails?.IsReported == true)) &&
           entry.CompletedLock is InboxCompletedLockMode.Forever;

    private static bool ShouldReopen(InboxEntry entry, bool isExpired, bool isActiveTimedOut)
        => (entry.Status is InboxStatus.Failed && entry.FailureDetails?.IsReported != true) ||
           isActiveTimedOut ||
           (isExpired && !IsCompletedForever(entry));

    private static void Reopen(
        SquirrelBoxInboxEntryRecord existing,
        InboxEntry incoming,
        bool preserveCorrelation)
    {
        var correlationId = preserveCorrelation ? existing.CorrelationId : incoming.CorrelationId;
        var correlationIdName = preserveCorrelation ? existing.CorrelationIdName : incoming.CorrelationIdName;
        var correlationIdSource = preserveCorrelation ? existing.CorrelationIdSource : incoming.CorrelationIdSource.ToString();

        existing.IdempotencyKeyName = incoming.IdempotencyKeyName;
        existing.IdempotencyKeySource = incoming.IdempotencyKeySource.ToString();
        existing.PayloadHash = incoming.PayloadHash;
        existing.PayloadType = incoming.PayloadType;
        existing.CorrelationId = correlationId;
        existing.CorrelationIdName = correlationIdName;
        existing.CorrelationIdSource = correlationIdSource;
        existing.OriginalAttemptId = incoming.CurrentAttempt?.AttemptId;
        existing.OriginalTraceId = incoming.CurrentAttempt?.TraceId;
        existing.Status = InboxStatus.Started.ToString();
        existing.ExecutionMode = incoming.ExecutionMode.ToString();
        existing.PolicyName = incoming.PolicyName;
        existing.CompletedLock = ResolveCompletedLock(incoming.CompletedLock).ToString();
        ApplyDeferred(existing, incoming.Deferred);
        existing.CreatedOnUtc = incoming.CreatedOnUtc;
        existing.UpdatedOnUtc = incoming.UpdatedOnUtc;
        existing.CompletedOnUtc = null;
        existing.ExpiresOnUtc = incoming.ExpiresOnUtc;
        existing.Failure = null;
        existing.CompletionJson = null;
        existing.FailureDetailsJson = null;
        existing.MetadataJson = Serialize(incoming.Metadata);
    }

    private static SquirrelBoxInboxEntryRecord ToRecord(InboxEntry entry)
        => new()
        {
            Id = entry.Id,
            Source = entry.Source,
            Operation = entry.Operation,
            IdempotencyKey = entry.IdempotencyKey,
            IdempotencyKeyName = entry.IdempotencyKeyName,
            IdempotencyKeySource = entry.IdempotencyKeySource.ToString(),
            PayloadHash = entry.PayloadHash,
            PayloadType = entry.PayloadType,
            CorrelationId = entry.CorrelationId,
            CorrelationIdName = entry.CorrelationIdName,
            CorrelationIdSource = entry.CorrelationIdSource.ToString(),
            OriginalAttemptId = entry.OriginalAttemptId,
            OriginalTraceId = entry.OriginalTraceId,
            LastAttemptId = entry.LastAttemptId,
            LastTraceId = entry.LastTraceId,
            Status = entry.Status.ToString(),
            ExecutionMode = entry.ExecutionMode.ToString(),
            PolicyName = entry.PolicyName,
            CompletedLock = ResolveCompletedLock(entry.CompletedLock).ToString(),
            DeferredPolicyName = entry.Deferred?.PolicyName,
            DeferredLane = entry.Deferred?.Lane,
            DeferredMaxAttempts = entry.Deferred?.MaxAttempts,
            DeferredDelayMilliseconds = ToMilliseconds(entry.Deferred?.Delay),
            DeferredMaxDelayMilliseconds = ToMilliseconds(entry.Deferred?.MaxDelay),
            DeferredBackoff = entry.Deferred?.Backoff?.ToString(),
            DeferredJitterRatio = entry.Deferred?.JitterRatio,
            DeferredInProgressTimeoutMilliseconds = ToMilliseconds(entry.Deferred?.InProgressTimeout),
            CreatedOnUtc = entry.CreatedOnUtc,
            UpdatedOnUtc = entry.UpdatedOnUtc,
            CompletedOnUtc = entry.CompletedOnUtc,
            ExpiresOnUtc = entry.ExpiresOnUtc,
            Failure = entry.Failure,
            CompletionJson = Serialize(entry.Completion),
            FailureDetailsJson = Serialize(entry.FailureDetails),
            MetadataJson = Serialize(entry.Metadata)
        };

    private static InboxEntry ToEntry(SquirrelBoxInboxEntryRecord record)
        => new()
        {
            Id = record.Id,
            Source = record.Source,
            Operation = record.Operation,
            IdempotencyKey = record.IdempotencyKey,
            IdempotencyKeyName = record.IdempotencyKeyName,
            IdempotencyKeySource = Enum.Parse<InboxIdempotencyKeySource>(record.IdempotencyKeySource),
            PayloadHash = record.PayloadHash,
            PayloadType = record.PayloadType,
            CorrelationId = record.CorrelationId,
            CorrelationIdName = record.CorrelationIdName,
            CorrelationIdSource = ParseMetadataSource(record.CorrelationIdSource),
            OriginalAttemptId = record.OriginalAttemptId,
            OriginalTraceId = record.OriginalTraceId,
            LastAttemptId = record.LastAttemptId,
            LastTraceId = record.LastTraceId,
            Status = Enum.Parse<InboxStatus>(record.Status),
            ExecutionMode = Enum.Parse<InboxExecutionMode>(record.ExecutionMode),
            PolicyName = record.PolicyName,
            CompletedLock = ParseCompletedLock(record.CompletedLock),
            Deferred = new InboxDeferredExecutionOptions
            {
                PolicyName = record.DeferredPolicyName,
                Lane = record.DeferredLane,
                MaxAttempts = record.DeferredMaxAttempts,
                Delay = FromMilliseconds(record.DeferredDelayMilliseconds),
                MaxDelay = FromMilliseconds(record.DeferredMaxDelayMilliseconds),
                Backoff = ParseDeferredBackoff(record.DeferredBackoff),
                JitterRatio = record.DeferredJitterRatio,
                InProgressTimeout = FromMilliseconds(record.DeferredInProgressTimeoutMilliseconds)
            },
            CreatedOnUtc = record.CreatedOnUtc,
            UpdatedOnUtc = record.UpdatedOnUtc,
            CompletedOnUtc = record.CompletedOnUtc,
            ExpiresOnUtc = record.ExpiresOnUtc,
            Failure = record.Failure,
            Completion = Deserialize<InboxCompletion>(record.CompletionJson),
            FailureDetails = Deserialize<InboxFailure>(record.FailureDetailsJson),
            Metadata = Deserialize<Dictionary<string, string>>(record.MetadataJson) ?? new(StringComparer.OrdinalIgnoreCase)
        };

    private static SquirrelBoxInboxAttemptRecord ToAttemptRecord(InboxAttempt attempt)
        => new()
        {
            Id = attempt.Id,
            InboxEntryId = attempt.InboxEntryId,
            AttemptId = attempt.AttemptId,
            AttemptIdName = attempt.AttemptIdName,
            AttemptIdSource = attempt.AttemptIdSource.ToString(),
            TraceId = attempt.TraceId,
            TraceIdName = attempt.TraceIdName,
            TraceIdSource = attempt.TraceIdSource.ToString(),
            State = attempt.State.ToString(),
            CreatedOnUtc = attempt.CreatedOnUtc,
            MetadataJson = Serialize(attempt.Metadata)
        };

    private static InboxAttempt CloneAttempt(InboxAttempt attempt, Ulid entryId, InboxOpenState state)
        => new()
        {
            Id = attempt.Id == default ? Ulid.NewUlid() : attempt.Id,
            InboxEntryId = entryId,
            AttemptId = attempt.AttemptId,
            AttemptIdName = attempt.AttemptIdName,
            AttemptIdSource = attempt.AttemptIdSource,
            TraceId = attempt.TraceId,
            TraceIdName = attempt.TraceIdName,
            TraceIdSource = attempt.TraceIdSource,
            State = state,
            CreatedOnUtc = attempt.CreatedOnUtc,
            Metadata = new Dictionary<string, string>(attempt.Metadata, StringComparer.OrdinalIgnoreCase)
        };

    private static SquirrelBoxMetadataValueSource ParseMetadataSource(string value)
        => string.IsNullOrWhiteSpace(value)
            ? SquirrelBoxMetadataValueSource.Missing
            : Enum.Parse<SquirrelBoxMetadataValueSource>(value);

    private static InboxCompletedLockMode ResolveCompletedLock(InboxCompletedLockMode value)
        => value is InboxCompletedLockMode.Default
            ? InboxCompletedLockMode.UntilExpiration
            : value;

    private static InboxCompletedLockMode ParseCompletedLock(string value)
        => string.IsNullOrWhiteSpace(value)
            ? InboxCompletedLockMode.UntilExpiration
            : ResolveCompletedLock(Enum.Parse<InboxCompletedLockMode>(value));

    private static void ApplyDeferred(
        SquirrelBoxInboxEntryRecord record,
        InboxDeferredExecutionOptions deferred)
    {
        record.DeferredPolicyName = deferred?.PolicyName;
        record.DeferredLane = deferred?.Lane;
        record.DeferredMaxAttempts = deferred?.MaxAttempts;
        record.DeferredDelayMilliseconds = ToMilliseconds(deferred?.Delay);
        record.DeferredMaxDelayMilliseconds = ToMilliseconds(deferred?.MaxDelay);
        record.DeferredBackoff = deferred?.Backoff?.ToString();
        record.DeferredJitterRatio = deferred?.JitterRatio;
        record.DeferredInProgressTimeoutMilliseconds = ToMilliseconds(deferred?.InProgressTimeout);
    }

    private static long? ToMilliseconds(TimeSpan? value)
        => value is null ? null : Convert.ToInt64(value.Value.TotalMilliseconds);

    private static TimeSpan? FromMilliseconds(long? value)
        => value is null ? null : TimeSpan.FromMilliseconds(value.Value);

    private static InboxRetryBackoff? ParseDeferredBackoff(string value)
        => string.IsNullOrWhiteSpace(value)
            ? null
            : Enum.Parse<InboxRetryBackoff>(value);

    private static string Serialize<T>(T value)
        => value is null ? null : JsonSerializer.Serialize(value, JsonOptions);

    private static T Deserialize<T>(string json)
        => string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, JsonOptions);
}
