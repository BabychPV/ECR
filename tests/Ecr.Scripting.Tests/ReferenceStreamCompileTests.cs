using Ecr.Domain.Enums;
using Ecr.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Scripting.Tests;

/// <summary>
/// ✎ calc-pi-2b: <c>STREAMVALUE("потік", …)</c> у скрипті — літерали першого аргументу в <c>CompiledScript.ReferenceStreams</c>
/// (модуль готує рядки лише цих потоків), непарний хвіст ключів — помилка кількості аргументів.
/// </summary>
public sealed class ReferenceStreamCompileTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public void ReferenceStreams_містить_літерали_потоків_без_повторів()
    {
        var c = T.WithRows(
            "var a = STREAMVALUE(\"S1\", \"Density\", period.End, \"Unit\", row.U);\n"
            + "var b = STREAMVALUE(\"s1\", \"Factor\", period.End);\n"
            + "output X : one = a + b + STREAMVALUE(\"S2\", \"Mol\", period.Start, \"Unit\", row.U, \"Line\", 7);\n");

        Assert.True(c.IsSuccess, T.Describe(c));
        Assert.Equal(["S1", "S2"], c.Script!.ReferenceStreams);
        Assert.Empty(T.WithRows("output X : one = 1;\n").Script!.ReferenceStreams);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public void Непарний_хвіст_ключів_і_Legacy()
    {
        var odd = T.WithRows("output X : one = STREAMVALUE(\"S1\", \"Density\", period.End, \"Unit\");\n");
        Assert.Contains(ScriptDiagnosticCodes.ArgumentCount, T.Codes(odd));

        var legacy = T.WithRows("output X : one = STREAMVALUE(\"S1\", \"Density\", period.End);\n", NumericMode.Legacy);
        Assert.True(legacy.IsSuccess, T.Describe(legacy));
    }
}
