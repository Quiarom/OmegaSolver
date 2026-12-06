using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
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
        bool deleteStagedOnFailure = true;
        try
        {
            if (client.UploadFile(localFile, stagedPath, FtpRemoteExists.NoCheck) != FtpStatus.Success ||
                client.LastReply.Code is not ("226" or "250"))
                throw new IOException("El servidor no confirmó la subida del archivo.");

            long remoteLength = client.GetFileSize(stagedPath);
            if (remoteLength >= 0 && remoteLength != sourceLength)
                throw new IOException("No se pudo verificar que el archivo remoto esté completo.");

            try
            {
                client.Rename(stagedPath, remotePath);
            }
            catch (FtpCommandException ex) when (IsRenameOverRefusal(client, ex))
            {
                deleteStagedOnFailure = false;
                try
                {
                    client.DeleteFile(remotePath);
                    client.Rename(stagedPath, remotePath);
                }
                catch (Exception fallbackError) when (fallbackError is FtpException or AuthenticationException or IOException or SocketException)
                {
                    throw new IOException(
                        $"No se pudo confirmar el reemplazo de {remotePath}. Revisa el destino o el temporal completo {stagedPath}.",
                        fallbackError);
                }
            }
            deleteStagedOnFailure = false;
        }
        finally
        {
            if (deleteStagedOnFailure)
            {
                try { client.DeleteFile(stagedPath); }
                catch (Exception ex) when (ex is FtpException or AuthenticationException or IOException or SocketException)
                {
                    Log.Write($"No se pudo eliminar el archivo temporal FTPS {stagedPath}: {ex.Message}");
                }
            }
        }
    }

    private static bool IsRenameOverRefusal(FtpClient client, FtpCommandException exception) =>
        exception.CompletionCode is "550" or "553" &&
        client.LastReplies is { Count: >= 2 } replies && replies[1].Code == "350" &&
        Regex.IsMatch(client.LastReply.Message?.Trim() ?? "",
            @"^(?:the )?(?:file|destination(?: file)?|target(?: file)?) (?:already )?exists[.!]?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
