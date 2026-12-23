namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Thrown when the filter on a connection throws, to say which connection it is. The message keeps the
/// filter's own, because WorkflowCore logs and records only the message; the filter's exception is
/// the <see cref="Exception.InnerException"/>.
/// </summary>
internal sealed class ConnectionFilterException : Exception
{
    public ConnectionFilterException(string target, Exception filterError)
        : base($"The filter on the connection to {target} failed: {filterError.Message}", filterError)
    {
    }

    /// <summary>
    /// Evaluates the filter on the connection to <paramref name="target"/>. Cancelling
    /// <paramref name="cancellationToken"/> is not the filter's failure, so that passes through as it
    /// is. A filter whose own call was cancelled, such as by a timeout, did fail.
    /// </summary>
    public static bool Evaluate(string target, Func<bool> filter, CancellationToken cancellationToken)
    {
        try
        {
            return filter();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new ConnectionFilterException(target, ex);
        }
    }

    /// <summary>
    /// The error to judge a failure by: what the filter threw, so that naming the connection doesn't
    /// change how the failure is handled. Any other exception is returned as it is.
    /// </summary>
    public static Exception Unwrap(Exception exception)
        => exception is ConnectionFilterException { InnerException: { } filterError } ? filterError : exception;
}
