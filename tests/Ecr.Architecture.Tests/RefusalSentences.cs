using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Api.Errors;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The sentence a person gets for a refusal: the seeded catalogue and the error pipeline of the application itself, no database.
/// </summary>
internal static partial class RefusalSentences
{
    /// <summary>The message of the developer; a person must never see it when the catalogue has a text.</summary>
    public const string Raw = "RAW MESSAGE OF THE DEVELOPER";

    /// <summary>Languages of the interface.</summary>
    public static readonly string[] Languages = ["en", "ru", "kz"];

    private static readonly Lazy<Dictionary<string, UiStringCatalog>> Catalogs = new(Load);

    private static readonly Lazy<Dictionary<string, ServiceProvider>> Services = new(
        () => Languages.ToDictionary(language => language, Provider, StringComparer.Ordinal));

    /// <summary>The seeded texts in the language, with the fallback of the product.</summary>
    public static UiStringCatalog Catalog(string language) => Catalogs.Value[language];

    /// <summary>What the answer says to a person with this language.</summary>
    public static async Task<string> OfAsync(Exception refusal, string language)
    {
        var context = new DefaultHttpContext { RequestServices = Services.Value[language] };
        using var body = new MemoryStream();
        context.Response.Body = body;

        await new ExceptionHandlingMiddleware(_ => throw refusal, NullLogger<ExceptionHandlingMiddleware>.Instance).InvokeAsync(context);

        body.Position = 0;
        using var problem = await JsonDocument.ParseAsync(body);
        return problem.RootElement.GetProperty("detail").GetString() ?? string.Empty;
    }

    private static ServiceProvider Provider(string language)
    {
        var catalog = Substitute.For<IUiStringCatalog>();
        catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Catalog(language));
        var user = Substitute.For<ICurrentUser>();
        user.Language.Returns(language);
        return new ServiceCollection().AddSingleton(catalog).AddSingleton(user).BuildServiceProvider();
    }

    private static Dictionary<string, UiStringCatalog> Load()
    {
        var seeded = new FakeUiStringCatalog();
        foreach (Match row in EnglishRow().Matches(SeedSql.EnCatalog))
        {
            seeded.Add("en", Text(row.Groups[1]), Text(row.Groups[2]));
        }

        // Only the portions of the translations: a removed key has a row of the same form, with the text it had last.
        const string portion = "INSERT INTO #I18N";
        for (var at = SeedSql.Text.IndexOf(portion, StringComparison.Ordinal); at >= 0;)
        {
            var end = SeedSql.Text.IndexOf(SeedSql.PortionEnd, at, StringComparison.Ordinal);
            foreach (Match row in TranslatedRow().Matches(SeedSql.Text[at..end]))
            {
                seeded.Add(row.Groups[2].Value, Text(row.Groups[1]), Text(row.Groups[3]));
            }

            at = SeedSql.Text.IndexOf(portion, end, StringComparison.Ordinal);
        }

        // The answer of the in-memory catalogue is ready at once: it composes the languages by the rules of the product.
        return Languages.ToDictionary(
            language => language,
            language => seeded.GetAsync(language, CancellationToken.None).GetAwaiter().GetResult(),
            StringComparer.Ordinal);
    }

    private static string Text(Group value) => value.Value.Replace("''", "'", StringComparison.Ordinal);

    [GeneratedRegex(@"\(\s*N'((?:[^']|'')*)'\s*,\s*N'en'\s*,\s*N'((?:[^']|'')*)'\s*,\s*[01]\s*\)")]
    private static partial Regex EnglishRow();

    [GeneratedRegex(@"\(\s*N'((?:[^']|'')*)'\s*,\s*N'(ru|kz)'\s*,\s*N'((?:[^']|'')*)'\s*\)")]
    private static partial Regex TranslatedRow();
}
