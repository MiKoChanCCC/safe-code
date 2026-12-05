'use strict';

// Only pass failure text to this function. User content and protocol fields are opaque.
function userErrorText(error, fallback = '操作未完成，请重试。若再次出现，请通过「更新与反馈」提交问题。') {
  const raw = String(error?.message ?? error ?? '').trim();
  const issue = /(?:^|\n)问题编号[：:]\s*([a-f\d-]{36})\s*$/i.exec(raw);
  const detail = issue ? raw.slice(0, issue.index).trim() : raw;
  const hints = [
    [/is_relative_to/, '服务器上的 Python 不支持当前部署脚本的路径检查，请更新 SafeCode 后重新部署此步骤。'],
    [/no space left on device|disk (?:is )?full/i, '磁盘空间不足，请清理空间后重试。'],
    [/permission denied|access (?:is )?denied|unauthorizedaccess/i, '访问被拒绝，请检查账号和文件权限。'],
    [/no such file or directory|file not found/i, '找不到所需的文件或目录，请检查路径后重试。'],
    [/timed? ?out|timeout(?:error|exception)/i, '等待响应超时，请检查连接后重试。'],
    [/connection refused/i, '连接被拒绝，请检查服务状态和端口。'],
    [/failed to fetch|load failed|networkerror|connection (?:reset|lost)/i, '网络连接已中断，请检查连接后重试。'],
    [/disposed object/i, '连接或窗口已经关闭，请重新打开后重试。']
  ];
  const hint = hints.find(([pattern]) => pattern.test(detail));
  const foreign = /\b(?:[\w.]*(?:Exception|Error):|Traceback\b|(?:[A-Za-z]+ ){2,}[a-z]{2,}\b)/;
  const status = /\bHTTP\s+([45]\d\d)\b/i.exec(detail);
  const text = hint?.[1] ?? (/[\u3400-\u9fff]/.test(detail) && !foreign.test(detail) ? detail
    : status ? '服务请求失败（HTTP ' + status[1] + '），请检查网关状态。' : fallback);
  return issue ? text + '\n问题编号：' + issue[1] : text;
}
