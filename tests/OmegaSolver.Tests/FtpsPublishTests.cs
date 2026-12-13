using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentFTP;
using FluentFTP.Exceptions;
using OmegaSolver.Modules.Share;
using Xunit;

namespace OmegaSolver.Tests;

public class FtpsPublishTests
{
    [Fact]
    public void RejectedReplacementRestoresOriginal()
    {
        using var server = new ScriptedServer(replacementFails: true);
        using var client = server.Connect();
        WithFile(path => Assert.Throws<IOException>(() => FtpsTransfer.UploadFile(client, "/report.pdf", path)));
        Assert.Equal("original", Encoding.UTF8.GetString(server.Files["/report.pdf"]));
        Assert.DoesNotContain("DELE /report.pdf", server.Commands);
    }

    [Fact]
    public void UploadOnlyServerReceivesFinalName()
    {
        using var server = new ScriptedServer(uploadOnly: true);
        using var client = server.Connect();
        WithFile(path => FtpsTransfer.UploadFile(client, "/new.pdf", path));
        Assert.Equal("replacement", Encoding.UTF8.GetString(server.Files["/new.pdf"]));
        Assert.Single(server.Files);
    }

    [Fact]
    public void SourceRenamePermissionDenialAllowsDirectUpload()
    {
        using var server = new ScriptedServer(sourceRefusal: "550 Rename permission denied.");
        using var client = server.Connect();
        WithFile(path => FtpsTransfer.UploadFile(client, "/new.pdf", path));
        Assert.Equal("replacement", Encoding.UTF8.GetString(server.Files["/new.pdf"]));
        Assert.Single(server.Files);
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("RNTO ", StringComparison.Ordinal));
    }

    [Fact]
    public void DestinationRenameNotImplementedAllowsDirectUpload()
    {
        using var server = new ScriptedServer(destinationRefusal: "502 RNTO not implemented.");
        using var client = server.Connect();
        WithFile(path => FtpsTransfer.UploadFile(client, "/report.pdf", path));
        Assert.Equal("replacement", Encoding.UTF8.GetString(server.Files["/report.pdf"]));
        Assert.Single(server.Files);
        Assert.Contains("RNTO /report.pdf", server.Commands);
        Assert.Contains("STOR /report.pdf", server.Commands);
    }

    [Fact]
    public void IisExistingDestinationResponseAllowsSafeReplacement()
    {
        using var server = new ScriptedServer(existingDestinationReply: "550 Cannot create a file when that file already exists.");
        using var client = server.Connect();
        WithFile(path => FtpsTransfer.UploadFile(client, "/report.pdf", path));
        Assert.Equal("replacement", Encoding.UTF8.GetString(server.Files["/report.pdf"]));
        Assert.Single(server.Files);
        Assert.Contains("RNFR /report.pdf", server.Commands);
        Assert.DoesNotContain("DELE /report.pdf", server.Commands);
        Assert.DoesNotContain("STOR /report.pdf", server.Commands);
    }

    [Fact]
    public void ReplacementContinuesIfMlstIsDeniedButListingConfirmsFile()
    {
        using var server = new ScriptedServer(existingDestinationReply: "550 File exists.") { MlstReply = "550 Permission denied." };
        using var client = server.Connect();
        WithFile(path => FtpsTransfer.UploadFile(client, "/report.pdf", path));
        Assert.Equal("replacement", Encoding.UTF8.GetString(server.Files["/report.pdf"]));
        Assert.Single(server.Files);
        Assert.Contains("MLST /report.pdf", server.Commands);
        Assert.Contains("LIST /", server.Commands);
        Assert.DoesNotContain("DELE /report.pdf", server.Commands);
    }

    [Fact]
    public void ExistingDirectoryIsNotMovedAsideToPublishFile()
    {
        using var server = new ScriptedServer();
        server.Directories.Add("/report.pdf");
        using var client = server.Connect();
        WithFile(path => Assert.Throws<IOException>(() => FtpsTransfer.UploadFile(client, "/report.pdf", path)));
        Assert.Contains("/report.pdf", server.Directories);
        Assert.Empty(server.Files);
        Assert.DoesNotContain("RNFR /report.pdf", server.Commands);
    }

    [Theory]
    [InlineData("550 Permission denied.")]
    [InlineData("250-Listing\r\n size=4096; /report.pdf\r\n250 End")]
    public void DirectoryWithSuccessfulSizeIsNotMovedWhenMlstDoesNotGiveItsType(string mlstReply)
    {
        using var server = new ScriptedServer { MlstReply = mlstReply, DirectorySizeReply = "213 4096" };
        server.Directories.Add("/report.pdf");
        using var client = server.Connect();
        WithFile(path => Assert.Throws<IOException>(() => FtpsTransfer.UploadFile(client, "/report.pdf", path)));
        Assert.Contains("/report.pdf", server.Directories);
        Assert.Empty(server.Files);
        Assert.DoesNotContain("RNFR /report.pdf", server.Commands);
        Assert.Contains("LIST /", server.Commands);
    }

    [Fact]
    public void ReplacementIsRefusedIfNeitherMetadataCommandIdentifiesTheFile()
    {
        using var server = new ScriptedServer(existingDestinationReply: "550 File exists.")
        {
            MlstReply = "550 Permission denied.",
            ListingDenied = true
        };
        using var client = server.Connect();
        WithFile(path => Assert.Throws<IOException>(() => FtpsTransfer.UploadFile(client, "/report.pdf", path)));
        Assert.Equal("original", Encoding.UTF8.GetString(server.Files["/report.pdf"]));
        Assert.Single(server.Files);
        Assert.DoesNotContain("RNFR /report.pdf", server.Commands);
    }

    [Theory]
    [InlineData("/ report.pdf")]
    [InlineData("/report.pdf\u00A0")]
    public void ListingWithOnlyAnAmbiguousSiblingDoesNotAuthorizeReplacingADirectory(string sibling)
    {
        using var server = new ScriptedServer { MlstReply = "550 Permission denied.", UnlistedPath = "/report.pdf" };
        server.Directories.Add("/report.pdf");
        server.Files[sibling] = Encoding.UTF8.GetBytes("original");
        using var client = server.Connect();
        WithFile(path => Assert.Throws<IOException>(() => FtpsTransfer.UploadFile(client, "/report.pdf", path)));
        Assert.Contains("/report.pdf", server.Directories);
        Assert.Single(server.Files);
        Assert.DoesNotContain("RNFR /report.pdf", server.Commands);
    }

    [Fact]
    public void DirectoryReportedByMlstIsNotMovedEvenIfSizeSucceeds()
    {
        using var server = new ScriptedServer
        {
            MlstReply = "250-Listing\r\n type=dir; /report.pdf\r\n250 End",
            DirectorySizeReply = "213 4096"
        };
        server.Directories.Add("/report.pdf");
        using var client = server.Connect();
        WithFile(path => Assert.Throws<IOException>(() => FtpsTransfer.UploadFile(client, "/report.pdf", path)));
        Assert.Contains("/report.pdf", server.Directories);
        Assert.Empty(server.Files);
        Assert.Contains("MLST /report.pdf", server.Commands);
        Assert.DoesNotContain("SIZE /report.pdf", server.Commands);
        Assert.DoesNotContain("LIST /", server.Commands);
        Assert.DoesNotContain("RNFR /report.pdf", server.Commands);
    }

    [Fact]
    public void DestinationPermissionDenialDoesNotTriggerDirectUpload()
    {
        using var server = new ScriptedServer(destinationDenied: true);
        using var client = server.Connect();
        WithFile(path => Assert.Throws<FtpCommandException>(() => FtpsTransfer.UploadFile(client, "/report.pdf", path)));
        Assert.Equal("original", Encoding.UTF8.GetString(server.Files["/report.pdf"]));
        Assert.DoesNotContain("STOR /report.pdf", server.Commands);
    }

    [Fact]
    public void LiteralCharactersArePreservedInDirectoriesAndFileNames()
    {
        using var server = new ScriptedServer();
        using var client = server.Connect();
        string path = FtpsTransfer.EnsureDestination(client, ["100%..draft"], new HashSet<string>());
        WithFile(local => FtpsTransfer.UploadFile(client, path + "/report..%2e.pdf", local));
        Assert.Contains("MKD /100%..draft", server.Commands);
        Assert.Equal("replacement", Encoding.UTF8.GetString(server.Files["/100%..draft/report..%2e.pdf"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NonAsciiTrailingWhitespaceCannotRedirectUpload(bool uploadOnly)
    {
        using var server = new ScriptedServer(uploadOnly: uploadOnly);
        server.Files["/report.pdf"] = Encoding.UTF8.GetBytes("original");
        server.Files["/report.pdf\u00A0"] = Encoding.UTF8.GetBytes("literal");
        using var client = server.Connect();
        WithFile(local => Assert.Throws<IOException>(() => FtpsTransfer.UploadFile(client, "/report.pdf\u00A0", local)));
        Assert.Equal("original", Encoding.UTF8.GetString(server.Files["/report.pdf"]));
        Assert.Equal("literal", Encoding.UTF8.GetString(server.Files["/report.pdf\u00A0"]));
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("STOR ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("257 \"/drop \"")]
    [InlineData("257 PWD = /drop ")]
    public void WorkingDirectoryWithTrailingSpaceIsNotRedirectedToSibling(string pwdReply)
    {
        using var server = new ScriptedServer(uploadOnly: true) { PwdReply = pwdReply };
        server.Files["/drop/report.pdf"] = Encoding.UTF8.GetBytes("original");
        using var client = server.Connect();
        Assert.Throws<IOException>(() =>
        {
            string path = FtpsTransfer.EnsureDestination(client, [], new HashSet<string>());
            WithFile(local => FtpsTransfer.UploadFile(client, path + "/report.pdf", local));
        });
        Assert.Equal("original", Encoding.UTF8.GetString(server.Files["/drop/report.pdf"]));
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("STOR ", StringComparison.Ordinal));
    }

    [Fact]
    public void UnquotedWorkingDirectoryWithPwdPrefixIsUsedForUpload()
    {
        using var server = new ScriptedServer(uploadOnly: true) { PwdReply = "257 PWD = /drop box" };
        using var client = server.Connect();
        Assert.Equal("/drop box", client.GetWorkingDirectory());
        string path = FtpsTransfer.EnsureDestination(client, [], new HashSet<string>());
        WithFile(local => FtpsTransfer.UploadFile(client, path + "/report.pdf", local));
        Assert.Equal("replacement", Encoding.UTF8.GetString(server.Files["/drop box/report.pdf"]));
        Assert.Single(server.Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrailingSpacesAreTrimmedBeforeDirectoryCreationAndUpload(bool createBaseDirectory)
    {
        using var server = new ScriptedServer(uploadOnly: true);
        using var client = server.Connect();
        var known = new HashSet<string>();
        const string input = "/trailing. ";
        string path;
        if (createBaseDirectory)
        {
            path = FtpsTransfer.EnsureDestination(client, ["trailing. "], known);
            Assert.Equal("/trailing.", path);
        }
        else
        {
            path = input;
            FtpsTransfer.EnsureDirectory(client, path, known);
        }
        WithFile(local => FtpsTransfer.UploadFile(client, path + "/report.pdf ", local));
        Assert.Contains("MKD /trailing.", server.Commands);
        Assert.Contains("STOR /trailing./report.pdf", server.Commands);
        Assert.Equal("replacement", Encoding.UTF8.GetString(server.Files["/trailing./report.pdf"]));
        Assert.Single(server.Files);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".. ")]
    [InlineData("a/../b")]
    [InlineData("a\\..\\b")]
    [InlineData("file\r\nDELE report.pdf")]
    [InlineData("file\0suffix")]
    public void UnsafeDirectoryComponentsAreRejectedBeforeMkdir(string name)
    {
        using var server = new ScriptedServer();
        using var client = server.Connect();
        Assert.Throws<IOException>(() => FtpsTransfer.EnsureDestination(client, ["first", name], new HashSet<string>()));
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("MKD ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/base/../report.pdf")]
    [InlineData("/base/report.pdf\r\nDELE old.pdf")]
    [InlineData("/base//report.pdf")]
    public void UnsafeUploadPathsAreRejectedBeforeStaging(string path)
    {
        using var server = new ScriptedServer();
        using var client = server.Connect();
        WithFile(local => Assert.Throws<IOException>(() => FtpsTransfer.UploadFile(client, path, local)));
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("STOR ", StringComparison.Ordinal));
    }

    private static void WithFile(Action<string> run)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "replacement");
            run(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class ScriptedServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _worker;
        private readonly bool _replacementFails;
        private readonly bool _uploadOnly;
        private readonly bool _destinationDenied;
        private readonly string? _sourceRefusal;
        private readonly string? _destinationRefusal;
        private readonly string? _existingDestinationReply;
        public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Files { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> Commands { get; } = new();
        public HashSet<string> Directories { get; } = new();
        public string? PwdReply { get; init; }
        public string? MlstReply { get; init; }
        public string? DirectorySizeReply { get; init; }
        public bool ListingDenied { get; init; }
        public string? UnlistedPath { get; init; }

        public ScriptedServer(bool replacementFails = false, bool uploadOnly = false, bool destinationDenied = false,
            string? sourceRefusal = null, string? destinationRefusal = null, string? existingDestinationReply = null)
        {
            _replacementFails = replacementFails;
            _uploadOnly = uploadOnly;
            _destinationDenied = destinationDenied;
            _sourceRefusal = sourceRefusal;
            _destinationRefusal = destinationRefusal;
            _existingDestinationReply = existingDestinationReply;
            if (replacementFails || destinationDenied || destinationRefusal != null || existingDestinationReply != null)
                Files["/report.pdf"] = Encoding.UTF8.GetBytes("original");
            _listener.Start();
            _worker = Task.Run(Serve);
        }

        public FtpClient Connect()
        {
            var client = FtpsTransfer.CreateClient("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port,
                new NetworkCredential("test", "test"));
            client.Config.EncryptionMode = FtpEncryptionMode.None;
            client.Config.CustomStream = null;
            client.Config.DataConnectionType = FtpDataConnectionType.EPSV;
            client.Config.ConnectTimeout = 3000;
            client.Config.ReadTimeout = 3000;
            client.Connect();
            return client;
        }

        private void Serve()
        {
            using var socket = _listener.AcceptTcpClient();
            socket.ReceiveTimeout = 5000;
            using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
            TcpListener? data = null;
            string? source = null;
            writer.WriteLine("220 Test FTP");
            try
            {
                while (reader.ReadLine() is { } command)
                {
                    Commands.Enqueue(command);
                    var fields = command.Split(' ', 2);
                    string path = fields.Length == 2 ? fields[1] : "";
                    string reply;
                    switch (fields[0])
                    {
                        case "USER": reply = "331 Password required."; break;
                        case "PASS": reply = "230 Logged in."; break;
                        case "SYST": reply = "215 UNIX Type: L8"; break;
                        case "FEAT": reply = "211-Features\r\n SIZE\r\n UTF8\r\n" +
                                (MlstReply == null ? "" : " MLST type*;size*;\r\n") + "211 End"; break;
                        case "PWD": reply = PwdReply ?? "257 \"/\""; break;
                        case "MKD": reply = "257 Created."; break;
                        case "EPSV":
                            data?.Stop();
                            data = new TcpListener(IPAddress.Loopback, 0);
                            data.Start();
                            reply = $"229 Entering Extended Passive Mode (|||{((IPEndPoint)data.LocalEndpoint).Port}|).";
                            break;
                        case "STOR":
                            writer.WriteLine("150 Opening data connection.");
                            using (var connection = data!.AcceptTcpClient())
                            using (var payload = new MemoryStream())
                            {
                                connection.ReceiveTimeout = 5000;
                                connection.GetStream().CopyTo(payload);
                                Files[path] = payload.ToArray();
                            }
                            reply = "226 Transfer complete.";
                            break;
                        case "MLST": reply = MlstReply ?? "502 Not implemented."; break;
                        case "LIST":
                            if (ListingDenied)
                            {
                                reply = "550 Permission denied.";
                                break;
                            }
                            writer.WriteLine("150 Opening data connection.");
                            using (var connection = data!.AcceptTcpClient())
                            using (var listing = new StreamWriter(connection.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n" })
                            {
                                string prefix = path.TrimEnd('/') + "/";
                                foreach (string entry in Directories.Concat(Files.Keys))
                                {
                                    if (entry == UnlistedPath || !entry.StartsWith(prefix, StringComparison.Ordinal)) continue;
                                    string name = entry[prefix.Length..];
                                    if (name.Contains('/')) continue;
                                    string permissions = Directories.Contains(entry) ? "drwxr-xr-x" : "-rw-r--r--";
                                    listing.WriteLine($"{permissions} 1 user group 4096 Jan  1 2025 {name}");
                                }
                            }
                            reply = "226 Transfer complete.";
                            break;
                        case "SIZE":
                            reply = Files.TryGetValue(path, out var size) ? $"213 {size.Length}" :
                                Directories.Contains(path) && DirectorySizeReply != null ? DirectorySizeReply : "550 Not found.";
                            break;
                        case "RNFR":
                            source = _uploadOnly || _sourceRefusal != null ? null : path;
                            reply = _sourceRefusal ?? (_uploadOnly ? "550 Permission denied." : "350 Ready.");
                            break;
                        case "RNTO":
                            if (_destinationRefusal != null) reply = _destinationRefusal;
                            else if (_destinationDenied) reply = "550 Permission denied.";
                            else if (Files.ContainsKey(path) || Directories.Contains(path))
                                reply = _existingDestinationReply ?? "550 File exists.";
                            else if (_replacementFails && path == "/report.pdf" && source!.EndsWith(".part", StringComparison.Ordinal))
                                reply = "550 Test refused publication.";
                            else
                            {
                                if (Directories.Remove(source!)) Directories.Add(path);
                                else
                                {
                                    Files.TryRemove(source!, out var bytes);
                                    Files[path] = bytes!;
                                }
                                reply = "250 Rename successful.";
                            }
                            source = null;
                            break;
                        case "DELE":
                            Files.TryRemove(path, out _);
                            reply = "250 Deleted.";
                            break;
                        case "QUIT": writer.WriteLine("221 Goodbye."); return;
                        default: reply = "200 OK."; break;
                    }
                    writer.WriteLine(reply);
                }
            }
            finally
            {
                data?.Stop();
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            _worker.GetAwaiter().GetResult();
        }
    }
}
