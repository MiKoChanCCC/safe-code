"""Read Claude subscription windows without sending a model request."""

from datetime import datetime
import errno
import fcntl
import json
import os
from pathlib import Path
import pty
import re
import selectors
import signal
import struct
import subprocess
import tempfile
import termios
import time


WINDOW_NAMES = {
    'current session': 'five_hour',
    'current week (all models)': 'seven_day',
    'current week': 'seven_day',
}
PLUGIN_WINDOWS = {'session': 'five_hour', 'weekly_all': 'seven_day'}
PLUGIN_SOURCE = 'cloudcli_plugin'
NON_SUBSCRIPTION_ENV = (
    'ANTHROPIC_API_KEY', 'ANTHROPIC_AUTH_TOKEN', 'ANTHROPIC_BASE_URL',
    'CLAUDE_CODE_USE_BEDROCK', 'CLAUDE_CODE_USE_VERTEX', 'CLAUDE_CODE_USE_FOUNDRY',
)
ESCAPES = re.compile(r'\x1b(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\)|[()][A-Za-z0-9]|[@-_])')
COLUMNS = re.compile(r'\x1b\[[0-9]*[CG]')
USED = re.compile(r'(?<![\d.])(\d{1,3}(?:\.\d+)?)\s*%\s*(used|remaining|left)\b', re.IGNORECASE)
PROMPT = re.compile(r'(?m)^\s*[❯›]\s*(?:Try [^\n]*|Ask [^\n]*|Type [^\n]*)?$')
USAGE_COMMAND = re.compile(r'(?im)^[ \t]*(?:[❯›][ \t]*)?/usage[ \t]+(?:[–-][ \t]*)?(?:show|display|view|check)\b')
TRUST_YES = re.compile(r'(?im)^[ \t]*[❯›][ \t]*(?:1\.[ \t]*)?Yes,[ \t]+I trust this folder[ \t]*$')
TRUST_NO = re.compile(r'(?im)^[ \t]*[❯›][ \t]*(?:2\.[ \t]*)?No,[ \t]+exit[ \t]*\n[ \t]*Yes,[ \t]+I trust this folder[ \t]*$')
TRUST_OPTION = re.compile(r'(?:[❯›]\s*)?(?:[12]\.\s*)?(?:No,\s+exit|Yes,\s+I trust this folder)', re.IGNORECASE)



class UsageUnavailable(ValueError):
    pass


class PluginUsageUnavailable(UsageUnavailable):
    def __init__(self, code, message, keep_previous=False):
        super().__init__(message)
        self.code = code
        self.keep_previous = keep_previous


