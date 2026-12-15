// tests/Ecr.Application.Tests/Projects/ProjectRolloverMessageTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Projects.Rollover;
using Ecr.Domain.Entities.Documents;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ 15.12: пояснення рядка переходу року — ключ каталогу з параметрами (мовою читача на клієнті) і запасний англійський
/// текст; історичний готовий текст читається як є.
/// </summary>
/// <remarks>
/// Мутації: у <c>Read</c> повертати ключ і для не-конверта — червоний «старий текст без ключа»; у <c>ForCopy</c> переплутати
/// гілки — червоний «лише те, що не перенесено».
/// </remarks>
public sealed class ProjectRolloverMessageTests
{
    private static ProjectRolloverCopy Copy(int streamsSkipped, int sourcesSkipped)
        => new(Routes: 1, Grants: 2, RoleScopes: 0, StreamBindings: 3, StreamBindingsSkipped: streamsSkipped,
            SourceProjects: 1, SourceProjectsSkipped: sourcesSkipped);

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData(0, 0, null, null)]
    [InlineData(2, 0, ProjectRolloverMessage.StreamBindingsSkippedKey, "Stream bindings not copied (one stream - one object rule): 2")]
    [InlineData(0, 3, ProjectRolloverMessage.SourceProjectsSkippedKey, "Source-project records for the new year already present (unchanged): 3")]
    [InlineData(
        2, 3, ProjectRolloverMessage.BothSkippedKey,
        "Stream bindings not copied (one stream - one object rule): 2; Source-project records for the new year already present (unchanged): 3")]
    public void Лише_те_що_не_перенесено_ключем_із_запасним_текстом_як_раніше(
        int streams, int sources, string? key, string? text)
    {
        var stored = ProjectRolloverMessage.ForCopy(Copy(streams, sources));

        var read = ProjectRolloverMessage.Read(stored);

        Assert.Equal(key, read.Key);
        Assert.Equal(text, read.Text);
        if (key is not null)
        {
            Assert.True(stored!.Length <= ProjectRollover.MaxMessageLength);
            Assert.Equal(streams > 0, read.Params!.ContainsKey("streams"));
            Assert.Equal(sources > 0, read.Params!.ContainsKey("sources"));
        }
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Відмови_завдання_несуть_код_параметром()
    {
        var read = ProjectRolloverMessage.Read(ProjectRolloverMessage.CodeTaken("LAND_2027"));

        Assert.Equal(ProjectRolloverMessage.CodeTakenKey, read.Key);
        Assert.Equal("LAND_2027", read.Params!["code"]);
        Assert.Equal("Code LAND_2027 is already in use: the next-year project seems to exist", read.Text);
        Assert.Equal(ProjectRolloverMessage.ManualExistsKey, ProjectRolloverMessage.Read(ProjectRolloverMessage.ManualExists()).Key);
        Assert.Equal(ProjectRolloverMessage.CodeInvalidKey, ProjectRolloverMessage.Read(ProjectRolloverMessage.CodeInvalid("x")).Key);
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData(null)]
    [InlineData("A next-year project already exists (created manually)")]
    [InlineData("{not json")]
    public void Старий_текст_читається_як_є_без_ключа(string? stored)
    {
        var read = ProjectRolloverMessage.Read(stored);

        Assert.Null(read.Key);
        Assert.Null(read.Params);
        Assert.Equal(stored, read.Text);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Невідомий_ключ_не_губиться()
    {
        var stored = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "projects.rollover.message.future", new Dictionary<string, string> { ["n"] = "1" }));

        var read = ProjectRolloverMessage.Read(stored);

        Assert.Equal("projects.rollover.message.future", read.Key);
        Assert.Equal("projects.rollover.message.future; n=1", read.Text);
    }
}
