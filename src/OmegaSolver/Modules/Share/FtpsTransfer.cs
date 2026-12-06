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
            SanitizeUrlEncoding = false,
            SanitizeTraversal = false,
            CustomStream = typeof(FtpsTlsStream)
        }) { Encoding = Encoding.UTF8 };

    internal static void UploadFile(FtpClient client, string remotePath, string localFile)
    {
        remotePath = NormalizePath(remotePath);
        long sourceLength = new FileInfo(localFile).Length;
        string stagedPath = SiblingPath(remotePath, "part");
        bool deleteStagedOnFailure = true;
        try
        {
            UploadVerified(client, localFile, stagedPath, sourceLength);

            FtpReply source = client.Execute($"RNFR {stagedPath}");
            if (source.Success)
            {
                FtpReply destination = client.Execute($"RNTO {remotePath}");
                if (destination.Success)
                {
                    deleteStagedOnFailure = false;
                    return;
                }
                if (IsRenameOverRefusal(destination))
                {
                    VerifyReplacementTargetIsFile(client, remotePath);
                    deleteStagedOnFailure = false;
                    ReplaceWithBackup(client, stagedPath, remotePath);
                    return;
                }
                if (destination.Code != "502") throw new FtpCommandException(destination);
            }
            else if (source.Code?.StartsWith('5') != true)
            {
                throw new FtpCommandException(source);
            }

            Log.Write($"FTPS: el servidor no permite renombrar el temporal. Se subirá directamente a {remotePath} sin reemplazo seguro.");
            try
            {
                UploadVerified(client, localFile, remotePath, sourceLength);
            }
            catch (Exception uploadError) when (IsTransferFailure(uploadError))
            {
                throw new IOException($"Falló la subida directa a {remotePath}. El destino puede haber quedado incompleto.", uploadError);
            }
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

    private static void VerifyReplacementTargetIsFile(FtpClient client, string remotePath)
    {
        if (client.HasFeature(FtpCapability.MLST))
        {
            FtpReply reply = client.Execute($"MLST {remotePath}");
            if (reply.Code == "250")
            {
                Match type = Regex.Match(reply.InfoMessages ?? "",
                    @"(?:^|\n) +(?:[^ =;\r\n]+=[^ ;\r\n]*;)*?type=([^ ;\r\n]+);",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (type.Success)
                {
                    if (string.Equals(type.Groups[1].Value, "file", StringComparison.OrdinalIgnoreCase)) return;
                    throw UnverifiedReplacementTarget(remotePath);
                }
            }
        }

        int separator = remotePath.LastIndexOf('/');
        string parent = remotePath[..Math.Max(1, separator)];
        string name = remotePath[(separator + 1)..];
        FtpListItem[] matches = client.GetListing(parent, FtpListOption.ForceList)
            .Where(item => item.FullName == remotePath).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].Type != FtpObjectType.File || !HasLiteralListName(matches[0], name))
            throw UnverifiedReplacementTarget(remotePath);
    }

    private static bool HasLiteralListName(FtpListItem item, string name)
    {
        string? entry = item.Input;
        int nameStart = (entry?.Length ?? 0) - name.Length;
        return nameStart > 1 && entry![nameStart - 1] == ' ' && !char.IsWhiteSpace(entry[nameStart - 2]) &&
            entry.EndsWith(name, StringComparison.Ordinal);
    }

    private static IOException UnverifiedReplacementTarget(string remotePath) =>
        new($"No se pudo confirmar que el destino FTPS {remotePath} sea un archivo.");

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

    private static bool IsRenameOverRefusal(FtpReply reply) =>
        (reply.Code == "550" && string.Equals(reply.Message?.Trim(),
            "Cannot create a file when that file already exists.", StringComparison.OrdinalIgnoreCase)) ||
        (reply.Code is "550" or "553" &&
         Regex.IsMatch(reply.Message?.Trim() ?? "",
             @"^(?:the )?(?:file|destination(?: file)?|target(?: file)?) (?:already )?exists[.!]?$",
             RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    internal static string EnsureDestination(FtpClient client, IEnumerable<string> segments, HashSet<string> known)
    {
        string[] names = segments.Select(NormalizeSegment).ToArray();
        FtpReply cwd = client.Execute("PWD");
        if (!cwd.Success) throw new FtpCommandException(cwd);
        string message = cwd.Message ?? "";
        const string unquotedPrefix = "PWD = ";
        Match quotedPath = Regex.Match(message, "^\"(/(?:[^\"]|\"\")*)\"(?: |$)");
        string? serverPath = quotedPath.Success ? quotedPath.Groups[1].Value.Replace("\"\"", "\"") :
            message.StartsWith(unquotedPrefix + "/", StringComparison.Ordinal) ? message[unquotedPrefix.Length..] : null;
        if (cwd.Code != "257" || serverPath == null)
            throw new IOException("El servidor FTPS no devolvió un directorio actual válido.");
        string workingDirectory = serverPath.TrimEnd('/');
        if (workingDirectory.Length > 0 && NormalizePath(workingDirectory) != workingDirectory)
            throw new IOException("El directorio actual del servidor FTPS contiene espacios finales en un segmento.");
        string path = workingDirectory;
        foreach (string segment in names)
        {
            path += "/" + segment;
            EnsureDirectory(client, path, known);
        }
        return path;
    }

    internal static void EnsureDirectory(FtpClient client, string remotePath, HashSet<string> known)
    {
        remotePath = NormalizePath(remotePath);
        if (known.Contains(remotePath)) return;
        client.CreateDirectory(remotePath, force: false);
        known.Add(remotePath);
    }

    private static string NormalizePath(string path)
    {
        if (!path.StartsWith('/')) throw new IOException("La ruta FTPS debe comenzar por /.");
        return "/" + string.Join("/", path[1..].Split('/').Select(NormalizeSegment));
    }

    private static string NormalizeSegment(string segment)
    {
        string normalized = segment.TrimEnd(' ');
        if (string.IsNullOrWhiteSpace(normalized) || normalized.TrimEnd() != normalized || normalized is "." or ".." ||
            segment.Contains('/') || segment.Contains('\\') || segment.Any(char.IsControl))
            throw new IOException("La ruta FTPS contiene un segmento no válido.");
        return normalized;
    }

    internal static string DescribeFailure(Exception exception) =>
        "Error de FTPS. El servidor debe admitir TLS explícito (AUTH TLS) y presentar un certificado válido. " +
               "No se intentará una conexión sin cifrar. " + exception.Message;
}
