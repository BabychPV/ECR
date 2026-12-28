namespace Ecr.Api.Health;

/// <summary>One report view that has no room for all its name columns; the health page lists them.</summary>
/// <param name="View">Name of the view with its schema.</param>
/// <param name="Names">How many name columns are left out.</param>
internal sealed record ViewWithoutNamesDto(string View, int Names);
