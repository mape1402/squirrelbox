using Microsoft.Extensions.Options;

namespace SquirrelBox.Tests;

/// <summary>Verifies the local reported-failure protocol and persisted duplicate ownership.</summary>
public sealed class ReportedInboxFailureTests
{
    [Fact]
    public void Reported_failure_preserves_original_error_and_external_owner()
    {
        var original = new InvalidOperationException("Business failed.");
        var reported = new Exception("Reported", original);
        reported.Data[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";

        var failure = InboxFailure.FromException(reported);

        Assert.True(failure.IsReported);
        Assert.Equal(original.GetType().FullName, failure.ErrorType);
        Assert.Equal(original.Message, failure.ErrorMessage);
        Assert.Equal(original.ToString(), failure.Details);
        Assert.Equal("Orchestrator", failure.Metadata[InboxFailure.ReportedFailureMetadataKey]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(" ", true)]
    [InlineData("Orchestrator", false)]
    public void Incomplete_signal_does_not_transfer_retry_ownership(string owner, bool hasOriginal)
    {
        var exception = new Exception("Unreported", hasOriginal ? new IOException() : null);
        exception.Data[InboxFailure.ReportedFailureMetadataKey] = owner;

        var failure = InboxFailure.FromException(exception);

        Assert.False(failure.IsReported);
        Assert.Equal(exception.GetType().FullName, failure.ErrorType);
        Assert.Equal(exception.Message, failure.ErrorMessage);
    }

    [Fact]
    public void Reported_failed_duplicate_replays_instead_of_requesting_consumer_retry()
    {
        var failure = new InboxFailure();
        failure.Metadata[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";
        var resolver = new DefaultInboxPolicyResolver(Options.Create(new SquirrelBoxOptions()));

        var decision = resolver.Resolve(new InboxOpenResult(InboxOpenState.DuplicateFailed,
            entry: new InboxEntry { Status = InboxStatus.Failed, FailureDetails = failure }));

        Assert.Equal(InboxPolicyAction.Replay, decision.Action);
        Assert.False(decision.ShouldExecute);
    }

    [Fact]
    public void Unreported_failed_duplicate_keeps_configured_consumer_retry()
    {
        var resolver = new DefaultInboxPolicyResolver(Options.Create(new SquirrelBoxOptions()));

        var decision = resolver.Resolve(new InboxOpenResult(InboxOpenState.DuplicateFailed,
            entry: new InboxEntry { Status = InboxStatus.Failed, FailureDetails = new InboxFailure() }));

        Assert.Equal(InboxPolicyAction.Retry, decision.Action);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_failure_details_do_not_claim_external_retry_ownership(bool hasEntry)
    {
        var resolver = new DefaultInboxPolicyResolver(Options.Create(new SquirrelBoxOptions()));
        var entry = hasEntry ? new InboxEntry { Status = InboxStatus.Failed } : null;

        var decision = resolver.Resolve(new InboxOpenResult(InboxOpenState.DuplicateFailed, entry: entry));

        Assert.Equal(InboxPolicyAction.Retry, decision.Action);
    }

    [Fact]
    public void Payload_conflict_is_not_hidden_by_a_previously_reported_failure()
    {
        var failure = new InboxFailure();
        failure.Metadata[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";
        var resolver = new DefaultInboxPolicyResolver(Options.Create(new SquirrelBoxOptions()));

        var decision = resolver.Resolve(new InboxOpenResult(InboxOpenState.PayloadConflict,
            entry: new InboxEntry { FailureDetails = failure }));

        Assert.Equal(InboxPolicyAction.Reject, decision.Action);
    }
}
