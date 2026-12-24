// tests/Ecr.Api.Tests/OtherYearTemplateRegistry.cs
using Ecr.Application.Ports;

namespace Ecr.Api.Tests;

/// <summary>
/// The database holds a template of the year layout, but no document of the test is on it. That turns the router of month columns on
/// for every document, and it is the usual state of a real system.
/// </summary>
/// <remarks>The counterpart of <see cref="EmptyLayoutRegistry"/> for tests that pin the number of commands.</remarks>
public sealed class OtherYearTemplateRegistry : ITemplateLayoutRegistry
{
    /// <summary>The only instance (it has no state).</summary>
    public static readonly OtherYearTemplateRegistry Instance = new();

    private OtherYearTemplateRegistry()
    {
    }

    /// <inheritdoc />
    public bool HasAny => true;

    /// <inheritdoc />
    public bool IsYearVersion(int templateVersionId) => false;

    /// <inheritdoc />
    public bool IsYearSheet(int sheetDefId) => false;

    /// <inheritdoc />
    public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
}
