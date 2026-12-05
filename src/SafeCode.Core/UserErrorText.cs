using System.Net.Http;
using System.Text.RegularExpressions;

namespace SafeCode.Core;

public static class UserErrorText
{
    private const string Default = "操作未完成，请重试。若再次出现，请通过「更新与反馈」提交问题。";
    private static readonly Regex EnglishFailure = new(
        @"\b(?:[\w.]*(?:Exception|Error):|Traceback\b|at System\.|(?:[A-Za-z]+ ){2,}[a-z]{2,}\b)");
    private static readonly Regex IssueId = new(@"(?:^|\n)问题编号[：:]\s*([a-fA-F0-9-]{36})\s*$");

    public static string Describe(Exception error)
    {
        var hint = error switch
        {
            TimeoutException => "等待响应超时，请检查连接后重试。",
            OperationCanceledException => "操作已取消或等待超时，请确认当前状态后重试。",
            UnauthorizedAccessException => "访问被拒绝，请检查当前账号的权限。",
            FileNotFoundException or DirectoryNotFoundException => "找不到所需的文件或目录，请检查路径后重试。",
            HttpRequestException {StatusCode: {} status} => $"服务请求失败（HTTP {(int)status}），请检查连接和服务状态。",
            HttpRequestException => "无法连接服务，请检查网络后重试。",
            System.Text.Json.JsonException => "数据格式无效，请检查配置或更新客户端后重试。",
            ObjectDisposedException => "连接或窗口已经关闭，请重新打开后重试。",
            _ => Default
        };
        return Format(error.Message, hint);
    }

    public static string Format(string message, string fallback = Default)
    {
        var issue = IssueId.Match(message);
        var detail = (issue.Success ? message[..issue.Index] : message).Trim();
        var translated = detail switch
        {
            _ when detail.Contains("is_relative_to", StringComparison.Ordinal) => "服务器上的 Python 不支持当前部署脚本的路径检查，请更新 SafeCode 后重新部署此步骤。",
            _ when detail.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) => "磁盘空间不足，请清理空间后重试。",
            _ when detail.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) => "访问被拒绝，请检查账号和文件权限。",
            _ when detail.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) => "连接被拒绝，请检查服务是否运行以及端口是否正确。",
            _ when detail.Contains("timed out", StringComparison.OrdinalIgnoreCase) => "等待响应超时，请检查连接后重试。",
            _ when detail.Contains("Cannot access a disposed object", StringComparison.OrdinalIgnoreCase) => "连接或窗口已经关闭，请重新打开后重试。",
            _ when Regex.IsMatch(detail, @"[\u3400-\u9fff]") && !EnglishFailure.IsMatch(detail) => detail,
            _ => fallback
        };
        return issue.Success ? translated + "\n问题编号：" + issue.Groups[1].Value : translated;
    }
}
