using Xunit;

namespace OmegaSolver.Tests;

public class HostedCiFailureProbeTests
{
    [Fact]
    public void HostedCiReportsFailingTest()
    {
        Assert.Fail("Intentional QA failure: verify the hosted xUnit step goes red.");
    }
}
