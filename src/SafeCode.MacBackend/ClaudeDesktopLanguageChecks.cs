using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SafeCode.Desktop;

internal static class ClaudeDesktopLanguageChecks
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("sc-language-");
        try
        {
            var profile = root.CreateSubdirectory("Claude-3p").FullName;
            var state = root.CreateSubdirectory("SafeCode").FullName;
            var resources = root.CreateSubdirectory("resources").FullName;
            File.WriteAllText(Path.Combine(resources, "zh-Hans.json"), "{}");
            var folder = Directory.CreateDirectory(Path.Combine(resources, "ion-dist", "i18n")).FullName;
            var path = Path.Combine(folder, "en-US.json");
            var original = Encoding.UTF8.GetBytes("""{ "D3idYvSLF9": "Settings", "47FYwba+bI": "Cancel {item}", "untouched": "Example" }""");
            var config = Path.Combine(profile, "config.json");
            File.WriteAllText(config, """{"locale":"fr-FR","device":{"name":"before"}}""");
            File.WriteAllBytes(path, original);
            var language = new ClaudeDesktopLanguage(profile, state, resources, allowLooseCatalog:true);
            void Check(bool passed) { if (!passed) throw new Exception("Claude Desktop 语言安装或恢复回归。"); }
            JsonObject Settings() => JsonNode.Parse(File.ReadAllBytes(config))!.AsObject();
            Check(language.Run("status", () => true).CatalogAvailable);
            try { language.Run("install", () => true); throw new Exception("客户端运行中仍然开始汉化。"); }
            catch (InvalidOperationException) { }
            Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(original));
            var installed = language.Run("install", () => false);
            Check(installed.Managed && installed.Translated == 1 && (string?)Settings()["locale"] == "zh-Hans");
            Check(language.Run("install", () => false) == installed);
            var translated = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
            Check((string?)translated["D3idYvSLF9"] == "设置" && (string?)translated["47FYwba+bI"] == "Cancel {item}");
            var changed = Settings(); changed["device"]!["name"] = "during";
            File.WriteAllText(config, changed.ToJsonString());
            Check(!language.Run("restore", () => false).Managed);
            Check((string?)Settings()["locale"] == "fr-FR" && (string?)Settings()["device"]?["name"] == "during");
            Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(original));

            language.Run("install", () => false);
            File.WriteAllText(path, """{"fromUpdate":"New"}""");
            File.WriteAllText(config, """{"locale":"ja-JP"}""");
            language.Run("restore", () => false);
            Check((string?)Settings()["locale"] == "ja-JP" && File.ReadAllText(path).Contains("fromUpdate"));

            try { language.Run("install", () => false); throw new Exception("不匹配的词库被安装为简体中文。"); }
            catch (InvalidOperationException) { }
            Check((string?)Settings()["locale"] == "ja-JP" && File.ReadAllText(path).Contains("fromUpdate"));

            string archive = Path.Combine(resources, "ion-dist.asar");
            void WriteArchive(string locale)
            {
                byte[] content = """{"D3idYvSLF9":"Settings"}"""u8.ToArray();
                var index = new { files = new { i18n = new { files = new Dictionary<string,object>{
                    [locale+".json"] = new { offset = "0", size = content.Length }
                } } } };
                byte[] header = JsonSerializer.SerializeToUtf8Bytes(index);
                using var writer = new BinaryWriter(File.Create(archive));
                writer.Write(4); writer.Write(header.Length + 8); writer.Write(header.Length + 4);
                writer.Write(header.Length); writer.Write(header); writer.Write(content);
            }
            WriteArchive("en-US");
            var untouched = File.ReadAllBytes(archive);
            File.WriteAllText(config, """{"locale":"zh-Hans","other":1}""");
            var registered = new ClaudeDesktopLanguage(profile, state, resources, allowLooseCatalog:false, windowsMenus:true);
            var before = File.ReadAllBytes(config);
            foreach (var host in new[] {language, registered})
            {
                var status = host.Run("status", () => true);
                Check(status is { NativeAvailable:false, NativeSelected:false, CatalogAvailable:false, Managed:false } &&
                    status.UnavailableReason?.Contains("Code 主界面") == true);
                try { host.Run("install", () => false); throw new Exception("只找到菜单词库仍然允许安装。"); }
                catch (InvalidOperationException) { }
                Check(File.ReadAllBytes(config).AsSpan().SequenceEqual(before));
            }
            // Recover a prior release's menu-only receipt even on a newer signed install.
            File.WriteAllBytes(Path.Combine(state,"client-language.json"),JsonSerializer.SerializeToUtf8Bytes(
                new { Profile = profile, SetMenu = true, HadLocale = true, PreviousLocale = "fr-FR", Complete = true }));
            Check(!registered.Run("restore", () => false).Managed);
            Check((string?)Settings()["locale"] == "fr-FR" && (int?)Settings()["other"] == 1);
            Check(File.ReadAllBytes(archive).AsSpan().SequenceEqual(untouched));

            WriteArchive("zh-CN");
            File.WriteAllText(Path.Combine(resources,"zh-CN.json"), "{}");
            var official = registered.Run("install", () => false);
            Check(official is { NativeAvailable:true, NativeSelected:true, Managed:true, CatalogAvailable:false } &&
                (string?)Settings()["locale"] == "zh-CN");
            Check(!registered.Run("restore", () => false).Managed && (string?)Settings()["locale"] == "fr-FR");
            File.WriteAllText(config, "invalid");
            try { registered.Run("install", () => false); throw new Exception("损坏的语言配置被覆盖。"); }
            catch (IOException) { }
            Check(File.ReadAllText(config) == "invalid");
        }
        finally { root.Delete(recursive:true); }
    }
}
