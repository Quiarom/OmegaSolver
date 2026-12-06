using System.Net;
using System.Text;
using FluentFTP;
using OmegaSolver.Modules.Share;
using Xunit;

namespace OmegaSolver.Tests;

public class FtpsTransferTests
{
    [Fact]
    public void FtpClientUsesUtf8BeforeLogin()
    {
        using var client = FtpsTransfer.CreateClient("localhost", 2121, new NetworkCredential("usuário", "contraseña"));

        Assert.Equal(Encoding.UTF8, client.Encoding);
    }

    [Fact]
    public void FtpClientRequiresExplicitTlsAndValidCertificates()
    {
        using var client = FtpsTransfer.CreateClient("localhost", 2121, new NetworkCredential("anonymous", ""));

        Assert.Equal(FtpEncryptionMode.Explicit, client.Config.EncryptionMode);
        Assert.True(client.Config.DataConnectionEncryption);
        Assert.False(client.Config.ValidateAnyCertificate);
    }

    [Fact]
    public void FtpClientUsesDataChannelShutdownHandling()
    {
        using var client = FtpsTransfer.CreateClient("localhost", 2121, new NetworkCredential("anonymous", ""));

        Assert.NotNull(client.Config.CustomStream);
    }
}
