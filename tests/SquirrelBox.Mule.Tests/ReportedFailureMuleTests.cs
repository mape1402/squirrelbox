using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Mule;
using NSubstitute;

namespace SquirrelBox.Mule.Tests;

/// <summary>Verifies Mule does not acquire retries already transferred to an external owner.</summary>
public sealed class ReportedFailureMuleTests
{
    [Fact]
    public async Task Reported_failure_ends_mule_delivery_and_persists_failed_business_state()
    {
        var inbox = Substitute.For<IInboxService>();
        var entry = new InboxContext(new InboxEntry { Id = System.Ulid.NewUlid() }, "mule", true);
        inbox.ContinueAsync(entry.Entry.Id, "mule", true, Arg.Any<CancellationToken>()).Returns(entry);
        inbox.Current.Returns(entry);
        var reported = new Exception("Reported", new InvalidOperationException("Business failed."));
        reported.Data[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";
        var action = new TestAction(inbox, reported);

        await action.ExecuteAsync(Context(entry.Entry.Id), CancellationToken.None);

        await inbox.Received(1).FailCurrentAsync(Arg.Is<InboxFailure>(failure =>
            failure.IsReported && failure.ErrorMessage == "Business failed."), Arg.Any<CancellationToken>());
        await inbox.DidNotReceive().RetryCurrentAsync(Arg.Any<InboxFailure>(), Arg.Any<CancellationToken>());
        await inbox.DidNotReceive().CompleteCurrentAsync(Arg.Any<InboxCompletion>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Repeated_mule_delivery_does_not_execute_previously_reported_failure()
    {
        var inbox = Substitute.For<IInboxService>();
        var failure = new InboxFailure();
        failure.Metadata[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";
        var entry = new InboxContext(new InboxEntry
        {
            Id = System.Ulid.NewUlid(), Status = InboxStatus.Failed, FailureDetails = failure
        }, "mule", true);
        inbox.ContinueAsync(entry.Entry.Id, "mule", true, Arg.Any<CancellationToken>()).Returns(entry);
        inbox.Current.Returns(entry);
        var action = new TestAction(inbox, new Exception("Must not run."));

        await action.ExecuteAsync(Context(entry.Entry.Id), CancellationToken.None);

        Assert.Equal(0, action.Calls);
        inbox.Received(1).ReleaseCurrent();
    }

    [Fact]
    public async Task Unreported_failure_retains_nonterminal_mule_retry()
    {
        var inbox = Substitute.For<IInboxService>();
        var entry = new InboxContext(new InboxEntry { Id = System.Ulid.NewUlid() }, "mule", true);
        inbox.ContinueAsync(entry.Entry.Id, "mule", true, Arg.Any<CancellationToken>()).Returns(entry);
        inbox.Current.Returns(entry);
        var error = new IOException("Publication failed.");

        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => new TestAction(inbox, error)
            .ExecuteAsync(Context(entry.Entry.Id), CancellationToken.None).AsTask()));

        await inbox.Received(1).RetryCurrentAsync(Arg.Is<InboxFailure>(failure => !failure.IsReported), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Failed_entry_without_reported_details_runs_the_mule_action()
    {
        var inbox = Substitute.For<IInboxService>();
        var entry = new InboxContext(new InboxEntry
        {
            Id = System.Ulid.NewUlid(), Status = InboxStatus.Failed
        }, "mule", true);
        inbox.ContinueAsync(entry.Entry.Id, "mule", true, Arg.Any<CancellationToken>()).Returns(entry);
        inbox.Current.Returns(entry);
        var action = new TestAction(inbox, new IOException("Retry work."));

        await Assert.ThrowsAsync<IOException>(() => action.ExecuteAsync(Context(entry.Entry.Id), CancellationToken.None).AsTask());

        Assert.Equal(1, action.Calls);
        await inbox.Received(1).RetryCurrentAsync(Arg.Any<InboxFailure>(), Arg.Any<CancellationToken>());
    }

    private static MuleActionContext<string> Context(System.Ulid id) => new(
        new DurableAction
        {
            Metadata = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [SquirrelBoxMuleMetadata.InboxEntryId] = id.ToString(),
                [SquirrelBoxMuleMetadata.DeferredMaxAttempts] = "3"
            })
        }, new ServiceCollection().BuildServiceProvider(), "payload");

    private sealed class TestAction(IInboxService inbox, Exception error) : SquirrelBoxMuleAction<string>(inbox)
    {
        public int Calls { get; private set; }
        protected override ValueTask ExecuteInboxAsync(SquirrelBoxMuleActionContext<string> context, CancellationToken cancellationToken)
        {
            Calls++;
            throw error;
        }
    }
}
