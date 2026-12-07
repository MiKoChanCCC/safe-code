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
    internal const string AssistMarker = "client-language-assist.enabled";
    internal const string AssistSettingsCatalog = "client-language-settings.json";
    private readonly string assistFile = Path.Combine(stateDirectory, AssistMarker);
    private readonly string backupFile = Path.Combine(stateDirectory, "client-language-catalog.bak");

    internal sealed record Status(bool Managed, bool ChineseMenus, bool MenuAvailable, bool CatalogAvailable, int Translated, bool NeedsRecovery, string? UnavailableReason = null, bool AssistAvailable = false, bool AssistEnabled = false);
    private sealed record Receipt(string Profile, bool SetMenu, bool HadLocale, string? PreviousLocale,
        string? Catalog, string? OriginalHash, string? InstalledHash, int Translated, bool Complete);

    internal Status Run(string action, Func<bool> isRunning)
    {
        lock (Gate)
        {
            bool shellMenus = resources != null && HasNativeChinese(resources);
            bool frontChinese = resources != null && HasFrontendChinese(resources);
            bool menus = shellMenus && (!windowsMenus || frontChinese);
            string? catalog = LooseCatalog();
            bool assistAvailable = resources != null && !frontChinese &&
                ArchiveHasCatalog(Path.Combine(resources, "ion-dist.asar"), ["i18n"], "en-US");
            var assistEnabled = File.Exists(assistFile);
            if (action is "assist-on" or "assist-off" || (assistAvailable && action == "status" && !File.Exists(receiptFile)))
            {
                if (action == "assist-on")
                {
                    if (!assistAvailable) throw new InvalidOperationException("当前安装未识别到可标注的英文 Code 界面，请重新打开客户端汉化。");
                    PrepareAssistSettings();
                    DesktopKeyAccess.WriteProfileFile(assistFile, "1"u8.ToArray());
                }
                else if (action == "assist-off" && assistEnabled) File.Delete(assistFile);
                else if (assistEnabled) PrepareAssistSettings();
                return new(File.Exists(receiptFile), false, menus, catalog != null, 0, false, null, assistAvailable, File.Exists(assistFile));
            }
            var receipt = File.Exists(receiptFile)
                ? JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(receiptFile))
                    ?? throw new IOException("汉化恢复记录无法读取。")
                : null;
            if (receipt != null && !SamePath(profile, receipt.Profile))
                throw new IOException("当前 Claude Desktop 配置目录与汉化时不同，请切回原来的安装后恢复。");
            if (action == "status" && assistAvailable && assistEnabled) PrepareAssistSettings();
            var original = File.Exists(config) ? File.ReadAllBytes(config) : null;
            var settings = original == null ? new JsonObject() : ReadObject(original, "Claude Desktop 的语言配置");
            string? locale = settings["locale"]?.GetValue<string>();
            bool chinese = string.Equals(locale, Chinese, StringComparison.OrdinalIgnoreCase);
            string? reason = windowsMenus && shellMenus && !menus && catalog == null
                ? "此安装的 Claude Desktop 缺少 Windows 菜单使用的简体中文词库。当前版本暂不支持菜单汉化。"
                : null;
            Status StatusNow() => new(receipt != null, menus && chinese, menus, catalog != null, receipt?.Translated ?? 0,
                receipt is {Complete:false}, reason, assistAvailable, assistEnabled);
            if (action == "status") return StatusNow();
            if (action != "install" && action != "restore") throw new ArgumentException("未知的汉化操作。");
            if (action == "install" && assistAvailable) throw new InvalidOperationException("此版本的 Code 主界面使用独立词库，请在客户端汉化中启用中文标注。");
            if (action == "install" && receipt is {Complete:false}) throw new IOException("上次汉化尚未完成，请先恢复原语言。");
            if ((action == "restore" && receipt == null) || (action == "install" && receipt != null)) return StatusNow();
            if (isRunning()) throw new InvalidOperationException("请先完全退出 Claude Desktop，再回来重试。");
            if (action == "restore")
            {
                Restore(receipt!, catalog);
                return new(false, menus && string.Equals(ReadLocale(), Chinese, StringComparison.OrdinalIgnoreCase), menus, catalog != null, 0, false, reason, assistAvailable, assistEnabled);
            }
            if (!menus && catalog == null) throw new InvalidOperationException(reason ?? "此版本没有可用的简体中文资源。请更新 Claude Desktop 后重试。");
            if (original == null) throw new InvalidOperationException("请先通过 SafeCode 打开一次 Claude Desktop，完全退出后再来安装。");
            if (chinese && catalog == null) return StatusNow();

            byte[]? source = null, translated = null;
            int count = 0;
            if (catalog != null)
            {
                source = File.ReadAllBytes(catalog);
                translated = Translate(source, out count);
                if (count == 0)
                {
                    if (!menus || chinese) throw new InvalidOperationException("社区词库与此版本的界面不匹配，未安装。");
                    catalog = null;
                    source = translated = null;
                }
                else DesktopKeyAccess.WriteProfileFile(backupFile, source);
            }
            receipt = new(profile, menus && !chinese, settings.ContainsKey("locale"), locale, catalog,
                source == null ? null : Hash(source), translated == null ? null : Hash(translated), count, false);
            DesktopKeyAccess.WriteProfileFile(receiptFile, JsonSerializer.SerializeToUtf8Bytes(receipt));
            try
            {
                if (catalog != null) ReplaceIfUnchanged(catalog, source!, translated!);
                if (receipt.SetMenu)
                {
                    settings["locale"] = Chinese;
                    ReplaceIfUnchanged(config, original, JsonSerializer.SerializeToUtf8Bytes(settings, Pretty));
                    chinese = true;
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
            if (settings["locale"]?.GetValue<string>() == Chinese)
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

    private static bool HasNativeChinese(string directory)
    {
        if (File.Exists(Path.Combine(directory, Chinese + ".json"))) return true;
        return ArchiveHasCatalog(Path.Combine(directory, "app.asar"), ["resources", "i18n"], Chinese);
    }

    private static bool HasFrontendChinese(string directory)
    {
        string archive = Path.Combine(directory, "ion-dist.asar");
        return File.Exists(archive)
            ? ArchiveHasCatalog(archive, ["i18n"], Chinese)
            : File.Exists(Path.Combine(directory, "ion-dist", "i18n", Chinese + ".json"));
    }

    private static bool ArchiveHasCatalog(string path, string[] folders, string locale)
        => ReadArchiveCatalog(path, folders, locale, includeText: false, out _);

    private static bool ReadArchiveCatalog(string path, string[] folders, string locale, bool includeText, out byte[]? catalog)
    {
        catalog = null;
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
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("size", out var size) ||
                size.ValueKind != JsonValueKind.Number || !size.TryGetInt32(out int length) || length <= 0) return false;
            if (!includeText) return true;
            long start = headerSize + 8L;
            if (length > 16 * 1024 * 1024 || !item.TryGetProperty("offset",out var offset) ||
                offset.ValueKind != JsonValueKind.String || !long.TryParse(offset.GetString(),out long relative) ||
                relative < 0 || relative > file.Length - start - length) return false;
            file.Position = start + relative;
            catalog = reader.ReadBytes(length);
            return catalog.Length == length;
        }
        catch (JsonException) { return false; }
    }

    private void PrepareAssistSettings()
    {
        var archive = Path.Combine(resources!,"ion-dist.asar");
        var output = Path.Combine(stateDirectory,AssistSettingsCatalog);
        var stamp = Path.Combine(stateDirectory,"client-language-settings.version");
        var info = new FileInfo(archive);
        var version = typeof(ClaudeDesktopLanguage).Assembly.GetName().Version;
        string fingerprint = $"{version}/{info.Length}/{info.LastWriteTimeUtc.Ticks}";
        if (File.Exists(output) && File.Exists(stamp) && File.ReadAllText(stamp) == fingerprint) return;

        var labels = new Dictionary<string,string>(StringComparer.Ordinal);
        if (ReadArchiveCatalog(archive, ["i18n"], "en-US", includeText: true, out var bytes) && bytes != null)
        {
            var translations = LoadTranslations();
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, node) in ReadObject(bytes,"Claude Desktop 的英文词库"))
            {
                if (node is not JsonValue value || !value.TryGetValue<string>(out var english) ||
                    !translations.TryGetValue(key,out var chinese) || !PlainLabel(english) ||
                    !PlainLabel(chinese) || english == chinese || !chinese.Any(c => c is >= '\u3400' and <= '\u9fff')) continue;
                if (!labels.TryAdd(english,chinese) && labels[english] != chinese) ambiguous.Add(english);
            }
            foreach (var label in ambiguous) labels.Remove(label);
        }
        foreach (var (english,chinese) in SettingsAdditions) labels[english] = chinese;
        labels.Remove("settings.json");
        DesktopKeyAccess.WriteProfileFile(output,JsonSerializer.SerializeToUtf8Bytes(labels));
        DesktopKeyAccess.WriteProfileFile(stamp,System.Text.Encoding.UTF8.GetBytes(fingerprint));
    }

    private static bool PlainLabel(string text) =>
        text.Length is > 1 and <= 500 && !text.Any(c => c is '{' or '}' or '<' or '>' || char.IsControl(c));

    private static readonly Dictionary<string,string> SettingsAdditions = new(StringComparer.Ordinal)
    {
        ["Settings"] = "设置",
        ["Your setup"] = "个性化设置",
        ["Output style"] = "输出风格",
        ["How Claude structures its responses in new Code sessions."] = "设置 Claude 在新 Code 会话中的回复结构。",
        ["Local only"] = "仅限本机",
        ["Open settings.json"] = "打开",
        ["Your Claude Code settings on this computer, such as permissions, environment variables, and output style. The terminal uses them too. If there isn’t a file yet, opening it creates one."] =
            "本机 Claude Code 的权限、环境变量和输出风格等设置。终端也使用这些设置。若文件尚不存在，打开时会自动创建。",
        ["Branch prefix"] = "分支前缀",
        ["Added to the start of every branch name Claude creates."] = "添加到 Claude 创建的每个分支名称开头。",
        ["Default transcript view"] = "默认对话记录视图",
        ["How much detail new sessions show."] = "设置新会话显示的详细程度。",
        ["Normal"] = "普通",
        ["Thinking"] = "思考",
        ["Verbose"] = "详细",
        ["Code theme and font"] = "Code 主题与字体",
        ["Open Appearance"] = "打开外观设置",
        ["Change how code, diffs, and the terminal look."] = "调整代码、差异和终端的外观。",
        ["Dynamic workflows"] = "动态工作流",
        ["Let Claude run several agents at once on complex tasks. Uses your limit faster."] =
            "允许 Claude 并行使用多个代理完成复杂任务。这会更快消耗额度。",
        ["Prompt suggestions"] = "提示词建议",
        ["Suggest a next prompt after Claude replies. Adds a little to your usage. Applies to new sessions. Suggestions stay hidden while Claude’s summary and next steps are still being generated."] =
            "Claude 回复后推荐下一条提示词，会少量增加用量。适用于新会话，生成摘要和后续步骤期间会隐藏建议。",
        ["Desktop app"] = "桌面应用",
        ["Import & export"] = "导入与导出",
        ["Developer"] = "开发者"
    };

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
