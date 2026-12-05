using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace SafeCode.Core;

public sealed record MirrorWebsite(string Url, string AdminUrl, int Port);

public sealed partial class SshSession
{
    private sealed record WebsitePackage(string Data, string Version, string HomeHash);
    private static readonly Lazy<WebsitePackage> WebsiteFiles = new(BuildWebsitePackage);

    private static WebsitePackage BuildWebsitePackage()
    {
        const string prefix = "SafeCode.Mirror.";
        var assembly = typeof(SshSession).Assembly;
        using var bytes = new MemoryStream();
        string? homeHash = null;
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                var path = name[prefix.Length..];
                using var stream = assembly.GetManifestResourceStream(name) ?? throw new IOException("缺少网站文件，请重新安装客户端。");
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                entry.LastWriteTime = new DateTimeOffset(2000,1,1,0,0,0,TimeSpan.Zero);
                using var output = entry.Open();
                if (path == "public/index.html")
                {
                    homeHash = Convert.ToHexStringLower(SHA256.HashData(stream));
                    stream.Position = 0;
                }
                stream.CopyTo(output);
            }
        }
        var data = bytes.ToArray();
        return new(Convert.ToBase64String(data), Convert.ToHexStringLower(SHA256.HashData(data)),
            homeHash ?? throw new IOException("缺少网站首页，请重新安装客户端。"));
    }

    public async Task<MirrorWebsite> DeployWebsiteAsync(CancellationToken ct)
    {
        var files = WebsiteFiles.Value;
        var hints = new { sshHost=Host, assignedIps=Server?.AssignedIps, egressIp=Server?.ObservedEgressIp };
        var result = await RequestGatewayAsync(new { action="deploy_website", hints,
            package=files.Data, version=files.Version, homeHash=files.HomeHash }, ct, timeout:TimeSpan.FromSeconds(105));
        var url=result.GetProperty("url").GetString();
        var admin=result.GetProperty("adminUrl").GetString();
        var port=result.GetProperty("port").GetInt32();
        if (!Uri.TryCreate(url,UriKind.Absolute,out var site) || site.Scheme!=Uri.UriSchemeHttps || site.UserInfo!=""
            || site.Port!=port || site.AbsolutePath!="/" || !string.IsNullOrEmpty(site.Query+site.Fragment)
            || !Uri.TryCreate(admin,UriKind.Absolute,out var owner) || owner.GetLeftPart(UriPartial.Authority)!=site.GetLeftPart(UriPartial.Authority)
            || owner.AbsolutePath!="/admin" || owner.Query!="" || owner.UserInfo!="")
            throw new InvalidDataException("网站已部署，但管理地址无效，请重新打开网关设置。");
        return new(site.AbsoluteUri,owner.AbsoluteUri,port);
    }
}
