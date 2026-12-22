using System.IO;
using DriveLink.Helpers;
using DriveLink.Models;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace DriveLink.Services;

/// <summary>Opens SSH.NET SFTP sessions with the profile's timeouts and credentials.</summary>
internal sealed class SshNetSftpConnectionFactory : ISftpConnectionFactory
{
    public ISftpConnection Connect(ConnectionProfile profile,
        EventHandler<HostKeyEventArgs> verifyHostKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // Never connect without host-key verification (SSHNET-SEC-2): SSH.NET trusts
        // any key when no HostKeyReceived handler is attached.
        ArgumentNullException.ThrowIfNull(verifyHostKey);

        var connectionInfo = new ConnectionInfo(profile.Host, profile.Port, profile.Username,
            BuildAuthMethods(profile))
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(profile.ConnectionTimeoutSeconds, 1, 300)),
        };
        var client = new SftpClient(connectionInfo)
        {
            OperationTimeout = TimeSpan.FromSeconds(Math.Clamp(profile.OperationTimeoutSeconds, 5, 600)),
            KeepAliveInterval = TimeSpan.FromSeconds(15),

            // SSH.NET defaults to 32 KiB SFTP buffers; 256 KiB keeps reads and writes
            // from being one round trip per 32 KiB (as the former pool did).
            BufferSize = 256 * 1024,
        };
        client.HostKeyReceived += verifyHostKey;
        try
        {
            // Connect, not ConnectAsync: SSH.NET 2026.0.0 sizes the socket's send and receive
            // buffers at 10 x 68,536 bytes on Connect but 2 x 68,536 on ConnectAsync, and that
            // smaller buffer caps one connection near 2 MiB/s at a 60 ms round trip (live PIPE-9,
            // 2026-12-20). Cancellation disposes the client, which ends a Connect in progress.
            cancellationToken.ThrowIfCancellationRequested();
            using (cancellationToken.Register(static state => ((SftpClient)state!).Dispose(), client))
            {
                client.Connect();
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new SshNetSftpConnection(client);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            client.Dispose();
            throw new OperationCanceledException("The SFTP connection was cancelled.", ex, cancellationToken);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static AuthenticationMethod[] BuildAuthMethods(ConnectionProfile profile)
    {
        if (!string.IsNullOrEmpty(profile.PrivateKeyPath))
        {
            var passphrase = CredentialHelper.Decrypt(profile.PrivateKeyPassphraseEncrypted);
            var keyFile = PrivateKeyLoader.Load(profile.PrivateKeyPath, passphrase);
            return [new PrivateKeyAuthenticationMethod(profile.Username, keyFile)];
        }

        return [new PasswordAuthenticationMethod(profile.Username,
            CredentialHelper.Decrypt(profile.PasswordEncrypted))];
    }
}

/// <summary>One SSH.NET SFTP session shared by many requests and handles.</summary>
internal sealed class SshNetSftpConnection : ISftpConnection
{
    private readonly SftpClient _client;
    private int _disposed;

    public SshNetSftpConnection(SftpClient client) => _client = client;

    public bool IsConnected
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            try
            {
                return _client.IsConnected;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    public SftpFileAttributes GetAttributes(string path) => _client.GetAttributes(path);

    public IEnumerable<ISftpFile> ListDirectory(string path) => _client.ListDirectory(path);

    public Stream Open(string path, FileMode mode, FileAccess access) => _client.Open(path, mode, access);

    public void CreateDirectory(string path) => _client.CreateDirectory(path);

    public void DeleteFile(string path) => _client.DeleteFile(path);

    public void DeleteDirectory(string path) => _client.DeleteDirectory(path);

    public void RenameFile(string oldPath, string newPath) => _client.RenameFile(oldPath, newPath);

    public void SetAttributes(string path, SftpFileAttributes attributes) => _client.SetAttributes(path, attributes);

    public byte[] ReadAllBytes(string path) => _client.ReadAllBytes(path);

    public void WriteAllBytes(string path, byte[] bytes) => _client.WriteAllBytes(path, bytes);

    public void UploadFile(Stream input, string path, bool canOverride, Action<ulong>? uploadCallback) =>
        _client.UploadFile(input, path, canOverride, uploadCallback);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _client.Disconnect();
        }
        catch (Exception)
        {
            // The session may already be gone.
        }

        _client.Dispose();
    }
}
