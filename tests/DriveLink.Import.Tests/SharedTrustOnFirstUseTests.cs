using System.IO;
using System.Security.Cryptography;
using System.Text;
using DriveLink.Models;
using DriveLink.Services;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;
using Renci.SshNet.Sftp;
using Xunit;

namespace DriveLink.Import.Tests;

// Supporting test (not one of the agreed acceptance tests): when two unpinned drives of
// one server and account share connections, the drive that joins after first use never
// sees a host-key event, so it must still record the fingerprint the shared connections
// trusted. Otherwise its next solo connection would trust whatever key it is shown first.
public sealed class SharedTrustOnFirstUseTests
{
    [Fact]
    public void Joining_unpinned_drive_records_the_fingerprint_learned_by_the_shared_connections()
    {
        var key = new FakeHostKey();
        var registry = new SftpConnectionRegistry(new FakeFactory(key), TimeProvider.System);
        var first = Profile();
        var second = Profile();

        var firstOwner = registry.Acquire(first);
        var firstDrive = new SftpFileSystem(first, false, firstOwner);
        firstDrive.Connect();
        try
        {
            Assert.Equal(key.Fingerprint, HostKeyPolicy.NormalizeFingerprint(first.HostKeyFingerprint));

            var secondOwner = registry.Acquire(second);
            Assert.Same(firstOwner, secondOwner);
            var secondDrive = new SftpFileSystem(second, false, secondOwner);
            secondDrive.Connect();
            try
            {
                Assert.Equal(key.Fingerprint, HostKeyPolicy.NormalizeFingerprint(second.HostKeyFingerprint));
            }
            finally
            {
                secondDrive.Disconnect();
            }
        }
        finally
        {
            firstDrive.Disconnect();
        }
    }

    private static ConnectionProfile Profile() => new()
    {
        Host = "shared-tofu.invalid",
        Port = 22,
        Username = "synthetic",
        PasswordEncrypted = "synthetic-opaque-value",
        HostKeyFingerprint = string.Empty,
        RemotePath = "/",
    };

    private sealed class FakeHostKey
    {
        private readonly KeyHostAlgorithm _algorithm;

        public FakeHostKey()
        {
            using var rsa = RSA.Create(2048);
            var keyFile = new PrivateKeyFile(new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem())));
            _algorithm = keyFile.HostKeyAlgorithms.OfType<KeyHostAlgorithm>().First();
            Fingerprint = HostKeyPolicy.NormalizeFingerprint(NewEventArgs().FingerPrintSHA256)!;
        }

        public string Fingerprint { get; }

        public HostKeyEventArgs NewEventArgs() => new(_algorithm);
    }

    private sealed class FakeFactory(FakeHostKey key) : ISftpConnectionFactory
    {
        public ISftpConnection Connect(ConnectionProfile profile,
            EventHandler<HostKeyEventArgs> verifyHostKey, CancellationToken cancellationToken)
        {
            var args = key.NewEventArgs();
            verifyHostKey(this, args);
            if (!args.CanTrust)
            {
                throw new SshConnectionException("Key exchange negotiation failed.");
            }

            return new FakeConnection();
        }
    }

    private sealed class FakeConnection : ISftpConnection
    {
        private volatile bool _connected = true;

        public bool IsConnected => _connected;

        public SftpFileAttributes GetAttributes(string path) => throw new SftpPathNotFoundException();

        public IEnumerable<ISftpFile> ListDirectory(string path) => [];

        public Stream Open(string path, FileMode mode, FileAccess access) => throw new SftpPathNotFoundException();

        public void Dispose() => _connected = false;
    }
}
