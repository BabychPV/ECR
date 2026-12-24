namespace Ecr.Application.Errors;

/// <summary>A refresh a person asked for has ended, and some source did not answer.</summary>
/// <remarks>
/// A type of its own so that the job is NOT repeated (<c>JobRetryPolicy</c>): the code means "the source is unavailable" and would be tried three
/// times more, and submit and approval would wait 3.5 minutes longer. The person learns it now and decides whether to ask again.
/// </remarks>
/// <param name="errorCode">Error code.</param>
/// <param name="message">Text that names the sources.</param>
/// <param name="details">Details with the message key.</param>
public sealed class SourceRefreshFailedException(string errorCode, string message, IReadOnlyDictionary<string, object?>? details = null)
    : EcrException(errorCode, message, details);
