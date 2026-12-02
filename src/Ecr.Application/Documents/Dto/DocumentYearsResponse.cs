namespace Ecr.Application.Documents.Dto;

/// <summary>Роки видимих читачеві проєктів — варіанти фільтра «Year» переліку документів.</summary>
/// <param name="Years">Різні роки періодів видимих проєктів, від новішого.</param>
public sealed record DocumentYearsResponse(IReadOnlyList<int> Years);
