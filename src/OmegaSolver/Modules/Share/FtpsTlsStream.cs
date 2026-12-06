using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using FluentFTP;
using FluentFTP.Client.BaseClient;
using FluentFTP.Streams;

namespace OmegaSolver.Modules.Share;

internal sealed class FtpsTlsStream : IFtpStream
{
    private SslStream? _stream;
    private bool _isControlConnection;

    public void Init(BaseFtpClient client, string targetHost, Socket socket,
        CustomRemoteCertificateValidationCallback validate, bool isControlConnection,
        IFtpStream controlStream, IFtpStreamConfig config)
    {
        _isControlConnection = isControlConnection;
        var network = new NetworkStream(socket)
        {
            ReadTimeout = isControlConnection ? client.Config.ReadTimeout : client.Config.DataConnectionReadTimeout,
            WriteTimeout = isControlConnection ? client.Config.WriteTimeout : client.Config.DataConnectionWriteTimeout
        };
        _stream = new SslStream(network);
        _stream.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = targetHost,
            EnabledSslProtocols = client.Config.SslProtocols,
            ClientCertificates = client.Config.ClientCertificates,
            CertificateRevocationCheckMode = client.Config.ValidateCertificateRevocation
                ? X509RevocationMode.Online : X509RevocationMode.NoCheck
        });
    }

    public Stream GetBaseStream() => _stream!;
    public bool CanRead() => _stream?.CanRead == true;
    public bool CanWrite() => _stream?.CanWrite == true;
    public SslProtocols GetSslProtocol() => _stream!.SslProtocol;
    public string GetCipherSuite() => _stream!.NegotiatedCipherSuite.ToString();

    public void Dispose()
    {
        using var stream = _stream;
        _stream = null;
        if (stream?.IsAuthenticated != true) return;

        stream.ShutdownAsync().GetAwaiter().GetResult();
        // On Windows, closing a write-only TLS 1.3 data socket without reading the
        // peer shutdown can reset the connection while the server is still receiving.
        if (!_isControlConnection && stream.SslProtocol == SslProtocols.Tls13)
            stream.ReadByte();
    }
}
