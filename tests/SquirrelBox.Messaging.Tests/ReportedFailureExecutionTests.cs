using NSubstitute;
using Pigeon.Messaging.Consuming.Dispatching;
using SquirrelBox.Messaging.Pigeon;

namespace SquirrelBox.Messaging.Tests;

/// <summary>Verifies transport completion remains separate from a reported business failure.</summary>
public sealed class ReportedFailureExecutionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reported_failure_is_persisted_without_consumer_retry(bool deferred)
    {
        var inbox = Substitute.For<IInboxService>();
        var owned = new InboxContext(new InboxEntry(), "test", true);
        inbox.Current.Returns(owned);
        var context = new ConsumeContext
        {
            ExecutionSource = deferred ? ConsumeExecutionSource.DeferredReplay : default
        };
        context.ReplyMetadata["response"] = "retained";
        // Wire/reply metadata cannot replace the local exception's retry owner.
        context.ReplyMetadata[InboxFailure.ReportedFailureMetadataKey.ToLowerInvariant()] = "untrusted";
        var original = new InvalidOperationException("Business failed.");
        var reported = new Exception("Reported", original);
        reported.Data[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";
        var interceptor = new SquirrelBoxPigeonExecutionInterceptor(inbox);

        await interceptor.InvokeAsync(context, (_, _) => throw reported);

        await inbox.Received(1).FailCurrentAsync(Arg.Is<InboxFailure>(failure =>
            failure.IsReported && failure.ErrorMessage == original.Message &&
            failure.Metadata["response"] == "retained" &&
            failure.Metadata[InboxFailure.ReportedFailureMetadataKey] == "Orchestrator"), Arg.Any<CancellationToken>());
        await inbox.DidNotReceive().CompleteCurrentAsync(Arg.Any<InboxCompletion>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Missing_inbox_does_not_silently_acknowledge_reported_failure()
    {
        var inbox = Substitute.For<IInboxService>();
        var reported = new Exception("Reported", new IOException());
        reported.Data[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";

        var error = await Assert.ThrowsAsync<Exception>(() => new SquirrelBoxPigeonExecutionInterceptor(inbox)
            .InvokeAsync(new ConsumeContext(), (_, _) => throw reported).AsTask());

        Assert.Same(reported, error);
    }

    [Fact]
    public async Task Deferred_publication_failure_is_left_for_mule_retry_policy()
    {
        var inbox = Substitute.For<IInboxService>();
        inbox.Current.Returns(new InboxContext(new InboxEntry(), "mule", true));
        var context = new ConsumeContext { ExecutionSource = ConsumeExecutionSource.DeferredReplay };
        var error = new AggregateException(new InvalidOperationException("Business"), new IOException("Publication"));

        Assert.Same(error, await Assert.ThrowsAsync<AggregateException>(() =>
            new SquirrelBoxPigeonExecutionInterceptor(inbox)
                .InvokeAsync(context, (_, _) => throw error).AsTask()));

        await inbox.DidNotReceive().FailCurrentAsync(Arg.Any<InboxFailure>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reported_failure_does_not_acknowledge_a_replaced_inbox_context()
    {
        var inbox = Substitute.For<IInboxService>();
        var originalContext = new InboxContext(new InboxEntry(), "first", true);
        var replacementContext = new InboxContext(new InboxEntry(), "second", true);
        inbox.Current.Returns(originalContext, replacementContext);
        var reported = new Exception("Reported", new InvalidOperationException("Business failed."));
        reported.Data[InboxFailure.ReportedFailureMetadataKey] = "Orchestrator";

        var error = await Assert.ThrowsAsync<Exception>(() => new SquirrelBoxPigeonExecutionInterceptor(inbox)
            .InvokeAsync(new ConsumeContext(), (_, _) => throw reported).AsTask());

        Assert.Same(reported, error);
        await inbox.DidNotReceive().FailCurrentAsync(Arg.Any<InboxFailure>(), Arg.Any<CancellationToken>());
    }
}
