using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SafeCode.Core;

namespace SafeCode.Desktop;

internal sealed class ClaudeDesktopLanguage(string profile, string stateDirectory, string? resources, bool allowLooseCatalog,
    bool windowsMenus = false)
{
    private const string Chinese = "zh-Hans";
    private static readonly object Gate = new();
    private static readonly Regex Placeholders = new(@"\{\s*([\w.]+)\s*[,}]|</?([A-Za-z][A-Za-z0-9.-]*)\b", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };
    private readonly string config = Path.Combine(profile, "config.json");
    private readonly string receiptFile = Path.Combine(stateDirectory, "client-language.json");
    private readonly string backupFile = Path.Combine(stateDirectory, "client-language-catalog.bak");

    internal sealed record Status(bool Managed, bool NativeSelected, bool NativeAvailable, bool CatalogAvailable,
        int Translated, bool NeedsRecovery, string? UnavailableReason = null);
    private sealed record Receipt(string Profile, bool SetMenu, bool HadLocale, string? PreviousLocale,
        string? Catalog, string? OriginalHash, string? InstalledHash, int Translated, bool Complete, string? InstalledLocale = null);

    internal Status Run(string action, Func<bool> isRunning)
    {
        lock (Gate)
        {
            var nativeLocale = resources == null ? null : FindNativeLocale(resources);
            var looseCatalog = LooseCatalog();
            var catalog = nativeLocale == null ? looseCatalog : null;
            var receipt = File.Exists(receiptFile)
                ? JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(receiptFile))
                    ?? throw new IOException("汉化恢复记录无法读取。")
                : null;
            if (receipt != null && !SamePath(profile, receipt.Profile))
                throw new IOException("当前 Claude Desktop 配置目录与汉化时不同，请切回原来的安装后恢复。");
            var original = File.Exists(config) ? File.ReadAllBytes(config) : null;
            var settings = original == null ? new JsonObject() : ReadObject(original, "Claude Desktop 的语言配置");
            string? locale = settings["locale"]?.GetValue<string>();
            bool NativeSelected() => nativeLocale != null && string.Equals(locale,nativeLocale,StringComparison.OrdinalIgnoreCase);
            string? reason = nativeLocale == null && catalog == null
                ? resources == null ? "请先安装 Claude Desktop，再回来检查简体中文支持。"
                    : "当前 Claude Desktop 版本缺少 Code 主界面的原生简体中文语言包。可在客户端更新后重新检查。"
                : null;
            Status StatusNow() => new(receipt != null, NativeSelected(), nativeLocale != null, catalog != null,
                receipt?.Translated ?? 0, receipt is {Complete:false}, reason);
            if (action == "status") return StatusNow();
            if (action != "install" && action != "restore") throw new ArgumentException("未知的汉化操作。");
            if (action == "install" && receipt is {Complete:false}) throw new IOException("上次汉化尚未完成，请先恢复原语言。");
            if ((action == "restore" && receipt == null) || (action == "install" && receipt != null)) return StatusNow();
            if (isRunning()) throw new InvalidOperationException("请先完全退出 Claude Desktop，再回来重试。");
            if (action == "restore")
            {
                Restore(receipt!, looseCatalog);
                receipt = null;
                locale = ReadLocale();
                return StatusNow();
            }
            if (reason != null) throw new InvalidOperationException(reason);
            if (original == null) throw new InvalidOperationException("请先通过 SafeCode 打开一次 Claude Desktop，完全退出后再来安装。");
            if (NativeSelected()) return StatusNow();
            var requestedLocale = nativeLocale ??
                (catalog != null && !windowsMenus && resources != null && HasShellCatalog(resources,Chinese) ? Chinese : null);

            byte[]? source = null, translated = null;
            int count = 0;
            if (catalog != null)
            {
                source = File.ReadAllBytes(catalog);
                translated = Translate(source, out count);
                if (count == 0) throw new InvalidOperationException("社区词库与此版本的界面不匹配，未安装。");
                DesktopKeyAccess.WriteProfileFile(backupFile, source);
            }
            var setLocale = requestedLocale != null && !string.Equals(locale,requestedLocale,StringComparison.OrdinalIgnoreCase);
            receipt = new(profile, setLocale, settings.ContainsKey("locale"), locale, catalog,
                source == null ? null : Hash(source), translated == null ? null : Hash(translated), count, false, requestedLocale);
            DesktopKeyAccess.WriteProfileFile(receiptFile, JsonSerializer.SerializeToUtf8Bytes(receipt));
            try
            {
                if (catalog != null) ReplaceIfUnchanged(catalog, source!, translated!);
                if (receipt.SetMenu)
                {
                    settings["locale"] = requestedLocale;
                    ReplaceIfUnchanged(config, original, JsonSerializer.SerializeToUtf8Bytes(settings, Pretty));
                    locale = requestedLocale;
                }
                receipt = receipt with { Complete = true };
                DesktopKeyAccess.WriteProfileFile(receiptFile, JsonSerializer.SerializeToUtf8Bytes(receipt));
            }
            catch
            {
                Restore(receipt, catalog);
                throw;
            }
            return StatusNow();
        }
    }

    private void Restore(Receipt receipt, string? catalog)
    {
        // An update can replace the catalog or move it into a signed archive.
        // Restore only the exact file that this installation published.
        if (catalog != null && receipt.Catalog != null && SamePath(catalog, receipt.Catalog))
        {
            var current = File.ReadAllBytes(catalog);
            if (Hash(current) == receipt.InstalledHash)
            {
                var original = File.ReadAllBytes(backupFile);
                if (Hash(original) != receipt.OriginalHash) throw new IOException("原语言文件的备份校验失败，已保留恢复记录。");
                ReplaceIfUnchanged(catalog, current, original);
            }
        }
        if (receipt.SetMenu && File.Exists(config))
        {
            var current = File.ReadAllBytes(config);
            var settings = ReadObject(current, "Claude Desktop 的语言配置");
            if (string.Equals(settings["locale"]?.GetValue<string>(),receipt.InstalledLocale ?? Chinese,StringComparison.OrdinalIgnoreCase))
            {
                if (receipt.HadLocale) settings["locale"] = receipt.PreviousLocale;
                else settings.Remove("locale");
                ReplaceIfUnchanged(config, current, JsonSerializer.SerializeToUtf8Bytes(settings, Pretty));
            }
        }
        File.Delete(receiptFile);
        File.Delete(backupFile);
    }

    private string? ReadLocale() => File.Exists(config)
        ? ReadObject(File.ReadAllBytes(config), "Claude Desktop 的语言配置")["locale"]?.GetValue<string>() : null;

    private string? LooseCatalog()
    {
        if (!allowLooseCatalog || resources == null || !Directory.Exists(resources) ||
            File.GetAttributes(resources).HasFlag(FileAttributes.ReparsePoint) ||
            File.Exists(Path.Combine(resources, "ion-dist.asar"))) return null;
        string path = resources;
        foreach (string part in new[] { "ion-dist", "i18n", "en-US.json" })
        {
            path = Path.Combine(path, part);
            if (!Path.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return null;
        }
        return File.Exists(path) ? path : null;
    }

    private static string? FindNativeLocale(string directory)
    {
        foreach (var locale in new[] { Chinese, "zh-CN" })
            if (HasFrontendCatalog(directory,locale) && HasShellCatalog(directory,locale)) return locale;
        return null;
    }

    private static bool HasShellCatalog(string directory,string locale) =>
        File.Exists(Path.Combine(directory, locale + ".json")) ||
        ArchiveHasCatalog(Path.Combine(directory, "app.asar"), ["resources", "i18n"], locale);

    private static bool HasFrontendCatalog(string directory,string locale)
    {
        string archive = Path.Combine(directory, "ion-dist.asar");
        return File.Exists(archive)
            ? ArchiveHasCatalog(archive, ["i18n"], locale)
            : File.Exists(Path.Combine(directory, "ion-dist", "i18n", locale + ".json"));
    }

    private static bool ArchiveHasCatalog(string path, string[] folders, string locale)
    {
        if (!File.Exists(path)) return false;
        // Only read the ASAR directory. The application and its seal stay intact.
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (file.Length < 16 || reader.ReadUInt32() != 4) return false;
        uint headerSize = reader.ReadUInt32(), payloadSize = reader.ReadUInt32(), textSize = reader.ReadUInt32();
        if (textSize == 0 || textSize > 16 * 1024 * 1024 || textSize > payloadSize ||
            payloadSize + 4L != headerSize || headerSize + 8L > file.Length) return false;
        try
        {
            using var header = JsonDocument.Parse(reader.ReadBytes((int)textSize));
            var item = header.RootElement;
            foreach (var name in folders.Append(locale + ".json"))
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("files", out var files) ||
                    files.ValueKind != JsonValueKind.Object || !files.TryGetProperty(name, out item)) return false;
            }
            return item.ValueKind == JsonValueKind.Object && item.TryGetProperty("size", out var size) &&
                size.ValueKind == JsonValueKind.Number && size.TryGetInt32(out int length) && length > 0;
        }
        catch (JsonException) { return false; }
    }

    private static Dictionary<string,string> LoadTranslations()
    {
        using var stream = typeof(DeploymentCatalog).Assembly.GetManifestResourceStream("SafeCode.ClientLanguage.zh-Hans.gz")
            ?? throw new IOException("SafeCode 缺少随包的简体中文词库。");
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Dictionary<string,string>>(gzip) ?? throw new IOException("简体中文词库无法读取。");
    }

    private static byte[] Translate(byte[] source, out int count)
    {
        var catalog = ReadObject(source, "客户端界面词库");
        var translations = LoadTranslations();
        count = 0;
        foreach (var entry in catalog.ToArray())
        {
            if (entry.Value is not JsonValue text || !text.TryGetValue<string>(out var english) ||
                !translations.TryGetValue(entry.Key, out var chinese) || string.IsNullOrWhiteSpace(chinese) || chinese == english ||
                !Tokens(english).SetEquals(Tokens(chinese))) continue;
            catalog[entry.Key] = chinese;
            count++;
        }
        return JsonSerializer.SerializeToUtf8Bytes(catalog, Pretty);
    }

    private static HashSet<string> Tokens(string text) => Placeholders.Matches(text)
        .Select(m => m.Groups[1].Success ? "{" + m.Groups[1].Value : "<" + m.Groups[2].Value)
        .ToHashSet(StringComparer.Ordinal);
    private static JsonObject ReadObject(byte[] bytes, string label)
    {
        ReadOnlySpan<byte> json = bytes;
        if (json.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) json = json[3..];
        try { return JsonNode.Parse(json) as JsonObject ?? throw new JsonException(); }
        catch (JsonException error) { throw new IOException(label + "格式无效。", error); }
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool SamePath(string left, string right) => string.Equals(left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void ReplaceIfUnchanged(string path, byte[] before, byte[] after) =>
        DesktopKeyAccess.WriteProfileFile(path, after, temp =>
        {
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(before))
                throw new IOException("客户端设置刚刚发生变化，请重试。");
            File.Replace(temp, path, null);
        });
}
