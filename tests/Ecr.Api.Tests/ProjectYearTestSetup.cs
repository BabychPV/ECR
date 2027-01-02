using System.Runtime.CompilerServices;
using Ecr.TestKit;

namespace Ecr.Api.Tests;

/// <summary>
/// The program under test runs with the real clock here, so the year of a test's project must not run out (from 31.12.2026 19:00 UTC its
/// closed months were held in Grace and the tests of closed months failed). A test about the end of a year sets the dates itself.
/// </summary>
internal static class ProjectYearTestSetup
{
#pragma warning disable CA2255 // a module initializer on purpose: one default for the whole test assembly
    [ModuleInitializer]
    internal static void Init() => TestDocumentBuilder.DefaultProjectEnd = new DateOnly(2099, 12, 31);
#pragma warning restore CA2255
}
