using Pigeon.Messaging.Consuming.Dispatching;

namespace SquirrelBox.Messaging.Pigeon;

/// <summary>
/// Finalizes inline entries, stages deferred completion details, and preserves externally reported failures.
/// </summary>
public sealed class SquirrelBoxPigeonExecutionInterceptor : IConsumeExecutionInterceptor
{
    private readonly IInboxService _inbox;

    /// <summary>
    /// Initializes a new instance of the <see cref="SquirrelBoxPigeonExecutionInterceptor"/> class.
    /// </summary>
    /// <param name="inbox">The inbox service.</param>
    public SquirrelBoxPigeonExecutionInterceptor(IInboxService inbox)
    {
        _inbox = inbox ?? throw new ArgumentNullException(nameof(inbox));
    }

    /// <inheritdoc />
    public async ValueTask InvokeAsync(
        ConsumeContext context,
        ConsumeExecutionDelegate next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var deferred = context.ExecutionSource == ConsumeExecutionSource.DeferredReplay;
        var ownedContext = _inbox.Current;
        try
        {
            await next(context, cancellationToken);

            if (ownedContext is { OwnsCompletion: true } &&
                ReferenceEquals(_inbox.Current, ownedContext))
            {
                var completion = CaptureCompletion(context);
                if (deferred)
                    ownedContext.PendingCompletion = completion;
                else
                    await _inbox.CompleteCurrentAsync(completion, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            var failure = InboxFailure.FromException(exception);
            if ((!deferred || failure.IsReported) && ownedContext is { OwnsCompletion: true } &&
                ReferenceEquals(_inbox.Current, ownedContext))
            {
                if (failure.IsReported)
                {
                    foreach (var item in context.ReplyMetadata)
                        if (!string.Equals(item.Key, InboxFailure.ReportedFailureMetadataKey, StringComparison.OrdinalIgnoreCase))
                            failure.Metadata[item.Key] = item.Value;
                }
                await _inbox.FailCurrentAsync(failure, cancellationToken);
                if (!failure.IsReported)
                    throw;
            }
            else
            {
                throw;
            }
        }
    }

    private static InboxCompletion CaptureCompletion(ConsumeContext context)
        => context.ReplyMetadata.Count == 0
            ? InboxCompletion.Empty
            : new InboxCompletion
            {
                Metadata = new Dictionary<string, string>(context.ReplyMetadata, StringComparer.OrdinalIgnoreCase)
            };
}
