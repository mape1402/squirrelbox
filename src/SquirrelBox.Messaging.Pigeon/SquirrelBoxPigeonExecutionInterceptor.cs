using Pigeon.Messaging.Consuming.Dispatching;

namespace SquirrelBox.Messaging.Pigeon;

/// <summary>
/// Pigeon consume execution interceptor that finalizes inline entries and stages deferred completion details for Mule.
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

        if (context.ExecutionSource == ConsumeExecutionSource.DeferredReplay)
        {
            var owner = _inbox.Current;
            await next(context, cancellationToken);
            if (owner is { OwnsCompletion: true } && ReferenceEquals(_inbox.Current, owner))
                owner.PendingCompletion = CaptureCompletion(context);
            return;
        }

        try
        {
            await next(context, cancellationToken);

            if (_inbox.Current is { OwnsCompletion: true } current &&
                ReferenceEquals(_inbox.Current, current))
            {
                var completion = CaptureCompletion(context);
                await _inbox.CompleteCurrentAsync(completion, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            if (_inbox.Current is { OwnsCompletion: true } current &&
                ReferenceEquals(_inbox.Current, current))
            {
                await _inbox.FailCurrentAsync(exception, cancellationToken);
            }

            throw;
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
