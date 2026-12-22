namespace SquirrelBox;

/// <summary>
/// Stores structured failure details for a failed inbox entry.
/// </summary>
public sealed class InboxFailure
{
    /// <summary>Identifies a locally reported failure whose retries have an external owner.</summary>
    public const string ReportedFailureMetadataKey = "SquirrelBox.Inbox.ReportedFailure.v1";

    /// <summary>Gets whether this failure was reported and has an external retry owner.</summary>
    public bool IsReported => Metadata is not null && Metadata.TryGetValue(ReportedFailureMetadataKey, out var owner)
        && !string.IsNullOrWhiteSpace(owner);

    /// <summary>
    /// Gets the failure type.
    /// </summary>
    public string ErrorType { get; init; }

    /// <summary>
    /// Gets the failure message.
    /// </summary>
    public string ErrorMessage { get; init; }

    /// <summary>
    /// Gets detailed failure text.
    /// </summary>
    public string Details { get; init; }

    /// <summary>
    /// Gets failure metadata.
    /// </summary>
    public Dictionary<string, string> Metadata { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates failure details from an exception.
    /// </summary>
    /// <param name="exception">The exception to capture.</param>
    /// <returns>The captured failure details.</returns>
    public static InboxFailure FromException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var owner = exception.Data[ReportedFailureMetadataKey] as string;
        var reported = !string.IsNullOrWhiteSpace(owner) && exception.InnerException is not null;
        var original = reported ? exception.InnerException : exception;
        var failure = new InboxFailure
        {
            ErrorType = original.GetType().FullName,
            ErrorMessage = original.Message,
            Details = original.ToString()
        };
        if (reported)
            failure.Metadata[ReportedFailureMetadataKey] = owner;
        return failure;
    }
}
