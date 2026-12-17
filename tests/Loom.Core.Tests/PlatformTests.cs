
namespace Loom.Core.Tests;

/// <summary>
/// Everything except the Windows shell must pass its tests on Linux. The gate is where that is
/// proven, so this test pins the gate itself to Linux: if the gate image were ever switched to another OS,
/// the run that is meant to prove it would fail instead. Outside the gate it asserts nothing.
/// </summary>
public class PlatformTests
{
    [Fact]
    public void The_reference_gate_runs_on_linux()
    {
        if (Environment.GetEnvironmentVariable("LOOM_GATE") == "1")
        {
            Assert.True(OperatingSystem.IsLinux(), "The gate must run on Linux, the reference platform");
        }
    }
}
