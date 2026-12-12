using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// Класи, що займають спільну статичну стелю одночасних читань PI (<c>SourceObjectCatalogHandler.MaxConcurrentReads</c>),
/// ідуть послідовно: інакше паралельний клас забирає слот, і перевірка стелі бачить менше вільних місць.
/// </summary>
[CollectionDefinition(Name)]
public sealed class SourceReadCeilingCollection
{
    /// <summary>Ім'я колекції.</summary>
    public const string Name = "PI read ceiling";
}
