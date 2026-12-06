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
        string stagedPath = SiblingPath(remotePath, "part");
        bool deleteStagedOnFailure = true;
        try
        {
            UploadVerified(client, localFile, stagedPath, sourceLength);

            try
            {
                client.Rename(stagedPath, remotePath);
            }
            catch (FtpCommandException ex) when (IsRenameOverRefusal(client, ex))
            {
                deleteStagedOnFailure = false;
                ReplaceWithBackup(client, stagedPath, remotePath);
            }
            catch (FtpCommandException ex) when (IsRenameSourceDenied(client, ex))
            {
                Log.Write($"FTPS: el servidor no permite renombrar el temporal. Se subirá directamente a {remotePath} sin reemplazo seguro.");
                try
                {
                    UploadVerified(client, localFile, remotePath, sourceLength);
                }
                catch (Exception uploadError) when (IsTransferFailure(uploadError))
                {
                    throw new IOException($"Falló la subida directa a {remotePath}. El destino puede haber quedado incompleto.", uploadError);
                }
                return;
            }
            deleteStagedOnFailure = false;
        }
        finally
        {
            if (deleteStagedOnFailure) TryDelete(client, stagedPath);
        }
    }

    private static void UploadVerified(FtpClient client, string localFile, string path, long sourceLength)
    {
        if (client.UploadFile(localFile, path, FtpRemoteExists.NoCheck) != FtpStatus.Success ||
            client.LastReply.Code is not ("226" or "250"))
            throw new IOException("El servidor no confirmó la subida del archivo.");

        long remoteLength = client.GetFileSize(path);
        if (remoteLength >= 0 && remoteLength != sourceLength)
            throw new IOException("No se pudo verificar que el archivo remoto esté completo.");
    }

    private static bool IsRenameSourceDenied(FtpClient client, FtpCommandException exception) =>
        client.LastReplies is { Count: >= 2 } replies && replies[1].Code != "350" &&
        (exception.CompletionCode is "500" or "502" or "504" ||
         exception.CompletionCode == "550" &&
         Regex.IsMatch(client.LastReply.Message?.Trim() ?? "",
             @"^(?:permission denied|access denied|not enough privileges)[.!]?$",
             RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    private static void ReplaceWithBackup(FtpClient client, string stagedPath, string remotePath)
    {
        string backupPath = SiblingPath(remotePath, "bak");
        try
        {
            client.Rename(remotePath, backupPath);
        }
        catch (Exception ex) when (IsTransferFailure(ex))
        {
            throw ReplacementFailure(remotePath, backupPath, stagedPath, ex);
        }

        try
        {
            client.Rename(stagedPath, remotePath);
        }
        catch (FtpCommandException ex)
        {
            try
            {
                client.Rename(backupPath, remotePath);
            }
            catch (Exception restoreError) when (IsTransferFailure(restoreError))
            {
                throw ReplacementFailure(remotePath, backupPath, stagedPath, new AggregateException(ex, restoreError));
            }
            throw new IOException($"No se pudo reemplazar {remotePath}. Se restauró el original; la subida completa quedó en {stagedPath}.", ex);
        }
        catch (Exception ex) when (IsTransferFailure(ex))
        {
            throw ReplacementFailure(remotePath, backupPath, stagedPath, ex);
        }

        TryDelete(client, backupPath);
    }

    private static IOException ReplacementFailure(string remotePath, string backupPath, string stagedPath, Exception error) =>
        new($"No se pudo confirmar el reemplazo de {remotePath}. Revisa el destino, la copia original {backupPath} y la subida completa {stagedPath}.", error);

    private static string SiblingPath(string remotePath, string extension) =>
        remotePath[..(remotePath.LastIndexOf('/') + 1)] + $".omega-{Guid.NewGuid():N}.{extension}";

    private static bool IsTransferFailure(Exception ex) =>
        ex is FtpException or AuthenticationException or IOException or SocketException;

    private static void TryDelete(FtpClient client, string path)
    {
        try { client.DeleteFile(path); }
        catch (Exception ex) when (IsTransferFailure(ex))
        {
            Log.Write($"No se pudo eliminar el archivo temporal FTPS {path}: {ex.Message}");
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
