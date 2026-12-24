using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A retirement and a publication of a formula that reads the field, on two connections at once: exactly one of them succeeds,
/// whichever comes first, and the other is refused in words a person can read.
/// </summary>
public sealed partial class RegistryFieldRetirementSqlTests
{
    private const int RaceRounds = 20;

    /// <summary>How long the first one holds its transaction open for the second to get through, if nothing stops it.</summary>
    private static readonly TimeSpan RaceWindow = TimeSpan.FromSeconds(1);

    /// <summary>The retirement has found that nobody reads the field and hasn't committed yet: now a formula is published.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_publication_that_starts_after_the_retirement_found_no_reader_is_refused()
    {
        for (var round = 0; round < RaceRounds; round++)
        {
            var registry = await SeedRegistryAsync(entries: 0);
            var versionId = await SeedDraftAsync(registry);
            Task<Exception?>? rival = null;

            var audit = Substitute.For<IAuditWriter>();
            audit.WriteStructureChangeAsync(Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    rival = Task.Run(() => Record.ExceptionAsync(
                        () => PublishAsync(versionId, Substitute.For<IAuditWriter>())));
                    await Task.WhenAny(rival, Task.Delay(RaceWindow));
                });

            Exception? retirement;
            await using (var db = Context())
            {
                retirement = await Record.ExceptionAsync(() => Retirement(db, audit).RetireAsync(
                    registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));
            }

            Assert.NotNull(rival);
            var publication = await rival;

            Assert.Null(retirement);
            var key = Assert.IsAssignableFrom<EcrException>(publication).Details!["messageKey"] as string;
            Assert.True(
                key is "err.ECR-REG-0422.publishReadsRetired" or "err.ECR-REG-0409.definitionChanged",
                $"Round {round}: {publication}");
        }
    }

    /// <summary>The publication has passed its checks and hasn't committed yet: now the field is retired.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_retirement_that_starts_while_a_formula_is_being_published_is_refused()
    {
        for (var round = 0; round < RaceRounds; round++)
        {
            var registry = await SeedRegistryAsync(entries: 0);
            var versionId = await SeedDraftAsync(registry);
            Task<Exception?>? rival = null;

            var audit = Substitute.For<IAuditWriter>();
            audit.WritePublicationEventAsync(Arg.Any<PublicationEventRecord>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    rival = Task.Run<Exception?>(async () =>
                    {
                        await using var db = Context();
                        return await Record.ExceptionAsync(() => Retirement(db).RetireAsync(
                            registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"",
                            CancellationToken.None));
                    });
                    await Task.WhenAny(rival, Task.Delay(RaceWindow));
                });

            var publication = await Record.ExceptionAsync(() => PublishAsync(versionId, audit));
            Assert.NotNull(rival);
            var retirement = await rival;

            Assert.Null(publication);
            var refused = Assert.IsType<BusinessRuleException>(retirement);
            Assert.Equal("err.ECR-REG-0422.retireRead", refused.Details!["messageKey"]);
            await using var check = Context();
            Assert.False(await check.RegistryFieldDefs.AsNoTracking()
                .AnyAsync(f => f.RegistryDefId == registry.Id && f.RetiredAt != null));
        }
    }
}
