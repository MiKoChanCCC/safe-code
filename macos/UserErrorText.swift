import Foundation

// AppKit surfaces can receive an NSError directly, without going through the web view.
func userErrorText(_ message: String) -> String {
    let parts = message.components(separatedBy: "\n问题编号：")
    let detail = parts[0]
    let id = parts.count == 2 && UUID(uuidString: parts[1]) != nil ? "\n问题编号：" + parts[1] : ""
    let known = [
        ("is_relative_to", "服务器上的 Python 不支持当前部署脚本的路径检查，请更新 SafeCode 后重试。"),
        ("permission denied", "访问被拒绝，请检查当前账号的权限。"),
        ("timed out", "等待响应超时，请检查连接后重试。"),
        ("no space left on device", "磁盘空间不足，请清理空间后重试。")
    ]
    for (marker, hint) in known where detail.localizedCaseInsensitiveContains(marker) {
        return hint + id
    }
    if detail.range(of: #"[\p{Han}]"#, options: .regularExpression) != nil,
       detail.range(of: #"Traceback|\w+(?:Error|Exception):|(?:[A-Za-z]+ ){2,}[a-z]{2,}\b"#, options: .regularExpression) == nil {
        return detail + id
    }
    return "操作未完成，请重试。若再次出现，请通过「更新与反馈」提交问题。" + id
}
