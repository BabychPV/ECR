#pragma warning disable IDE0005
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Data.Common;
using System.Globalization;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MethodologyScriptEndToEndTests
{
    private static async Task IncludeSheetAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        await using var db = builder.CreateContext();
        var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == doc.DocumentId).ConfigureAwait(false);
        document.IncludeSheet(doc.SheetDefId);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<(HttpStatusCode Status, string Body)> WorkflowAsync(HttpClient client, Stand s, string action, object body)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/{action}", UriKind.Relative), body).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static Task<(HttpStatusCode Status, string Body)> SubmitAsync(HttpClient client, Stand s)
        => WorkflowAsync(client, s, "submit", new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true });
}

public sealed partial class SourceDocumentDependentsAcceptanceTests
{
    private static async Task<List<string?>> PanelAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        using var panel = JsonDocument.Parse(await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Consumer.DocumentId}/calculation-issues?periodKey={PeriodKeyValue}", UriKind.Relative)))
            .ConfigureAwait(false));
        return panel.RootElement.TryGetProperty("sourceIssues", out var issues) && issues.ValueKind == JsonValueKind.Array
            ? [.. issues.EnumerateArray().Select(i => i.GetProperty("kind").GetString())]
            : [];
    }
}
