using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using FluentFTP;
using FluentFTP.Exceptions;
using OmegaSolver.Core;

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
        long sourceLength = new FileInfo(localFile).Length;
        string stagedPath = remotePath[..(remotePath.LastIndexOf('/') + 1)] + $".omega-{Guid.NewGuid():N}.part";
        bool published = false;
        try
        {
            if (client.UploadFile(localFile, stagedPath, FtpRemoteExists.NoCheck) != FtpStatus.Success ||
                client.LastReply.Code is not ("226" or "250"))
                throw new IOException("El servidor no confirmó la subida del archivo.");

            if (client.GetFileSize(stagedPath) != sourceLength)
                throw new IOException("No se pudo verificar que el archivo remoto esté completo.");

            client.Rename(stagedPath, remotePath);
            published = true;
        }
        finally
        {
            if (!published)
            {
                try { client.DeleteFile(stagedPath); }
                catch (Exception ex) when (ex is FtpException or AuthenticationException or IOException or SocketException)
                {
                    Log.Write($"No se pudo eliminar el archivo temporal FTPS {stagedPath}: {ex.Message}");
                }
            }
        }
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