def plugin_subscription(web_request):
    # Use the authenticated CloudCLI loopback proxy. Keep Claude credentials and
    # transcript access inside the plugin's own process.
    from desktop_gateway import CloudCliError, CloudCliWebAuthorizationError

    if any(os.environ.get(name) for name in NON_SUBSCRIPTION_ENV):
        raise PluginUsageUnavailable('claude_usage_api_auth', '当前 Claude Code 使用 API 或第三方认证，无法查询订阅额度。')
    try:
        registry = web_request('GET', '/api/plugins', timeout=4)
        plugins = registry.get('plugins') if isinstance(registry, dict) else None
        if not isinstance(plugins, list):
            raise PluginUsageUnavailable('claude_usage_unavailable', 'CloudCLI 未返回插件列表，请检查 CloudCLI 版本。')
        plugin = next((p for p in plugins if isinstance(p, dict) and p.get('name') == 'claude-usage'), None)
        if plugin is None:
            raise PluginUsageUnavailable('claude_usage_plugin_missing', '请在 CloudCLI 中安装 Claude Usage 插件。')
        if plugin.get('enabled') is False:
            raise PluginUsageUnavailable('claude_usage_plugin_disabled', '请在 CloudCLI 中启用 Claude Usage 插件。')
        try:
            value = web_request('GET', '/api/plugins/claude-usage/rpc/live', timeout=12, response_limit=65536)
        except CloudCliWebAuthorizationError:
            # CloudCLI just accepted the same web identity for the registry.
            # The proxy also passes the plugin's subscription-credential 401 through.
            raise PluginUsageUnavailable('claude_usage_claude_authorization', 'Claude Usage 无法验证订阅授权，请在 VPS 的 Claude Code 中重新登录后刷新。') from None
    except CloudCliWebAuthorizationError:
        raise PluginUsageUnavailable('claude_usage_web_authorization', '请在网关设置中重新授权 CloudCLI 网页账户，再查询 Claude 用量。') from None
    except CloudCliError as error:
        if error.status == 429:
            raise PluginUsageUnavailable('claude_usage_rate_limited', 'Claude 用量查询暂时受限，请稍后刷新。', keep_previous=True) from None
        raise PluginUsageUnavailable('claude_usage_unavailable', 'Claude Usage 插件暂未返回额度，请确认 Claude Code 已登录订阅账户后重试。', keep_previous=True) from None

    if not isinstance(value, dict):
        raise PluginUsageUnavailable('claude_usage_invalid_sample', 'Claude Usage 插件返回的额度格式不兼容，请更新插件。')
    if value.get('notice') and not value.get('limits'):
        raise PluginUsageUnavailable('claude_usage_login_unsupported', '当前 Claude Code 登录方式无法通过插件查询额度，请确认已登录 Claude 订阅账户。')
    fetched_at = value.get('fetchedAt')
    limits = value.get('limits')
    if type(fetched_at) is not int or not 0 < fetched_at <= (time.time() + 60) * 1000 or not isinstance(limits, list):
        raise PluginUsageUnavailable('claude_usage_invalid_sample', 'Claude Usage 插件返回的额度格式不兼容，请更新插件。')
    windows = {}
    for limit in limits:
        if not isinstance(limit, dict) or not isinstance(limit.get('kind'), str):
            continue
        name = PLUGIN_WINDOWS.get(limit['kind'])
        used = limit.get('percent')
        if name is None or name in windows or type(used) not in (int, float) or not 0 <= used <= 100:
            continue
        window = {'used': used}
        reset = limit.get('resetsAt')
        if isinstance(reset, str):
            try:
                parsed = datetime.fromisoformat(reset[:-1] + '+00:00' if reset.endswith('Z') else reset)
                if parsed.tzinfo is not None:
                    window['resets_at'] = int(parsed.timestamp())
            except (ValueError, OverflowError, OSError):
                pass
        windows[name] = window
    if not windows:
        raise PluginUsageUnavailable('claude_usage_no_windows', 'Claude Usage 插件未返回订阅额度，请确认 Claude Code 已登录订阅账户。')
    stale = value.get('stale') is True
    result = {'state': 'stale' if stale else 'available', 'source': PLUGIN_SOURCE,
              'windows': windows, 'sampled_at': fetched_at // 1000}
    if stale:
        result['reason'] = 'Claude Usage 暂未刷新，正在显示上次查询的额度。'
    return result


def terminal_text(text):
    return ESCAPES.sub('', COLUMNS.sub(' ', text)).replace('\r\r\n', '\n').replace('\r\n', '\n').replace('\r', '\n')


def usage_windows(text):
    """Keep only aggregate plan windows and percentages."""
    windows, window = {}, None
    for line in terminal_text(text).splitlines():
        label = line.strip(' │┃#*\t').rstrip(':').casefold()
        if label in WINDOW_NAMES:
            window = WINDOW_NAMES[label]
        elif label.startswith(('current ', 'extra usage', 'usage credits')):
            window = None
        if window and (match := USED.search(line)):
            percent = float(match[1])
            if 0 <= percent <= 100:
                used = percent if match[2].casefold() == 'used' else 100 - percent
                windows[window] = {'used': used}
            window = None
    return windows


def read_subscription(timeout=12):
    if any(os.environ.get(name) for name in NON_SUBSCRIPTION_ENV):
        raise UsageUnavailable('当前 Claude Code 使用 API 或第三方认证。')
    cli = Path.home()/'.local/bin/claude'
    if not os.access(cli, os.X_OK):
        raise UsageUnavailable('VPS 工作账户尚未安装 Claude Code。')

    deadline = time.monotonic() + timeout
    env = {**os.environ, 'TERM': 'xterm-256color', 'LANG': 'C.UTF-8', 'DISABLE_AUTOUPDATER': '1'}
    env['PATH'] = str(cli.parent) + ':/opt/safe-code/node/bin:' + env.get('PATH', '/usr/bin:/bin')
    with tempfile.TemporaryDirectory(prefix='safe-code-usage-') as workspace:
        auth = subprocess.run([str(cli), 'auth', 'status', '--json'], cwd=workspace, env=env,
                              capture_output=True, timeout=min(timeout, 4), check=False)
        try:
            account = json.loads(auth.stdout)
        except ValueError:
            account = {}
        if auth.returncode or not isinstance(account, dict) or account.get('loggedIn') is not True:
            raise UsageUnavailable('请先在 VPS 工作账户的 Claude Code 中登录订阅账户。')
        if account.get('authMethod') != 'claude.ai' and not (
            account.get('apiProvider') == 'firstParty' and account.get('subscriptionType')
        ):
            raise UsageUnavailable('VPS 工作账户未使用 Claude 订阅登录。')

        command = [str(cli), '--safe-mode', '--setting-sources', '', '--tools', '',
                   '--strict-mcp-config', '--permission-mode', 'dontAsk']
        master, slave = pty.openpty()
        try:
            try:
                fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack('HHHH', 40, 120, 0, 0))
                child = subprocess.Popen(command, cwd=workspace, env=env, stdin=slave, stdout=slave,
                                         stderr=slave, start_new_session=True)
            finally:
                os.close(slave)
            try:
                return query_usage(master, deadline, str(Path(workspace).resolve()))
            finally:
                if child.poll() is None:
                    try:
                        os.killpg(child.pid, signal.SIGTERM)
                        child.wait(timeout=0.5)
                    except ProcessLookupError:
                        pass
                    except subprocess.TimeoutExpired:
                        try:
                            os.killpg(child.pid, signal.SIGKILL)
                        except ProcessLookupError:
                            pass
                        child.wait()
        finally:
            os.close(master)


