using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace SquirrelBox.EntityFrameworkCore.Tests;

/// <summary>Verifies reported ownership survives EF row serialization and fresh contexts.</summary>
public sealed class ReportedFailurePersistenceTests
{
    [Fact]
    public async Task Reported_failure_is_not_reopened_after_a_fresh_context_reads_the_stored_row()
    {
        var services = new ServiceCollection();
        // Share one explicit database name across the short-lived store contexts.
        var databaseName = "reported-" + Guid.NewGuid();
        services.AddDbContext<TestDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddSquirrelBox().UseEntityFrameworkInbox<TestDbContext>();
        using var provider = services.BuildServiceProvider();
        System.Ulid entryId;
        using (var first = provider.CreateScope())
        {
            var inbox = first.ServiceProvider.GetRequiredService<IInboxService>();
            entryId = (await inbox.OpenOrContinueAsync(InboxOpenRequest.For("test", "business", "key", new { Id = 7 }))).Entry.Id;
            var reported = new Exception("Reported", new InvalidOperationException("Business failed."));
            reported.Data[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";
            await inbox.FailCurrentAsync(InboxFailure.FromException(reported));
        }

        using var second = provider.CreateScope();
        var duplicate = await second.ServiceProvider.GetRequiredService<IInboxService>()
            .OpenOrContinueAsync(InboxOpenRequest.For("test", "business", "key", new { Id = 7 }));

        Assert.Equal(InboxOpenState.DuplicateFailed, duplicate.State);
        Assert.Equal(entryId, duplicate.Entry.Id);
        Assert.Equal(InboxStatus.Failed, duplicate.Entry.Status);
        Assert.True(duplicate.Entry.FailureDetails.IsReported);
        Assert.Equal("Business failed.", duplicate.Entry.FailureDetails.ErrorMessage);
        Assert.Equal(InboxPolicyAction.Replay,
            second.ServiceProvider.GetRequiredService<IInboxPolicyResolver>().Resolve(duplicate).Action);
    }

    [Fact]
    public async Task Failed_row_without_reported_details_reopens_for_retry()
    {
        var services = new ServiceCollection();
        services.AddDbContext<TestDbContext>(options => options.UseInMemoryDatabase("unreported-" + Guid.NewGuid()));
        services.AddSquirrelBox().UseEntityFrameworkInbox<TestDbContext>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IInboxStore>();
        var now = DateTimeOffset.UtcNow;
        var entry = new InboxEntry
        {
            Id = System.Ulid.NewUlid(), Source = "test", Operation = "business", IdempotencyKey = "key",
            Status = InboxStatus.Started, CreatedOnUtc = now.AddMinutes(-2), UpdatedOnUtc = now.AddMinutes(-2),
            ExpiresOnUtc = now.AddHours(1), CompletedLock = InboxCompletedLockMode.Forever
        };
        await store.TryOpenAsync(entry);
        await store.MarkFailedAsync(entry.Id, null, now.AddMinutes(-1));

        var duplicate = await store.TryOpenAsync(new InboxEntry
        {
            Id = System.Ulid.NewUlid(), Source = "test", Operation = "business", IdempotencyKey = "key",
            Status = InboxStatus.Started, CreatedOnUtc = now, UpdatedOnUtc = now
        });

        Assert.Equal(InboxOpenState.Opened, duplicate.State);
        Assert.Equal(InboxStatus.Started, duplicate.Entry.Status);
    }

    private sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options);
}
