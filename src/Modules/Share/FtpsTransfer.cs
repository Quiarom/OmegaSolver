using System.IO;
using System.Net;
using System.Security.Authentication;
using System.Text;
using FluentFTP;

namespace OmegaSolver.Modules.Share;

internal static class FtpsTransfer
{
    internal static FtpClient CreateClient(string host, int port, NetworkCredential credentials) =>
        new(host, credentials, port, new FtpConfig
        {
            EncryptionMode = FtpEncryptionMode.Explicit,
            DataConnectionEncryption = true,
            SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ValidateAnyCertificate = false,
            CustomStream = typeof(FtpsTlsStream)
        }) { Encoding = Encoding.UTF8 };

    internal static void UploadFile(FtpClient client, string remotePath, string localFile)
    {
        if (client.UploadFile(localFile, remotePath, FtpRemoteExists.OverwriteInPlace) != FtpStatus.Success)
            throw new IOException("El servidor no confirmó la subida del archivo.");
    }

    internal static string EnsureDestination(FtpClient client, IEnumerable<string> segments, HashSet<string> known)
    {
        string path = client.GetWorkingDirectory().TrimEnd('/');
        foreach (string segment in segments)
        {
            path += "/" + segment;
            EnsureDirectory(client, path, known);
        }
        return path;
    }

    internal static void EnsureDirectory(FtpClient client, string remotePath, HashSet<string> known)
    {
        if (known.Contains(remotePath)) return;
        client.CreateDirectory(remotePath, force: false);
        known.Add(remotePath);
    }

    internal static string DescribeFailure(Exception exception) =>
        "Error de FTPS. El servidor debe admitir TLS explícito (AUTH TLS) y presentar un certificado válido. " +
               "No se intentará una conexión sin cifrar. " + exception.Message;
}
