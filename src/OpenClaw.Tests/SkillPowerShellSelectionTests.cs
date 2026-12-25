using OpenClaw.Agent;
using Xunit;

namespace OpenClaw.Tests;

public sealed class SkillPowerShellSelectionTests
{
    [Theory]
    [InlineData(true, new[] { "powershell" }, "powershell")]
    [InlineData(true, new[] { "pwsh", "powershell" }, "pwsh")]
    [InlineData(true, new string[0], "pwsh")]
    [InlineData(false, new[] { "powershell" }, "pwsh")]
    public void SelectPowerShell_WhenInterpretersDiffer_ShouldFallBackOnlyOnLocalWindows(
        bool runsOnLocalWindows, string[] installed, string expected)
        => Assert.Equal(expected, OpenClawToolExecutor.SelectPowerShell(runsOnLocalWindows, installed.Contains));
}
