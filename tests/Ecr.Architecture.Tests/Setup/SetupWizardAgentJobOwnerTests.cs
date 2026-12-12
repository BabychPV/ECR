using System.Security;
using Ecr.Setup;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests.Setup;

/// <summary>
/// OPS-5 (аудит 2026-12; рішення власника 12.12): майстер передає <c>-AgentJobOwner</c> — власника завдань SQL Agent
/// без sysadmin. На першому розгортанні поле обов'язкове: без нього <c>deploy-ecr.ps1</c> завдань не створює, і межі
/// партицій перестали б рухатися мовчки. Обходу sysadmin (<c>-AllowSysadminAgentJobOwner</c>) майстер не має.
/// </summary>
public sealed class SetupWizardAgentJobOwnerTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a'b")]
    [InlineData("a]b")]
    [InlineData("a;b")]
    [InlineData("a\"b")]
    public void Перше_розгортання_без_придатного_логіна_не_проходить(string? owner)
    {
        Assert.NotNull(WizardState.AgentJobOwnerProblem(owner, WizardMode.FirstDeployment));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData(@"DOMAIN\ecr-maint")]
    [InlineData(@"DOMAIN\ecr-maint$")]
    [InlineData("ecr_maint")]
    [InlineData(@"NT SERVICE\SQLAgent")]
    public void Придатний_логін_приймається(string owner)
    {
        Assert.Null(WizardState.AgentJobOwnerProblem(owner, WizardMode.FirstDeployment));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Довгий_логін_відхиляється_а_оновлення_поля_не_потребує()
    {
        Assert.NotNull(WizardState.AgentJobOwnerProblem(new string('a', 129), WizardMode.FirstDeployment));
        Assert.Null(WizardState.AgentJobOwnerProblem(new string('a', 128), WizardMode.FirstDeployment));
        Assert.Null(WizardState.AgentJobOwnerProblem(null, WizardMode.Update));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Перше_розгортання_передає_AgentJobOwner_а_обходу_sysadmin_немає()
    {
        using var bootstrap = Secure("Bootstrap-1!");
        var state = new WizardState
        {
            Mode = WizardMode.FirstDeployment,
            DataProtectionThumbprint = "AA11BB22CC33DD44EE55FF6600112233445566AA",
            BootstrapPassword = bootstrap,
            AgentJobOwner = @"DOMAIN\ecr-maint",
        };

        var arguments = DeployArguments.Build(state);

        Assert.Equal(@"DOMAIN\ecr-maint", arguments.Single(a => a.Key == "AgentJobOwner").Value);
        Assert.DoesNotContain(arguments, a => a.Key == "AllowSysadminAgentJobOwner");

        state.Mode = WizardMode.Update;
        Assert.DoesNotContain(DeployArguments.Build(state), a => a.Key == "AgentJobOwner");
    }

    private static SecureString Secure(string value)
    {
        var secure = new SecureString();
        foreach (var c in value)
        {
            secure.AppendChar(c);
        }

        secure.MakeReadOnly();
        return secure;
    }
}
