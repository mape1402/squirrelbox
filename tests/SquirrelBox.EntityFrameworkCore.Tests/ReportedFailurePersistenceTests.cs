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
    public async Task Fresh_context_reopens_failed_row_without_failure_details()
    {
        var services = new ServiceCollection();
        var databaseName = "legacy-failure-" + Guid.NewGuid();
        services.AddDbContext<TestDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddSquirrelBox().UseEntityFrameworkInbox<TestDbContext>();
        using var provider = services.BuildServiceProvider();
        var now = DateTimeOffset.UtcNow;
        var entry = new InboxEntry
        {
            Id = System.Ulid.NewUlid(), Source = "test", Operation = "business", IdempotencyKey = "legacy",
            Status = InboxStatus.Started, CreatedOnUtc = now, UpdatedOnUtc = now,
            CompletedLock = InboxCompletedLockMode.Forever, ExpiresOnUtc = now.AddHours(1)
        };
        using (var first = provider.CreateScope())
        {
            var store = first.ServiceProvider.GetRequiredService<IInboxStore>();
            await store.TryOpenAsync(entry);
            await store.MarkFailedAsync(entry.Id, null, now);
        }

        using var second = provider.CreateScope();
        var reopened = await second.ServiceProvider.GetRequiredService<IInboxStore>().TryOpenAsync(new InboxEntry
        {
            Id = System.Ulid.NewUlid(), Source = entry.Source, Operation = entry.Operation,
            IdempotencyKey = entry.IdempotencyKey, Status = InboxStatus.Started,
            CreatedOnUtc = now.AddMinutes(1), UpdatedOnUtc = now.AddMinutes(1)
        });

        Assert.Equal(InboxOpenState.Opened, reopened.State);
        Assert.Equal(entry.Id, reopened.Entry.Id);
        Assert.Equal(InboxStatus.Started, reopened.Entry.Status);
    }

    private sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options);
}
