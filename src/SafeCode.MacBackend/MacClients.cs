using SafeCode.Core;
using System.Diagnostics;
namespace SafeCode.Desktop;
internal sealed class MacClients(string directory)
{
    internal static string Quote(string value)=>"'"+value.Replace("'","'\\''")+"'";
    public static async Task<string> Run(string file,IEnumerable<string> args,CancellationToken ct=default)
    {
        var start=new ProcessStartInfo(file){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};foreach(var arg in args)start.ArgumentList.Add(arg);
        using var process=Process.Start(start)??throw new IOException("无法启动系统工具。");var output=process.StandardOutput.ReadToEndAsync(ct);var error=process.StandardError.ReadToEndAsync(ct);
        try{await process.WaitForExitAsync(ct);}catch{try{process.Kill(true);}catch{}throw;}
        if(process.ExitCode!=0)throw new IOException("系统工具执行失败："+await error);return await output;
    }
    public static async Task<string> OpenLocalClientAsync(string name,CancellationToken ct)
    {
        if(name != "Codex")throw new ArgumentException("未知客户端。");
        try{await Run("/usr/bin/open",["-a",name],ct);return "已请求打开 "+name+" 客户端。";}
        catch(IOException){throw new InvalidOperationException("未能打开 "+name+"，请先安装官方客户端，或从应用程序目录启动。");}
    }
    public async Task OpenTerminalAsync(SshSession session,CancellationToken ct)
    {
        if(session.Server?.Statuses.GetValueOrDefault("account")!=true)throw new InvalidOperationException("请先部署工作用户。");
        await session.DeployAsync("ssh",null,ct:ct);await session.VerifyWorkspaceKeyAsync(ct);
        var account=await session.RequestAsync<AccountInfo>("account_info",null,ct);
        var config=Path.Combine(directory,"terminal-config");File.WriteAllText(config,"# Safe Code isolated SSH client\n");MacFiles.Protect(config);
        string[] args=["/usr/bin/ssh","-t","-F",config,"-i",session.KeyPath,"-p",session.Port.ToString(),"-o","BatchMode=yes","-o","ForwardAgent=no","-o","IdentitiesOnly=yes","-o","StrictHostKeyChecking=yes","-o",SshClientOptions.UserKnownHostsFile(session.KnownHostsPath),account.Username+"@"+session.Host,".local/bin/safe-code-terminal"];
        string command=string.Join(" ",args.Select(Quote));
        // AppleScript string encoding is separate from shell quoting. No password in args or scripts.
        string literal="\""+command.Replace("\\","\\\\").Replace("\"","\\\"").Replace("\r","\\r").Replace("\n","\\n")+"\"";
        await Run("/usr/bin/osascript",["-e","tell application \"Terminal\"","-e","activate","-e","do script "+literal,"-e","end tell"],ct);
    }
    internal sealed record DesktopEndpoint(string Ip, int Port, string Username, string CertificateFingerprint);
    internal sealed record DesktopCredentials(string Ip, int Port, string Username, string? Password);

    private static object DesktopOptions(SshSession session) => new { host = session.Host, observedEgress = session.Server?.ObservedEgressIp };

    public static Task<DesktopCredentials> ReadDesktopCredentialsAsync(SshSession session, CancellationToken ct) =>
        session.RequestAsync<DesktopCredentials>("desktop_credentials", DesktopOptions(session), ct);

    public async Task<string> DesktopAsync(SshSession session, DesktopResolution resolution,
        RdpResizePreferences display, CancellationToken ct)
    {
        if (session.Server?.DesktopReady != true)
            throw new InvalidOperationException("请先安装虚拟桌面。");
        var endpoint = await session.RequestAsync<DesktopEndpoint>("desktop_public", DesktopOptions(session), ct);
        await SshSession.VerifyPublicRemoteDesktopAsync(endpoint.Ip, endpoint.Port, endpoint.CertificateFingerprint, ct);
        string folder = Path.Combine(directory, "Desktops");
        Directory.CreateDirectory(folder);
        string profileId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(session.Fingerprint + "|" + endpoint.Ip + "|" + endpoint.Username)))[..20];
        string path = Path.Combine(folder, "Safe Code-" + profileId + ".rdp");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(temp, options) { NewLine = "\r\n" })
                foreach (string line in DesktopSettings(endpoint, resolution, display.Read(), display.ReadFullscreen()))
                    writer.WriteLine(line);
            File.Move(temp, path, true);
            return path;
        }
        finally { File.Delete(temp); }
    }

    internal static string[] DesktopSettings(DesktopEndpoint endpoint, DesktopResolution resolution,
        RdpResizeMode mode, bool fullscreen) =>
    [
        $"full address:s:{endpoint.Ip}:{endpoint.Port}",
        "username:s:" + endpoint.Username,
        "prompt for credentials:i:1",
        "screen mode id:i:" + (fullscreen ? 2 : 1),
        "dynamic resolution:i:" + (mode == RdpResizeMode.Dynamic ? 1 : 0),
        "smart sizing:i:" + (mode == RdpResizeMode.Scale ? 1 : 0),
        "desktopwidth:i:" + resolution.Width,
        "desktopheight:i:" + resolution.Height,
        "authentication level:i:2",
        "redirectclipboard:i:1",
        "bandwidthautodetect:i:1",
        "networkautodetect:i:1"
    ];
}
