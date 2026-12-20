// src/Ecr.Application/Ports/IDirectoryEmailLookup.cs
namespace Ecr.Application.Ports;

/// <summary>How the address lookup in the directory ended.</summary>
public enum DirectoryEmailOutcome
{
    /// <summary>The <c>mail</c> attribute was found.</summary>
    Found,

    /// <summary>The record exists but <c>mail</c> is empty (or there is no record for the SID).</summary>
    NotFound,

    /// <summary>Synchronization is disabled by configuration (<c>Auth:Windows:SyncEmailFromDirectory</c>).</summary>
    Disabled,

    /// <summary>The directory is unavailable: the machine is not in a domain, an LDAP failure, a timeout.</summary>
    Unavailable,
}

/// <summary>Result of an address lookup in the directory.</summary>
/// <param name="Outcome">How the lookup ended.</param>
/// <param name="Email">Address (only for <see cref="DirectoryEmailOutcome.Found"/>).</param>
public sealed record DirectoryEmailResult(DirectoryEmailOutcome Outcome, string? Email = null);

/// <summary>
/// ✎ integ-ad-email (human decision 16.12 "email from AD at login"): the <c>mail</c> attribute of an AD account by SID.
/// </summary>
/// <remarks>
/// ⛔ NEVER throws and does not take longer than its limit (2 s): login does not depend on directory availability. It does not store
/// AD credentials — it reads under the service account. The result is cached per user.
/// </remarks>
public interface IDirectoryEmailLookup
{
    /// <summary>Looks up an account address.</summary>
    /// <param name="sid">SID from the Windows ticket.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<DirectoryEmailResult> FindEmailAsync(string sid, CancellationToken ct);
}
