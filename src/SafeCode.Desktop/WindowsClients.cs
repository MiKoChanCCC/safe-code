using System.IO;
using SafeCode.Core;
using System.Diagnostics;

namespace SafeCode.Desktop;

public sealed class WindowsClients : IDisposable
{
    private readonly List<Process> terminals = [];
    private readonly List<RdpDesktop> desktops=[];
    // Accessed on the UI thread. Share the pending open as well as the live window.
    private readonly Dictionary<SshSession, Task<RdpDesktop>> desktopOpens = [];
    private CancellationTokenSource serverLifetime = new();
    private bool disposed;
    internal RdpResizePreferences? ResizePreferences { get; set; }
    internal Action<Exception?>? DisplayOperationCompleted { get; set; }
    public async Task OpenDesktopAsync(SshSession session, CancellationToken ct, DesktopResolution? resolution = null)
    {
        using var operation = BeginServerOperation(ct);
        ct = operation.Token;
        while (desktopOpens.TryGetValue(session, out var pending))
        {
            var existing = await pending.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (existing.CanActivateDesktop)
            {
                if (existing.WindowState == System.Windows.Forms.FormWindowState.Minimized)
                    existing.WindowState = System.Windows.Forms.FormWindowState.Normal;
                existing.Activate();
                return;
            }
            if (!existing.IsDisposed) existing.Close();
            if (desktopOpens.TryGetValue(session, out var current) && current == pending)
                desktopOpens.Remove(session);
        }

        ct.ThrowIfCancellationRequested();
        var opening = LaunchDesktopAsync(session, ct, resolution);
        desktopOpens[session] = opening;
        try
        {
            var window = await opening;
            window.FormClosed += (_, _) => Forget();
        }
        catch
        {
            Forget();
            throw;
        }

        void Forget()
        {
            if (desktopOpens.TryGetValue(session, out var current) && current == opening)
                desktopOpens.Remove(session);
        }
    }
    private async Task<RdpDesktop> LaunchDesktopAsync(SshSession session,CancellationToken ct,DesktopResolution? resolution=null)
    {
        ct.ThrowIfCancellationRequested();
        if(session.Server?.DesktopReady!=true)throw new DesktopNotReadyException();
        var account=await session.RequestAsync<AccountInfo>("desktop_account",null,ct);
        ct.ThrowIfCancellationRequested();
        var connection=await session.PrepareRemoteDesktopAsync(account.Username,false,ct);
        ct.ThrowIfCancellationRequested();
        var window=new RdpDesktop(resolution,ResizePreferences,DisplayOperationCompleted,session.BindDesktopImagePaste(account.Username,connection.Port));desktops.Add(window);
        window.FormClosed+=(_,_)=>desktops.Remove(window);
        try{window.Show();window.Connect("127.0.0.1",connection.Port,account.Username,account.Password,resolution);return window;}catch{window.Close();window.Dispose();throw;}
    }
    public object ResizeOpenDesktops(DesktopResolution resolution)
    {
        int updated=0,deferred=0;foreach(var desktop in desktops.ToArray()){if(desktop.IsDisposed)continue;if(desktop.ApplyResolution(resolution))updated++;else deferred++;}
        return new{windows=updated+deferred,dynamicUpdated=updated,deferred};
    }
    public async Task<bool> VerifyDesktopLoginAsync(SshSession session,CancellationToken ct)
    {
        using var operation = BeginServerOperation(ct);
        ct = operation.Token;
        var before=await session.RequestAsync<System.Text.Json.JsonElement>("desktop_login_probe",null,ct);
        long offset=before.GetProperty("offset").GetInt64();
        using var desktop=await LaunchDesktopAsync(session,ct);
        try{for(int i=0;i<30;i++){await Task.Delay(1000,ct);var state=await session.RequestAsync<System.Text.Json.JsonElement>("desktop_login_probe",new{offset},ct);if(state.GetProperty("loggedIn").GetBoolean())return true;}throw new IOException("远程桌面未在 30 秒内完成自动登录。");}
        finally{if(!desktop.IsDisposed)desktop.Close();}
    }
    private static string NativeSshPath()
    {
        string path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"OpenSSH","ssh.exe");
        return File.Exists(path)?path:"ssh.exe";
    }
    private static string[] SshOptions(SshSession session,string username,bool interactive)
    {
        string config=Path.Combine(Path.GetDirectoryName(session.KnownHostsPath)!,"ssh-client-config");
        File.WriteAllText(config,"# Safe Code 单次连接不加载用户的通配主机配置。\n");
        return [interactive?"-t":"-T","-F",config,"-i",session.KeyPath,"-p",session.Port.ToString(),"-o","BatchMode=yes","-o","ForwardAgent=no","-o","IdentitiesOnly=yes","-o","StrictHostKeyChecking=yes","-o",SshClientOptions.UserKnownHostsFile(session.KnownHostsPath),username+"@"+session.Host];
    }
    public async Task<bool> VerifyNativeSshAsync(SshSession session,CancellationToken ct)
    {
        using var operation = BeginServerOperation(ct);
        ct = operation.Token;
        var account=await session.RequestAsync<AccountInfo>("account_info",null,ct);
        ct.ThrowIfCancellationRequested();
        session.CreateWorkspaceKey();
        var start=new ProcessStartInfo(NativeSshPath()){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(string arg in SshOptions(session,account.Username,false))start.ArgumentList.Add(arg);
        start.ArgumentList.Add("test -x .local/bin/safe-code-terminal && printf SAFE_CODE_NATIVE_SSH_OK");
        using var process=Process.Start(start)??throw new IOException("无法启动 OpenSSH 客户端。");
        var output=process.StandardOutput.ReadToEndAsync(ct);var error=process.StandardError.ReadToEndAsync(ct);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try{await process.WaitForExitAsync(timeout.Token);}catch{if(!process.HasExited)process.Kill(true);throw;}
        if(process.ExitCode!=0||!(await output).Contains("SAFE_CODE_NATIVE_SSH_OK"))throw new IOException("Windows OpenSSH 验证失败："+await error);
        return true;
    }
    public async Task OpenTerminalAsync(SshSession session, CancellationToken ct)
    {
        using var operation = BeginServerOperation(ct);
        ct = operation.Token;
        if (session.Server?.Statuses.GetValueOrDefault("account") != true) throw new InvalidOperationException("请先部署工作用户。");
        await session.DeployAsync("ssh", null, ct: ct); await session.VerifyWorkspaceKeyAsync(ct);
        var account = await session.RequestAsync<AccountInfo>("account_info", null, ct);
        ct.ThrowIfCancellationRequested();
        string ssh=NativeSshPath();
        string[] args=[..SshOptions(session,account.Username,true),".local/bin/safe-code-terminal"];
        var start=new ProcessStartInfo(ssh){UseShellExecute=true};
        foreach(string arg in args)start.ArgumentList.Add(arg);
        var process=Process.Start(start)??throw new IOException("无法打开 Windows 终端。");terminals.Add(process);
    }
    public static string OpenCodex()
    {
        try
        {
            Process.Start(new ProcessStartInfo("codex://") { UseShellExecute = true });
            return "已请求打开 Codex 客户端。";
        }
        catch
        {
            string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (Directory.Exists(Path.Combine(packages, "OpenAI.Codex_2p2nqsd0c76g0")))
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", @"shell:AppsFolder\OpenAI.Codex_2p2nqsd0c76g0!App") { UseShellExecute = true });
                    return "已请求打开 Codex 客户端。";
                }
                catch { }
            }
            throw new InvalidOperationException("未能打开 Codex，请先安装官方客户端，或从开始菜单启动。");
        }
    }
    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)))
            throw new InvalidOperationException("拒绝打开不受支持的地址。");
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
    private CancellationTokenSource BeginServerOperation(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return CancellationTokenSource.CreateLinkedTokenSource(ct, serverLifetime.Token);
    }

    internal void CloseServerClients()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var previous = serverLifetime;
        serverLifetime = new();
        CloseClients(previous);
    }

    private void CloseClients(CancellationTokenSource closing)
    {
        closing.Cancel();
        closing.Dispose();
        desktopOpens.Clear();
        foreach(var desktop in desktops.ToArray()){try{desktop.Close();desktop.Dispose();}catch{}}
        foreach(var terminal in terminals){try{if(!terminal.HasExited)terminal.Kill();terminal.Dispose();}catch{}}
        desktops.Clear();
        terminals.Clear();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CloseClients(serverLifetime);
    }
}
