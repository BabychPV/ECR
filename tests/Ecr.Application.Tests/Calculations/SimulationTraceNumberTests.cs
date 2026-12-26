using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// F118: a line of the trial run writes a number as formulas do, whatever the language of the server: "0,5" on one server and "0.5" on
/// another is not the same text, and "1,500" reads as another number.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class SimulationTraceNumberTests
{
    [Theory]
    [InlineData("en-US")]
    [InlineData("ru-RU")]
    [InlineData("kk-KZ")]
    public void A_number_of_a_step_does_not_depend_on_the_language_of_the_server(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try
        {
            Assert.Equal(
                "3. EMISSION = -1234.5",
                SimulateMethodologyHandler.Describe(new CalculationTraceStep(3, "EMISSION", null, -1234.5m, null)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
