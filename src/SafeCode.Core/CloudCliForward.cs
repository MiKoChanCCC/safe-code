using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace SafeCode.Core;

public sealed partial class SshSession
{
    private readonly object cloudCliForwardGate = new();
    private CloudCliForward? cloudCliForward;
    private bool cloudCliForwardClosed;

    public Task<uint> ForwardCloudCliAsync(CancellationToken ct = default)
    {
        CloudCliForward tunnel;
        lock (cloudCliForwardGate)
        {
            ObjectDisposedException.ThrowIf(cloudCliForwardClosed, this);
            var pin = trustedKey;
            if (connection == null || pin == null)
                throw new InvalidOperationException("请先连接并验证服务器身份。");
            tunnel = cloudCliForward ??= new CloudCliForward(() =>
                NewPinnedConnection(connection ?? throw new ObjectDisposedException(nameof(SshSession)), pin));
        }
        return tunnel.OpenAsync(ct);
    }

    private void CloseCloudCliForward()
    {
        CloudCliForward? tunnel;
        lock (cloudCliForwardGate)
        {
            cloudCliForwardClosed = true;
            tunnel = cloudCliForward;
            cloudCliForward = null;
        }
        tunnel?.Dispose();
    }

    private sealed class CloudCliForward(Func<SshClient> newConnection) : IDisposable
    {
        private readonly object state = new();
        private readonly SemaphoreSlim changes = new(1, 1);
        private readonly CancellationTokenSource lifetime = new();
        private SshClient? transport;
        private ForwardedPortLocal? forward;
        private uint browserPort;
        private Task? recovery;

        public async Task<uint> OpenAsync(CancellationToken ct)
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await changes.WaitAsync(operation.Token).ConfigureAwait(false);
            try
            {
                uint port = await EnsureForwardAsync(operation.Token).ConfigureAwait(false);
                if (recovery is null || recovery.IsCompleted)
                    recovery = Task.Run(RecoverAsync);
                return port;
            }
            finally { changes.Release(); }
        }

        private async Task<uint> EnsureForwardAsync(CancellationToken ct)
        {
            lock (state)
            {
                ct.ThrowIfCancellationRequested();
                if (transport?.IsConnected == true && forward?.IsStarted == true)
                    return browserPort;
            }
            CloseTransport();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var next = newConnection();
            ForwardedPortLocal? listener = null;
            try
            {
                await next.ConnectAsync(deadline.Token).ConfigureAwait(false);
                // Keep the same browser origin when the dedicated connection needs recovery.
                listener = new ForwardedPortLocal("127.0.0.1", browserPort, "127.0.0.1", 3001);
                next.AddForwardedPort(listener);
                await Task.Run(listener.Start, deadline.Token).ConfigureAwait(false);
                lock (state)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    transport = next;
                    forward = listener;
                    return browserPort = listener.BoundPort;
                }
            }
            catch
            {
                DisposeMountResource(listener);
                DisposeMountResource(next);
                throw;
            }
        }

        private async Task RecoverAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            try
            {
                while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
                {
                    if (!await changes.WaitAsync(0, lifetime.Token).ConfigureAwait(false))
                        continue;
                    try { await EnsureForwardAsync(lifetime.Token).ConfigureAwait(false); }
                    catch (Exception error) when (error is SshAuthenticationException or
                        SshConnectionException { DisconnectReason: DisconnectReason.HostKeyNotVerifiable }) { return; }
                    catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { }
                    catch (Exception error) when (SshRoute.IsNetworkFailure(error) || error is IOException) { }
                    finally { changes.Release(); }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (lifetime.IsCancellationRequested) { }
        }

        private void CloseTransport()
        {
            SshClient? oldTransport;
            ForwardedPortLocal? oldForward;
            lock (state)
            {
                oldTransport = transport;
                oldForward = forward;
                transport = null;
                forward = null;
            }
            DisposeMountResource(oldForward);
            DisposeMountResource(oldTransport);
        }

        public void Dispose()
        {
            lifetime.Cancel();
            CloseTransport();
        }
    }
}
