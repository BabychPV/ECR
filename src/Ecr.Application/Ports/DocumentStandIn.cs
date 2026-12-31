// src/Ecr.Application/Ports/DocumentStandIn.cs
namespace Ecr.Application.Ports;

/// <summary>A person who works today in a document in place of its owner.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="UserId">The person; the account is active.</param>
/// <param name="DisplayName">Name of the person.</param>
/// <param name="MayApprove">The entry says that the person may approve too.</param>
public sealed record DocumentStandIn(long DocumentId, int UserId, string DisplayName, bool MayApprove);