def query_usage(terminal, deadline, workspace):
    phase = 'startup'
    output = b''
    trust_confirmations = 0
    selecting_trust = False
    workspace_line = re.compile(r'(?m)^[ \t]*' + re.escape(workspace) + r'[ \t]*$')
    with selectors.DefaultSelector() as selector:
        selector.register(terminal, selectors.EVENT_READ)
        while time.monotonic() < deadline and selector.select(max(0, deadline - time.monotonic())):
            try:
                chunk = os.read(terminal, 65536)
            except OSError as error:
                if error.errno != errno.EIO:
                    raise
                break
            if not chunk:
                break
            if b'\x1b[6n' in chunk:
                os.write(terminal, b'\x1b[1;1R')
            output = (output + chunk)[-128*1024:]
            text = terminal_text(output.decode('utf-8', errors='replace'))
            if phase == 'startup':
                # After selecting the private temporary folder the CLI can repaint only
                # the menu. A different path or any unrelated text requires fresh verification.
                redraw = (selecting_trust or trust_confirmations > 0) and all(
                    TRUST_OPTION.fullmatch(line.strip()) for line in text.splitlines() if line.strip())
                verified = trust_confirmations < 2 and (workspace_line.search(text.rsplit('Accessing workspace:', 1)[-1]) or redraw)
                if verified and TRUST_YES.search(text):
                    # The CLI is in the fresh empty directory created only for this query.
                    if selecting_trust:
                        time.sleep(0.12)
                    os.write(terminal, b'\r')
                    trust_confirmations += 1
                    selecting_trust, output = False, b''
                elif verified and not selecting_trust and TRUST_NO.search(text):
                    os.write(terminal, b'\x1b[B')
                    selecting_trust, output = True, b''
                elif PROMPT.search(text):
                    os.write(terminal, b'/usage')
                    phase, output = 'preview', b''
            elif phase == 'preview' and USAGE_COMMAND.search(text):
                # Enter is sent only after Claude Code shows the registered slash command.
                os.write(terminal, b'\r')
                phase, output = 'usage', b''
            elif phase == 'usage':
                windows = usage_windows(text)
                if len(windows) == 2:
                    return windows
    if phase == 'usage' and (windows := usage_windows(output.decode('utf-8', errors='replace'))):
        return windows
    if phase == 'startup':
        text = terminal_text(output.decode('utf-8', errors='replace'))
        if re.search(r'\b(?:ENOSPC|no space left on device)\b', text, re.I):
            raise UsageUnavailable('VPS 磁盘空间不足，Claude Code 无法启动用量查询。')
        raise UsageUnavailable('订阅已登录，但 Claude Code 未在限时内显示提示符。请在 VPS 终端启动 Claude Code，检查启动提示后运行 /usage。')
    if phase == 'preview':
        raise UsageUnavailable('Claude Code 未显示内置 /usage 命令。请检查 VPS 上的 Claude Code 版本。')
    raise UsageUnavailable('Claude Code /usage 未返回订阅额度，请稍后手动刷新。')


if __name__ == '__main__':
    try:
        windows = read_subscription()
        print(json.dumps({'state': 'available', 'windows': windows, 'sampled_at': int(time.time())}))
    except UsageUnavailable as error:
        print(json.dumps({'state': 'unavailable', 'windows': {}, 'reason': str(error)}))
    except (OSError, subprocess.SubprocessError) as error:
        reason = ('VPS 磁盘空间不足，Claude Code 无法启动用量查询。'
                  if isinstance(error, OSError) and error.errno == errno.ENOSPC
                  else 'VPS 上的 Claude Code 用量查询未完成。')
        print(json.dumps({'state': 'unavailable', 'windows': {}, 'reason': reason}))
