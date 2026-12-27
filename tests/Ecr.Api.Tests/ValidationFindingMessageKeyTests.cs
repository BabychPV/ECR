// tests/Ecr.Api.Tests/ValidationFindingMessageKeyTests.cs
using System.Text.Json;
using Ecr.Api.Controllers;
using Ecr.Application.Validation;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-0): знахідка називає свій ВИД ключем <c>messageKey</c> — клієнт Issues
/// відрізняє ворота документа (місяць джерела, каскад, сироти, «приховане») від решти без розбору тексту й без
/// здогаду за <c>tableDefId = 0</c>. Одне відображення <see cref="ValidationFindingDto.From"/> на всі три відповіді
/// («Перевірити», збережений підсумок, рік).
/// </summary>
public sealed class ValidationFindingMessageKeyTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static ValidationMessage Gate(string key, int tableDefId = 0)
        => HiddenValidationIssues.FromSubmitRefusal(
            new Ecr.Application.Errors.BusinessRuleException(
                Ecr.Domain.Errors.ErrorCodes.SubmitBlocked, "Подання неможливе.", new Dictionary<string, object?> { ["messageKey"] = key }),
            tableDefId);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(SourceMonthApprovalCheck.MessageKey)]
    [InlineData(SourceMonthApprovalCheck.HiddenMessageKey)]
    [InlineData(SourceMonthApprovalCheck.ProjectMissingMessageKey)]
    [InlineData(SourceCascadePendingCheck.MessageKey)]
    [InlineData(SourceCascadePendingCheck.OwnRecalculationMessageKey)]
    [InlineData(SourceCascadePendingCheck.NotQueuedMessageKey)]
    [InlineData(SourceCascadePendingCheck.OverdueMessageKey)]
    [InlineData(SourceCascadePendingCheck.PublishWaitingMessageKey)]
    [InlineData(SourceCascadePendingCheck.PublishFailingMessageKey)]
    [InlineData(SourceCascadePendingCheck.PublishFailingNoRightMessageKey)]
    [InlineData(SourceCascadePendingCheck.PublishSourceFailingMessageKey)]
    [InlineData(SourceCascadePendingCheck.PublishSourceFailingHiddenMessageKey)]
    [InlineData(SourceCascadePendingCheck.PublishFailingHiddenMessageKey)]
    [InlineData(SourceCascadePendingCheck.PublishSourceFailingMonthsHiddenMessageKey)]
    [InlineData(SourceCascadePendingCheck.PublishNotPreparedMessageKey)]
    [InlineData(SubmitBlockChecks.OrphanedRowsMessageKey)]
    public void Ворота_документа_віддають_свій_ключ(string key)
    {
        var dto = ValidationFindingDto.From(Gate(key));

        Assert.Equal(key, dto.MessageKey);
        Assert.Equal(0, dto.TableDefId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Знеособлене_приховане_віддається_ключем_hiddenIssues_і_після_серіалізації_збереженого_результату()
    {
        Assert.Equal(HiddenValidationIssues.MessageKey, ValidationFindingDto.From(HiddenValidationIssues.Placeholder).MessageKey);

        // Збережений підсумок читається з JSON: посилання на `Placeholder` втрачено, вид лишається за кодом і адресою.
        var stored = JsonSerializer.Deserialize<ValidationMessage>(JsonSerializer.Serialize(HiddenValidationIssues.Placeholder))!;
        Assert.Equal(HiddenValidationIssues.MessageKey, ValidationFindingDto.From(stored).MessageKey);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Знахідка_правила_таблиці_ключа_не_має_а_рік_несе_період()
    {
        var rule = new ValidationMessage(ValidationSeverity.Error, "CAP", "Over the cap", 3, "R1", "C1", BlocksSave: true);

        var dto = ValidationFindingDto.From(rule, 202612);

        Assert.Null(dto.MessageKey);
        Assert.Equal(202612, dto.PeriodKey);
        Assert.Equal("CAP", dto.DisplayCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Ключ_двигуна_перевірки_правила_таблиці_назовні_не_йде_T2_07()
    {
        var engine = new ValidationMessage(ValidationSeverity.Error, "REQ", "Column is required", 3, "R1", "C1", BlocksSave: true)
        {
            MessageKey = "validation.column.required",
            Params = new Dictionary<string, string> { ["column"] = "C1" },
        };

        var dto = ValidationFindingDto.From(engine);
        var json = JsonSerializer.Serialize(dto, Web);

        Assert.Null(dto.MessageKey);
        Assert.DoesNotContain("validation.column.required", json, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Ключ_іде_у_відповідь_як_messageKey_а_параметри_ключа_назовні_не_йдуть()
    {
        var gate = Gate(SourceMonthApprovalCheck.MessageKey) with
        {
            Params = new Dictionary<string, string> { ["sourceDocumentId"] = "42", ["sourceProjectCode"] = "SECRET" },
        };

        var json = JsonSerializer.Serialize(ValidationFindingDto.From(gate), Web);

        Assert.Contains("\"messageKey\":\"err.ECR-SUB-4221.sourceMonthNotApproved\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", json, StringComparison.Ordinal);
        Assert.DoesNotContain("sourceDocumentId", json, StringComparison.Ordinal);
    }
}
