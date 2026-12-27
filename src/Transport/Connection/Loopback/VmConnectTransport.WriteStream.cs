using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using HvRDP.Protocol;

namespace HvRDP.Transport;

internal sealed partial class VmConnectTransport
{
    internal async Task UpgradeInnerTlsPinnedAsync(CancellationToken cancellationToken)
    {
        if (_writeWorker is not { } worker)
        {
            await UpgradeInnerTlsAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_innerSslStream is not null) throw new InvalidOperationException("Inner TLS already active.");
        SslStream outer = _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));

        var innerOptions = new SslClientAuthenticationOptions
        {
            TargetHost = HvRdpLimits.LoopbackHost,
            AllowTlsResume = false,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = static (_, cert, chain, _) =>
            {
                ReleaseChainElements(chain, cert);
                return cert is not null;
            },
        };

        using var reg = cancellationToken.UnsafeRegister(static s => ((VmConnectTransport)s!).Abort(), this);
        await worker.RunAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            VmmsPeerVerifier.VerifyEstablishedLoopbackPeer(_localPort, _verifiedVmmsPid);
            var innerSsl = new SslStream(outer, leaveInnerStreamOpen: true);
            try
            {
                innerSsl.AuthenticateAsClient(innerOptions);
                _innerSslStream = innerSsl;
                return 0;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                try { innerSsl.Dispose(); } catch { }
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception ex)
            {
                try { innerSsl.Dispose(); } catch { }
                throw new HvRdpProtocolException(
                    HvRdpErrorCode.TlsHandshakeFailed,
                    $"Virtual machine inner TLS handshake failed: {ex.Message}",
                    ex);
            }
        }).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReadPinnedAsync(
        TransportIoWorker worker,
        Stream active,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        using var reg = cancellationToken.UnsafeRegister(static s => ((VmConnectTransport)s!).Abort(), this);
        try
        {
            if (worker.IsCurrentThread)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return active.Read(buffer.Span);
            }
            return await worker.RunInlineAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return active.Read(buffer.Span);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask WritePinnedAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        Stream active = (Stream?)_innerSslStream ?? _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        TransportIoWorker worker = _writeWorker ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        cancellationToken.ThrowIfCancellationRequested();
        using var reg = cancellationToken.UnsafeRegister(static s => ((VmConnectTransport)s!).Abort(), this);
        try
        {
            if (worker.IsCurrentThread)
            {
                cancellationToken.ThrowIfCancellationRequested();
                active.Write(buffer.Span);
                active.Flush();
                return;
            }
            await worker.RunAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                active.Write(buffer.Span);
                active.Flush();
                return 0;
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask FlushPinnedAsync(CancellationToken cancellationToken)
    {
        Stream active = (Stream?)_innerSslStream ?? _sslStream ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        TransportIoWorker worker = _writeWorker ?? throw new ObjectDisposedException(nameof(VmConnectTransport));
        cancellationToken.ThrowIfCancellationRequested();
        using var reg = cancellationToken.UnsafeRegister(static s => ((VmConnectTransport)s!).Abort(), this);
        try
        {
            if (worker.IsCurrentThread)
            {
                cancellationToken.ThrowIfCancellationRequested();
                active.Flush();
                return;
            }
            await worker.RunAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                active.Flush();
                return 0;
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class PinnedWriteStream(VmConnectTransport owner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
            => owner.FlushPinnedAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Task FlushAsync(CancellationToken cancellationToken)
            => cancellationToken.IsCancellationRequested
                ? Task.FromCanceled(cancellationToken)
                : Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin)
            => throw new NotSupportedException();

        public override void SetLength(long value)
            => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => owner.WritePinnedAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => owner.WritePinnedAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => owner.WritePinnedAsync(buffer, cancellationToken);
    }
}
