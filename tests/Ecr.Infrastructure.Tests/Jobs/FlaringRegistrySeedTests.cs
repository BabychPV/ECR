// tests/Ecr.Infrastructure.Tests/Jobs/FlaringRegistrySeedTests.cs
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ fx-flert-stream-ids (рішення людини 10.12): рядки довідників факелів — локальний файл поза git. Неповний файл — відмова
/// з назвою частини, а не тихо порожній довідник; каталог — параметр, інакше змінна середовища, інакше типовий.
/// </summary>
public sealed class FlaringRegistrySeedTests
{
    [Fact]
    [Trait("Requirement", "SGF-FLARING-REGISTRIES")]
    public void Фікстура_читається_повністю()
    {
        var seed = FlaringRegistrySeed.Load(TestFixtures.Path(FlaringRegistrySeed.FileName));

        Assert.Equal(5, seed.Locations.Count);
        Assert.Equal(3, seed.Slots.Count);
        Assert.Equal(15, seed.Pins.Count);
        Assert.Equal(0.1428571m, seed.Slots[2].Coefs[0]);
        Assert.Equal(2, seed.SplitVersions.Count);
        Assert.Equal(new DateOnly(2025, 1, 1), seed.SplitVersions[1].From);
        Assert.Null(seed.SplitVersions[1].To);
        Assert.Equal(new DateOnly(2022, 1, 1), seed.PinValidFrom);
        Assert.Contains(seed.Pins, p => seed.SorOnlyColumns!.Contains(p.Column) && p.Train == "ALL");
    }

    [Theory]
    [Trait("Requirement", "SGF-FLARING-REGISTRIES")]
    [InlineData(null, "file not found")]
    [InlineData("{ not json", "not valid JSON")]
    [InlineData("null", "empty file")]
    [InlineData("""{"locations":[],"caseSummer":"s","caseWinter":"w","slots":[{"slot":1,"streamId":1,"coefs":[1]}],"pins":[{"column":"c","train":"t","streamId":1}],"splitVersions":[{"suffix":"a","from":"2024-01-01"}],"pinValidFrom":"2022-01-01","sorMarker":"SOR","eorMarker":"EOR"}""", "no locations")]
    [InlineData("""{"locations":[{"code":"A","afName":"a","onshore":true,"typeReport":1,"unit":"HP"}],"caseSummer":"s","caseWinter":"w","pins":[{"column":"c","train":"t","streamId":1}],"splitVersions":[{"suffix":"a","from":"2024-01-01"}],"pinValidFrom":"2022-01-01","sorMarker":"SOR","eorMarker":"EOR"}""", "no slots")]
    [InlineData("""{"locations":[{"code":"A","afName":"a","onshore":true,"typeReport":1,"unit":"HP"}],"caseSummer":"s","caseWinter":"w","slots":[{"slot":1,"streamId":1,"coefs":[1]}],"splitVersions":[{"suffix":"a","from":"2024-01-01"}],"pinValidFrom":"2022-01-01","sorMarker":"SOR","eorMarker":"EOR"}""", "no pins")]
    [InlineData("""{"locations":[{"code":"A","afName":"a","onshore":true,"typeReport":1,"unit":"HP"}],"caseSummer":"","caseWinter":"w","slots":[{"slot":1,"streamId":1,"coefs":[1]}],"pins":[{"column":"c","train":"t","streamId":1}],"splitVersions":[{"suffix":"a","from":"2024-01-01"}],"pinValidFrom":"2022-01-01","sorMarker":"SOR","eorMarker":"EOR"}""", "no split case names")]
    [InlineData("""{"locations":[{"code":"A","afName":"","onshore":true,"typeReport":1,"unit":"HP"}],"caseSummer":"s","caseWinter":"w","slots":[{"slot":1,"streamId":1,"coefs":[1]}],"pins":[{"column":"c","train":"t","streamId":1}],"splitVersions":[{"suffix":"a","from":"2024-01-01"}],"pinValidFrom":"2022-01-01","sorMarker":"SOR","eorMarker":"EOR"}""", "location without code or AF name")]
    [InlineData("""{"locations":[{"code":"A","afName":"a","onshore":true,"typeReport":1,"unit":"HP"}],"caseSummer":"s","caseWinter":"w","slots":[{"slot":1,"streamId":1,"coefs":[1]}],"pins":[{"column":"c","train":"","streamId":1}],"splitVersions":[{"suffix":"a","from":"2024-01-01"}],"pinValidFrom":"2022-01-01","sorMarker":"SOR","eorMarker":"EOR"}""", "pin without column or train")]
    [InlineData("""{"locations":[{"code":"A","afName":"a","onshore":true,"typeReport":1,"unit":"HP"}],"caseSummer":"s","caseWinter":"w","slots":[{"slot":1,"streamId":1,"coefs":[1]}],"pins":[{"column":"c","train":"t","streamId":1}],"pinValidFrom":"2022-01-01","sorMarker":"SOR","eorMarker":"EOR"}""", "no split versions")]
    [InlineData("""{"locations":[{"code":"A","afName":"a","onshore":true,"typeReport":1,"unit":"HP"}],"caseSummer":"s","caseWinter":"w","slots":[{"slot":1,"streamId":1,"coefs":[1,2]}],"pins":[{"column":"c","train":"t","streamId":1}],"splitVersions":[{"suffix":"a","from":"2024-01-01"}],"pinValidFrom":"2022-01-01","sorMarker":"SOR","eorMarker":"EOR"}""", "slot coefficients do not match split versions")]
    [InlineData("""{"locations":[{"code":"A","afName":"a","onshore":true,"typeReport":1,"unit":"HP"}],"caseSummer":"s","caseWinter":"w","slots":[{"slot":1,"streamId":1,"coefs":[1]}],"pins":[{"column":"c","train":"t","streamId":1}],"splitVersions":[{"suffix":"a","from":"2024-01-01"}],"sorMarker":"SOR","eorMarker":"EOR"}""", "no pin start date")]
    [InlineData("""{"locations":[{"code":"A","afName":"a","onshore":true,"typeReport":1,"unit":"HP"}],"caseSummer":"s","caseWinter":"w","slots":[{"slot":1,"streamId":1,"coefs":[1]}],"pins":[{"column":"c","train":"t","streamId":1}],"splitVersions":[{"suffix":"a","from":"2024-01-01"}],"pinValidFrom":"2022-01-01","sorMarker":"","eorMarker":"EOR"}""", "no SOR/EOR case markers")]
    public void Відсутній_чи_неповний_файл__відмова_з_причиною(string? content, string reason)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ecr-flaring-seed-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, FlaringRegistrySeed.FileName);
            if (content is not null)
            {
                File.WriteAllText(path, content);
            }

            var ex = Assert.Throws<FlaringRegistrySeedMissingException>(() => new FlaringRegistrySeedSource(dir).Load());

            Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
            Assert.Equal(path, ex.SeedPath);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [Trait("Requirement", "SGF-FLARING-REGISTRIES")]
    public void Каталог__параметр_перекриває_змінну_і_типовий()
    {
        Assert.Equal(@"D:\x", FlaringRegistrySeedSource.ResolveDirectory(@"D:\x"));
        var fromEnv = Environment.GetEnvironmentVariable(FlaringRegistrySeedSource.DirectoryVariable);
        Assert.Equal(
            string.IsNullOrEmpty(fromEnv) ? FlaringRegistrySeedSource.DefaultDirectory : fromEnv,
            FlaringRegistrySeedSource.ResolveDirectory(null));
    }
}
