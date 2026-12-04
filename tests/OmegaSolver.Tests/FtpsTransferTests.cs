using System.Net;
using FluentFTP;
using OmegaSolver.Modules.Share;
using Xunit;

namespace OmegaSolver.Tests;

public class FtpsTransferTests
{
    [Fact]
    public void FtpClientRequiresExplicitTlsAndValidCertificates()
    {
        using var client = FtpsTransfer.CreateClient("localhost", 2121, new NetworkCredential("anonymous", ""));

        Assert.Equal(FtpEncryptionMode.Explicit, client.Config.EncryptionMode);
        Assert.True(client.Config.DataConnectionEncryption);
        Assert.False(client.Config.ValidateAnyCertificate);
    }
}
