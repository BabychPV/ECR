// tests/Ecr.Adapters.Tests/SourceTestFailureCategoryTests.cs
using Ecr.Adapters.PiAf;
using Ecr.Adapters.Sql;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests;

/// <summary>
/// ✎ source-test-categories (знахідка source-test-flert 25.11): категорія відмови тесту з'єднання — те, що бачить людина.
/// Зіпсований рядок і відхилена політикою адреса PI SQL Client — «notConfigured» (лагодити Endpoint, не мережу); тайм-аут
/// SQL (-2) під час читання каталогу — «timeout», а не «unreachable».
/// </summary>
[Collection("SqlServer")]
public sealed class SourceTestFailureCategoryTests(SqlServerFixture sql)
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("Driver={unterminated;Server=pi01.internal;Pwd=Secret123")]
    [InlineData("Driver={PI SQL Client};Server=169.254.169.254")]
    public async Task PiSqlClient_зіпсований_рядок_і_відхилена_адреса_notConfigured(string endpoint)
    {
        var adapter = new PiSqlClientDataSource(
            StoreWith(ExternalTransport.PiSqlClient, endpoint),
            Substitute.For<ISecretProvider>(),
            Settings(("PiSqlClient:AIR:ElementListQuery", "SELECT ?")));

        var error = await Record.ExceptionAsync(() => adapter.DiscoverElementsAsync(1, "Plant", CancellationToken.None));

        Assert.NotNull(error);
        Assert.Equal(TestDataSourceConnectionHandler.FailureNotConfigured, TestDataSourceConnectionHandler.Classify(error));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task SQL_тайм_аут_запиту_каталогу_категорія_timeout()
    {
        var adapter = new SqlDataSource(
            StoreWith(ExternalTransport.Sql, sql.ConnectionString + ";Command Timeout=1"),
            Substitute.For<ISecretProvider>(),
            Settings((SqlDataSource.CatalogQueryKey, "WAITFOR DELAY '00:00:20'; SELECT N'X' AS Code;")));

        var error = await Record.ExceptionAsync(() => adapter.DiscoverAsync(1, CancellationToken.None));

        Assert.NotNull(error);
        Assert.Equal(TestDataSourceConnectionHandler.FailureTimeout, TestDataSourceConnectionHandler.Classify(error));
    }

    private static ICollectionStore StoreWith(ExternalTransport transport, string endpoint)
    {
        var store = Substitute.For<ICollectionStore>();
        var source = new DataSource(
            EcrCode.Create("SRC"),
            new LocalizedText(new Dictionary<string, string> { ["uk"] = "SRC" }),
            transport,
            endpoint,
            "Src.Primary");
        store.FindDataSourceAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(source);

        return store;
    }

    private static ISecretProvider Settings(params (string Key, string Value)[] values)
    {
        var provider = Substitute.For<ISecretProvider>();
        provider.Find(Arg.Any<string>()).Returns(call => values.FirstOrDefault(v => v.Key == call.ArgAt<string>(0)).Value);

        return provider;
    }
}