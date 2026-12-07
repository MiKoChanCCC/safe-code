using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace SafeCode.Desktop;

// One monitor per authorized FRP tunnel. A new transport, a network change or a
// gap across sleep invalidates the previous SSH verification, even if TCP looks open.
internal sealed class DeviceReturnPath(Func<CancellationToken,Task<JsonElement>> renew,
    Func<CancellationToken,Task<string>> verify, Func<bool> transportReady, Func<bool> processExited,
    CancellationToken lifetime)
{
    private static readonly int[] RetryDelayMs = [4000,8000,16000,30000];
    private const string VerificationTimeout = "设备回连验证超时，请检查本机网络及网关。";
    private const string TransportTimeout = "等待 FRP 设备隧道重连超时，请检查本机网络与网关。";
    private readonly SemaphoreSlim check = new(1);
    private int generation;
    private int verifiedGeneration = -1;
    private int verificationCount;
    private long lastLease, lastVerification;
    private sealed record FailedCheck(int Generation, InvalidOperationException Error);
    private volatile FailedCheck? failure;
    internal string Command { get; private set; } = "";
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static bool Recent(long time,long limit) { long age=Now-time; return age>=0 && age<limit; }

    internal string? Problem
    {
        get
        {
            if(processExited())return "设备隧道进程已退出，请在 SafeCode 停用后重新启用设备接入。";
            if(failure is {} failed)return failed.Error.Message;
            if(!transportReady())return "设备隧道正在重连，请检查本机网络和网关连接。";
            return Volatile.Read(ref verifiedGeneration)==Volatile.Read(ref generation) && Recent(Interlocked.Read(ref lastLease),45000)
                ? null : "正在重新确认设备租约和网关到本机的 SSH 回连，请稍后重试。";
        }
    }

    internal int Generation=>Volatile.Read(ref generation);
    internal void Invalidate()=>Interlocked.Increment(ref generation);
    private void AddressChanged(object? sender,EventArgs args)=>Invalidate();
    internal async Task MonitorAsync()
    {
        NetworkChange.NetworkAddressChanged+=AddressChanged;
        try
        {
            using var timer=new PeriodicTimer(TimeSpan.FromSeconds(4));
            int failures=0;
            long lastAttempt=0;
            int attemptedGeneration=Generation;
            while(await timer.WaitForNextTickAsync(lifetime).ConfigureAwait(false))
            {
                if(Problem==null && Recent(Interlocked.Read(ref lastLease),20000))continue;
                if(failures>0 && Generation==attemptedGeneration && Recent(lastAttempt,RetryDelayMs[failures-1]))continue;
                lastAttempt=Now;
                try { await EnsureAsync(false,lifetime).ConfigureAwait(false); failures=0; }
                catch(InvalidOperationException) { failures=Math.Min(failures+1,RetryDelayMs.Length); attemptedGeneration=Generation; }
            }
        }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested) {}
        finally { NetworkChange.NetworkAddressChanged-=AddressChanged; }
    }

    internal async Task EnsureAsync(bool force,CancellationToken ct)
    {
        var previousProof = Volatile.Read(ref verificationCount);
        var previousFailure = failure;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime);
        linked.CancelAfter(TimeSpan.FromSeconds(12));
        try { await check.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch(OperationCanceledException error) when(!ct.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            // A waiter timing out must leave the active verification alone.
            throw new InvalidOperationException(VerificationTimeout,new TimeoutException(VerificationTimeout,error));
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            lifetime.ThrowIfCancellationRequested();
            if (failure is {} shared && shared != previousFailure && shared.Generation == Generation)
                throw new InvalidOperationException(shared.Error.Message, shared.Error.InnerException);
            bool needsFreshProof = force && previousProof == Volatile.Read(ref verificationCount);
            await CheckAndRecordFailureAsync(needsFreshProof, linked.Token, ct).ConfigureAwait(false);
        }
        finally {check.Release();}
    }

    private async Task CheckAndRecordFailureAsync(bool force, CancellationToken deadline, CancellationToken ct)
    {
        try { await CheckAsync(force,deadline).ConfigureAwait(false); }
        catch(Exception error) when(error is HttpRequestException or IOException or JsonException or InvalidOperationException or
                                    OperationCanceledException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            lifetime.ThrowIfCancellationRequested();
            var message=error switch {
                InvalidOperationException or TimeoutException => SafeCode.Core.UserErrorText.Describe(error),
                OperationCanceledException => VerificationTimeout,
                HttpRequestException {HttpRequestError:HttpRequestError.SecureConnectionError} => "与设备网关的 TLS 握手未完成。请先检查网络，若持续失败再核对网关证书。",
                HttpRequestException => "无法联系设备授权网关，请检查网络和网关证书。",
                _ => "设备网关没有返回有效的续租或 SSH 验证结果，请检查网关服务。"
            };
            var epoch = Interlocked.Increment(ref generation);
            var cause=error is OperationCanceledException ? new TimeoutException(message,error) : error;
            var wrapped = new InvalidOperationException(message,cause);
            failure = new(epoch,wrapped);
            throw wrapped;
        }
    }

    private async Task CheckAsync(bool force,CancellationToken ct)
    {
        if(!force && Problem==null && Recent(Interlocked.Read(ref lastLease),20000))return;
        const string exited = "设备隧道进程已退出，请重新启用设备接入。";
        for(int attempt=0;attempt<2;attempt++)
        {
            int initialGeneration = Generation;
            bool verifyAgain = force || attempt!=0 || Problem!=null || !Recent(Interlocked.Read(ref lastVerification),120000);
            if(processExited())throw new InvalidOperationException(exited);
            // An expired lease prevents FRP from authenticating. Renew before waiting for it.
            var lease=await renew(ct).ConfigureAwait(false);
            if(lease.ValueKind!=JsonValueKind.Object || !lease.TryGetProperty("ready",out var ready) ||
                ready.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new IOException("无效的设备续租响应。");
            while(!transportReady())
            {
                if(processExited())throw new InvalidOperationException(exited);
                try { await Task.Delay(250,ct).ConfigureAwait(false); }
                catch(OperationCanceledException error) { throw new TimeoutException(TransportTimeout,error); }
            }

            int epoch = Generation;
            verifyAgain |= epoch!=initialGeneration || ready.ValueKind==JsonValueKind.False;
            string? command;
            try { command = verifyAgain ? await verify(ct).ConfigureAwait(false) : null; }
            catch(Exception error) when(attempt==0 && !ct.IsCancellationRequested &&
                error is (IOException or HttpRequestException or InvalidOperationException) &&
                (epoch!=Generation || !transportReady()))
            {
                continue;
            }
            ct.ThrowIfCancellationRequested();
            // A result from the old network can't authorize this request. Give
            // the new path one check using the original deadline.
            if(!transportReady() || epoch!=Generation)continue;
            if(command!=null)
            {
                Command=command;
                Interlocked.Exchange(ref lastVerification,Now);
                Interlocked.Increment(ref verificationCount);
            }
            Volatile.Write(ref verifiedGeneration,epoch);
            Interlocked.Exchange(ref lastLease,Now);
            failure=null;
            return;
        }
        throw new InvalidOperationException("验证期间网络发生变化，正在重新确认设备回连。");
    }
}
