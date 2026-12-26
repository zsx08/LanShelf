using LanShelf.Windows;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Channels;

internal static class Stage2
{
    internal static async Task RunAsync(string root, ShelfFile source, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        var first = Path.Combine(root, "a");
        var second = Path.Combine(root, "b");
        try
        {
            using var client = new ValidationPeer(first);
            using var server = new ValidationPeer(second);
            var clientPin = client.Fingerprint;
            var serverPin = server.Fingerprint;
            var pinBytes = ValidationPeer.ParseFingerprint(serverPin);
            using (var reopened = new ValidationPeer(first))
                Require(reopened.Fingerprint == clientPin, "Windows identity changed after reopening");
            using (var key = CngKey.Open(DeviceIdentity.KeyName(first), CngProvider.MicrosoftSoftwareKeyStorageProvider))
                Require(key.ExportPolicy == CngExportPolicies.None, "persistent Windows private key can be exported");

            var clientTrust = new PeerTrust(first);
            var serverTrust = new PeerTrust(second);
            var shelf = new LocalShelf(Path.Combine(root, "receive"));
            var received = Channel.CreateUnbounded<ShelfFile>();
            var failed = Channel.CreateUnbounded<string>();

            using (var initial = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var network = server.ListenAsync(serverTrust, shelf, file => received.Writer.TryWrite(file),
                    message => failed.Writer.TryWrite(message), initial.Token,
                    () => listening.TrySetResult(), () => { });
                try
                {
                    await listening.Task.WaitAsync(token);
                    await Reject(() => client.SendAsync(IPAddress.Loopback, pinBytes, source, token));
                    await failed.Reader.ReadAsync(token);

                    serverTrust.Arm(clientPin);
                    await Reject(() => client.SendAsync(IPAddress.Loopback, pinBytes, source, token));
                    await failed.Reader.ReadAsync(token);
                    Require((await shelf.LoadAsync(token)).Length == 0, "an incomplete pairing could send a file");
                    await Reject(() => client.PairAsync(IPAddress.Loopback, serverPin, clientTrust, token));
                    Require(!serverTrust.IsTrusted(clientPin), "one-sided approval established trust");

                    var wrongPin = (serverPin[0] == '0' ? "1" : "0") + serverPin[1..];
                    var alteredInvite = PairingInvite.Parse(new PairingInvite(IPAddress.Loopback, wrongPin).ToString());
                    clientTrust.Arm(alteredInvite.Fingerprint);
                    await Reject(() => client.PairAsync(alteredInvite.Address, alteredInvite.Fingerprint, clientTrust, token));
                    await failed.Reader.ReadAsync(token);
                    Require(!clientTrust.IsTrusted(wrongPin) && !serverTrust.IsTrusted(clientPin),
                        "an altered QR fingerprint established trust");

                    var invite = PairingInvite.Parse(new PairingInvite(IPAddress.Loopback, serverPin).ToString());
                    clientTrust.Arm(invite.Fingerprint);
                    string? displayed = null;
                    server.ConfirmCode = code => Task.FromResult((displayed = code).Length == 6);
                    client.ConfirmCode = code => Task.FromResult(false);
                    await Reject(() => client.PairAsync(invite.Address, invite.Fingerprint, clientTrust, token));
                    await failed.Reader.ReadAsync(token);
                    Require(!clientTrust.IsTrusted(serverPin) && !serverTrust.IsTrusted(clientPin), "declined code created trust");
                    string? remote = null;
                    client.ConfirmCode = code => Task.FromResult((remote = code).Length == 6);
                    await client.PairAsync(invite.Address, invite.Fingerprint, clientTrust, token);
                    Require(remote is not null && remote == displayed, "TLS pairing codes differ");
                    Console.WriteLine("PASS: session confirmation rejected once, then both endpoints saw the same six digits");
                    Require(clientTrust.IsTrusted(serverPin) && serverTrust.IsTrusted(clientPin), "paired peers were not persisted");
                }
                finally
                {
                    await Stop(initial, network);
                }
            }
            Console.WriteLine("PASS: persistent non-exportable Windows identity; rejects unknown, pending and altered QR fingerprints; both approvals required");

            using var restarted = new ValidationPeer(second);
            Require(restarted.Fingerprint == serverPin, "server identity changed on restart");
            var restoredServerTrust = new PeerTrust(second);
            var restoredClientTrust = new PeerTrust(first);
            Require(restoredServerTrust.IsTrusted(clientPin) && restoredClientTrust.IsTrusted(serverPin), "trust did not survive reopening");
            using var next = CancellationTokenSource.CreateLinkedTokenSource(token);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var networkAfterRestart = restarted.ListenAsync(restoredServerTrust, shelf, file => received.Writer.TryWrite(file),
                message => failed.Writer.TryWrite(message), next.Token, () => ready.TrySetResult(), () => { });
            try
            {
                await ready.Task.WaitAsync(token);
                await client.CheckAsync(IPAddress.Loopback, pinBytes, token);
                var transferId = Guid.NewGuid();

                using (var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    await Reject(() => client.SendAsync(IPAddress.Loopback, pinBytes, source, cancelled.Token,
                        progress: new InlineProgress(update =>
                        {
                            if (update.Bytes > 0 && update.Bytes < update.Total)
                                cancelled.Cancel();
                        }), transferId: transferId));
                    Require(cancelled.IsCancellationRequested, "test did not reach streaming transfer");
                }
                await failed.Reader.ReadAsync(token);
                Require((await shelf.LoadAsync(token)).Length == 0, "a cancelled file was published");
                long reported = 0;
                await client.SendAsync(IPAddress.Loopback, pinBytes, source, token,
                    progress: new InlineProgress(update => reported = update.Bytes), transferId: transferId);
                var file = await received.Reader.ReadAsync(token);
                Require(reported == source.Size && file.Size == source.Size && file.Sha256 == source.Sha256,
                    "retried transfer length, progress, or digest differs");
                await client.SendAsync(IPAddress.Loopback, pinBytes, source, token, transferId: transferId);
                Require((await shelf.LoadAsync(token)).Length == 1 && !received.Reader.TryRead(out _),
                    "successful retry created a duplicate file");

                restoredServerTrust.Update(clientPin, name: "验证设备", paused: true);
                Require(new PeerTrust(second).List().Single() is { Name: "验证设备", Paused: true },
                    "name or device pause did not survive reopening");
                await Reject(() => client.CheckAsync(IPAddress.Loopback, pinBytes, token));
                await failed.Reader.ReadAsync(token);
                restoredServerTrust.Update(clientPin, paused: false);
                await client.CheckAsync(IPAddress.Loopback, pinBytes, token);

                restoredServerTrust.Revoke(clientPin);
                Require(!new PeerTrust(second).IsTrusted(clientPin), "revocation did not survive reopening");
                await Reject(() => client.CheckAsync(IPAddress.Loopback, pinBytes, token));
                await failed.Reader.ReadAsync(token);
                Console.WriteLine("PASS: trust reload, TLS reconnect, streaming progress, cancellation, idempotent retry, SHA-256 and revocation");
            }
            finally
            {
                await Stop(next, networkAfterRestart);
            }
        }
        finally
        {
            foreach (var directory in new[] { first, second })
            {
                var name = DeviceIdentity.KeyName(directory);
                var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
                if (!CngKey.Exists(name, provider))
                    continue;
                using var key = CngKey.Open(name, provider);
                key.Delete();
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task Reject(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (Exception error) when (error is IOException or AuthenticationException or
            OperationCanceledException or SocketException)
        {
            return;
        }
        throw new InvalidOperationException("Expected the peer operation to be rejected or cancelled.");
    }

    private static async Task Stop(CancellationTokenSource scope, Task listener)
    {
        await scope.CancelAsync();
        try
        {
            await listener;
        }
        catch (OperationCanceledException) { }
    }

    private sealed class InlineProgress(Action<TransferProgress> update) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => update(value);
    }
}
