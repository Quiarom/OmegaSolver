using System.IO;
using Xunit;

namespace OmegaSolver.Tests;

public class SafeVerificationTests
{
    [Fact]
    public void SelfTestWritesRequestedReportWithoutRunningRegistryUndo()
    {
        string report = Path.Combine(Path.GetTempPath(), $"omega-selftest-{Guid.NewGuid():N}.txt");
        try
        {
            Assert.Equal(0, Cli.Run(new[] { "--selftest", report }));
            var lines = File.ReadAllLines(report);
            Assert.Contains(lines, line => line.StartsWith("RESULT=PASS", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, line => line.StartsWith("journal=", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(report);
        }
    }
}
