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
            Check(installed.Managed && installed.Translated == 1 && installed.ChineseMenus);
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

            var menuOnly = language.Run("install", () => false);
            Check(menuOnly.ChineseMenus && menuOnly.Translated == 0 && File.ReadAllText(path).Contains("fromUpdate"));
            language.Run("restore", () => false);
            Check((string?)Settings()["locale"] == "ja-JP");

            File.WriteAllBytes(Path.Combine(resources, "ion-dist.asar"), [1]);
            File.WriteAllText(config, """{"other":1}""");
            var registered = new ClaudeDesktopLanguage(profile, state, resources, allowLooseCatalog:false, windowsMenus:true);
            var before = File.ReadAllBytes(config);
            var unsupported = registered.Run("status", () => false);
            Check(!unsupported.MenuAvailable && !unsupported.ChineseMenus && unsupported.UnavailableReason != null);
            try { registered.Run("install", () => false); throw new Exception("缺少 Windows 菜单词库却允许安装。"); }
            catch (InvalidOperationException) { }
            Check(File.ReadAllBytes(config).AsSpan().SequenceEqual(before) && !registered.Run("status", () => false).Managed);
            var protectedState = language.Run("install", () => false);
            Check(protectedState.Translated == 0 && !protectedState.CatalogAvailable && protectedState.ChineseMenus);
            registered.Run("restore", () => false);
            Check(!Settings().ContainsKey("locale") && (int?)Settings()["other"] == 1);
            File.WriteAllText(config, """{"locale":"zh-Hans"}""");
            Check(!language.Run("install", () => false).Managed);
            File.WriteAllText(config, "invalid");
            try { language.Run("install", () => false); throw new Exception("损坏的语言配置被覆盖。"); }
            catch (Exception e) when (e is IOException or JsonException) { }
            Check(File.ReadAllText(config) == "invalid");

            // A sealed Code UI can have an English-only catalog alongside translated native menus.
            string archive = Path.Combine(resources, "ion-dist.asar");
            byte[] english = Encoding.UTF8.GetBytes("""{"D3idYvSLF9":"Settings","notTranslated":"Unmatched sample"}""");
            byte[] header = Encoding.UTF8.GetBytes(
                "{\"files\":{\"i18n\":{\"files\":{\"en-US.json\":{\"offset\":\"0\",\"size\":" + english.Length + "}}}}}");
            using (var writer = new BinaryWriter(File.Create(archive)))
            {
                writer.Write(4); writer.Write(header.Length + 8); writer.Write(header.Length + 4);
                writer.Write(header.Length); writer.Write(header); writer.Write(english);
            }
            var untouched = File.ReadAllBytes(archive);
            foreach (var host in new[] {language, registered})
            {
                Check(host.Run("status", () => true) is { AssistAvailable: true, AssistEnabled: false, Managed: false });
                Check(host.Run("assist-on", () => true).AssistEnabled);
                var settingsLabels = JsonNode.Parse(File.ReadAllBytes(Path.Combine(state,ClaudeDesktopLanguage.AssistSettingsCatalog)))!;
                Check((string?)settingsLabels["Settings"] == "设置" && (string?)settingsLabels["Your setup"] == "个性化设置");
                Check(host.Run("status", () => true).AssistEnabled && File.ReadAllText(config) == "invalid");
                Check(!host.Run("assist-off", () => true).AssistEnabled);
            }
            Check(File.ReadAllBytes(archive).AsSpan().SequenceEqual(untouched));
        }
        finally { root.Delete(recursive:true); }
    }
}
