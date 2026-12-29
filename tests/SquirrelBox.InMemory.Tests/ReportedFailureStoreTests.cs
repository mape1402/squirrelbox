using SquirrelBox.InMemory;

namespace SquirrelBox.InMemory.Tests;

/// <summary>Verifies storage retains reported failures for the configured idempotency window.</summary>
public sealed class ReportedFailureStoreTests
{
    [Theory]
    [InlineData(false, false, InboxOpenState.DuplicateFailed)]
    [InlineData(true, false, InboxOpenState.Opened)]
    [InlineData(true, true, InboxOpenState.DuplicateFailed)]
    public async Task Reported_failure_obeys_terminal_window_and_forever_lock(bool expired, bool forever, InboxOpenState expected)
    {
        var store = new InMemoryInboxStore();
        var now = DateTimeOffset.UtcNow;
        var first = Entry(now.AddMinutes(-2));
        first.ExpiresOnUtc = expired ? now.AddMinutes(-1) : now.AddHours(1);
        first.CompletedLock = forever ? InboxCompletedLockMode.Forever : InboxCompletedLockMode.UntilExpiration;
        await store.TryOpenAsync(first);
        var failure = new InboxFailure();
        failure.Metadata[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";
        await store.MarkFailedAsync(first.Id, failure, now.AddMinutes(-1));

        var duplicate = await store.TryOpenAsync(Entry(now));

        Assert.Equal(expected, duplicate.State);
        if (expected == InboxOpenState.DuplicateFailed)
        {
            Assert.Equal(InboxStatus.Failed, duplicate.Entry.Status);
            Assert.True(duplicate.Entry.FailureDetails.IsReported);
        }
    }

    [Fact]
    public async Task Reported_failure_does_not_hide_payload_conflict()
    {
        var store = new InMemoryInboxStore();
        var first = Entry(DateTimeOffset.UtcNow);
        await store.TryOpenAsync(first);
        var failure = new InboxFailure();
        failure.Metadata[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";
        await store.MarkFailedAsync(first.Id, failure, DateTimeOffset.UtcNow);
        var changed = Entry(DateTimeOffset.UtcNow);
        changed.PayloadHash = "different";

        Assert.Equal(InboxOpenState.PayloadConflict, (await store.TryOpenAsync(changed)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_entry_without_reported_details_reopens_for_retry(bool expired)
    {
        var store = new InMemoryInboxStore();
        var now = DateTimeOffset.UtcNow;
        var first = Entry(now.AddMinutes(-2));
        first.ExpiresOnUtc = expired ? now.AddMinutes(-1) : now.AddHours(1);
        first.CompletedLock = InboxCompletedLockMode.Forever;
        await store.TryOpenAsync(first);
        await store.MarkFailedAsync(first.Id, null, now.AddMinutes(-1));

        var duplicate = await store.TryOpenAsync(Entry(now));

        Assert.Equal(InboxOpenState.Opened, duplicate.State);
        Assert.Equal(InboxStatus.Started, duplicate.Entry.Status);
    }

    private static InboxEntry Entry(DateTimeOffset now) => new()
    {
        Id = System.Ulid.NewUlid(), Source = "test", Operation = "business", IdempotencyKey = "key",
        Status = InboxStatus.Started, CreatedOnUtc = now, UpdatedOnUtc = now, PayloadHash = "original"
    };
}
