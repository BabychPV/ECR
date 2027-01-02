using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The other ways in: a permit rule of a calculation stream saved after the retirement, and fields the program fills by name.
/// Invented codes.
/// </summary>
public sealed partial class RegistryFieldRetirementSqlTests
{
    private const string StreamReadsRetired = "err.ECR-REG-0422.streamReadsRetired";

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_permit_rule_saved_after_its_flag_was_retired_is_refused(bool seesRegistry)
    {
        using var plain = new EcrApiFactory(sql);
        using var app = plain.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddScoped(_ => seesRegistry ? Access("Registry.View") : Access());
            s.AddScoped(_ => Actors().User);
        }));
        var (registry, config) = await SeedStreamAsync();
        await using (var db = Context())
        {
            await Retirement(db).RetireAsync(
                registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None);
        }

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => SaveStreamAsync(app, config));

        Assert.Equal(StreamReadsRetired + (seesRegistry ? string.Empty : "Hidden"), refused.Details!["messageKey"]);
        Assert.Equal(seesRegistry, refused.Details.ContainsKey("registryCode"));
        Assert.Equal(seesRegistry, refused.Message.Contains(registry.Code, StringComparison.Ordinal));
    }

    /// <summary>The retirement has found no reader and hasn't committed yet: now a rule that reads the field is saved.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_permit_rule_save_that_starts_during_the_retirement_is_refused()
    {
        using var app = new EcrApiFactory(sql);
        for (var round = 0; round < RaceRounds; round++)
        {
            var (registry, config) = await SeedStreamAsync();
            Task<Exception?>? rival = null;
            var audit = Substitute.For<IAuditWriter>();
            audit.WriteStructureChangeAsync(Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    rival = Task.Run(() => Record.ExceptionAsync(() => SaveStreamAsync(app, config)));
                    await Task.WhenAny(rival, Task.Delay(RaceWindow));
                });

            Exception? retirement;
            await using (var db = Context())
            {
                retirement = await Record.ExceptionAsync(() => Retirement(db, audit).RetireAsync(
                    registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));
            }

            Assert.Null(retirement);
            Assert.NotNull(rival);
            var refused = Assert.IsType<BusinessRuleException>(await rival);
            Assert.StartsWith(StreamReadsRetired, (string)refused.Details!["messageKey"]!, StringComparison.Ordinal);
        }
    }

    /// <summary>Both at once, in whichever order they get there: never both pass.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_retirement_and_a_permit_rule_save_at_once_never_both_pass()
    {
        using var app = new EcrApiFactory(sql);
        for (var round = 0; round < RaceRounds; round++)
        {
            var (registry, config) = await SeedStreamAsync();
            var save = Task.Run(() => Record.ExceptionAsync(() => SaveStreamAsync(app, config)));
            var retire = Task.Run<Exception?>(async () =>
            {
                await using var db = Context();
                return await Record.ExceptionAsync(() => Retirement(db).RetireAsync(
                    registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));
            });

            var failures = await Task.WhenAll(save, retire);

            var refused = Assert.Single(failures, f => f is not null);
            Assert.IsType<BusinessRuleException>(refused);
        }
    }

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("nae.tree", "AfPath", "err.ECR-REG-0422.retireProgramNae")]
    [InlineData("gas.case", "T_C", "err.ECR-REG-0422.retireProgramGas")]
    [InlineData("flare.location", "AF_NAME", "err.ECR-REG-0422.retireProgramFlaring")]
    public async Task A_field_the_program_fills_by_name_is_not_retired(string role, string fieldCode, string messageKey)
    {
        var registry = await SeedRegistryAsync(entries: 0);
        int? previous;
        await using (var db = Context())
        {
            db.RegistryFieldDefs.Add(new RegistryFieldDef(registry.Id, EcrCode.Create(fieldCode), Text(fieldCode), CellDataType.String, 3));
            await db.SaveChangesAsync();

            // A role is held by one registry: take it over for the test and give it back.
            previous = await db.RegistryDefs.Where(d => d.SystemRole == role).Select(d => (int?)d.Id).FirstOrDefaultAsync();
            await SetRoleAsync(db, previous, null);
            await SetRoleAsync(db, registry.Id, role);
        }

        try
        {
            await using var db = Context();
            var error = await Record.ExceptionAsync(() => Retirement(db).RetireAsync(
                registry.Code, fieldCode, "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));

            var refused = Assert.IsType<BusinessRuleException>(error);
            Assert.Equal(messageKey, refused.Details!["messageKey"]);
        }
        finally
        {
            await using var db = Context();
            await SetRoleAsync(db, registry.Id, null);
            await SetRoleAsync(db, previous, role);
        }
    }

    private static Task<int> SetRoleAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, int? registryId, string? role)
        => db.RegistryDefs.Where(d => d.Id == registryId)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.SystemRole, role));

    private static async Task SaveStreamAsync(WebApplicationFactory<Program> app, CalcSubjectStreamDto config)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ICalcSubjectStreamAdminStore>().SaveAsync(null, config, CancellationToken.None);
    }

    /// <summary>A permit type on the registry and a stream (not saved yet) whose permit rule reads <c>Area</c>.</summary>
    private async Task<(RegistryDef Registry, CalcSubjectStreamDto Config)> SeedStreamAsync()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = Context();
        var source = new DataSource(
            EcrCode.Create("RFS" + tag), Text("source"), ExternalTransport.PiSqlClient, "pi://test", "secret-" + tag);
        var methodology = new Methodology(EcrCode.Create("RFM" + tag), Text("methodology"));
        db.AddRange(source, methodology);
        db.PermitTypeDefs.Add(new PermitTypeDef(EcrCode.Create("RFT" + tag), Text("permit"), PermitCategory.Air, registry.Id));
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, "VIEW_RF_" + tag, RegistrySourceKind.External, SourceEntityKind.TemplateView);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        var config = new CalcSubjectStreamDto(
            null, "RFC_" + tag, "Stream", source.Id, entity.Id, ["EventId"], "StartTime", methodology.Id, "Event", true, "EventId",
            "Modified", "StartTime", null, null, "RFT" + tag, "None", null, null, false, null,
            [], [], [new CalcSubjectPermitRuleDto("Equals", "1", "Area")], [], []);
        return (registry, config);
    }
}
