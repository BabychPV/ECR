using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The generator of the contract turns the comments of the projects it is given into strings of Ecr.Api. One assembly holds 16 MB of strings; past that the
/// compiler stops (CS8103), first on Windows, where the ends of lines are longer: the installer is built there. Batch 25 had 0.2 % of room left.
/// </summary>
/// <remarks>Mutation: take the target <c>KeepContractXmlOnly</c> out of <c>Ecr.Api.csproj</c> - red.</remarks>
public sealed class ApiTextRoomTests
{
    private const int Limit = 15_000_000;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void The_strings_of_the_api_leave_room()
    {
        using var file = File.OpenRead(typeof(Ecr.Api.Observability.BudgetMetrics).Assembly.Location);
        using var assembly = new PEReader(file);
        var size = assembly.GetMetadataReader().GetHeapSize(HeapIndex.UserString);

        Assert.True(
            size < Limit,
            $"Ecr.Api holds {size:N0} bytes of strings of at most 16,777,216. Keep the comments of a project that gives no type to the contract out of it "
            + "(Ecr.Api.csproj, KeepContractXmlOnly), or shorten the comments of Ecr.Application.");
    }
}
