"""SafeCode MCP proxy (VPS side).

Stdio MCP server registered in the CloudCLI project .mcp.json. Forwards
tools/list and tools/call over the authenticated SafeCode control channel to a
local bridge, which invokes the user's opted-in local MCP servers. Local MCP
credentials stay on the client; only tool I/O crosses, via the VPS model loop.
"""
import json

PREFIX = 'mcp__local__'
CALL_TIMEOUT = 60


def prefixed(server, tool):
    return PREFIX + server + '__' + tool


def parse_prefixed(name):
    if not isinstance(name, str) or not name.startswith(PREFIX):
        return None
    rest = name[len(PREFIX):]
    server, sep, tool = rest.partition('__')
    if not sep or not server or not tool:
        return None
    return server, tool


def filter_servers(offered, allowed):
    allowed = set(allowed or [])
    return [s for s in offered if isinstance(s, str) and s in allowed]


class McpProxy:
    """Protocol core; transport is injected so it is unit-testable."""

    def __init__(self, transport, allowed):
        self.transport = transport
        self.allowed = list(allowed or [])

    def list_tools(self):
        servers = filter_servers(self.transport.servers(), self.allowed)
        tools = []
        for server in servers:
            for tool in self.transport.tools(server):
                name = tool.get('name')
                if isinstance(name, str):
                    tools.append({**tool, 'name': prefixed(server, name)})
        return tools

    def call_tool(self, name, arguments):
        parsed = parse_prefixed(name)
        if parsed is None:
            return {'isError': True, 'content': [{'type': 'text', 'text': 'unknown proxied tool'}]}
        server, tool = parsed
        if server not in self.allowed:
            return {'isError': True, 'content': [{'type': 'text', 'text': 'server not opted in'}]}
        try:
            return self.transport.call(server, tool, arguments, timeout=CALL_TIMEOUT)
        except TimeoutError:
            return {'isError': True, 'content': [{'type': 'text', 'text': 'local MCP call timed out'}]}
        except (OSError, ValueError):
            return {'isError': True, 'content': [{'type': 'text', 'text': 'local bridge unavailable'}]}


def serve(stdin, stdout, proxy):
    """Minimal stdio JSON-RPC loop for the MCP proxy server entrypoint."""
    for line in stdin:
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
        except ValueError:
            continue
        rid, method = req.get('id'), req.get('method')
        if method == 'initialize':
            result = {'protocolVersion': '2024-11-05', 'capabilities': {'tools': {}},
                      'serverInfo': {'name': 'safecode-mcp-proxy', 'version': '1'}}
        elif method == 'tools/list':
            result = {'tools': proxy.list_tools()}
        elif method == 'tools/call':
            params = req.get('params') or {}
            result = proxy.call_tool(params.get('name'), params.get('arguments') or {})
        elif rid is None:
            continue
        elif method == 'ping':
            result = {}
        else:
            stdout.write(json.dumps({'jsonrpc': '2.0', 'id': rid,
                                     'error': {'code': -32601, 'message': 'method not found'}}) + '\n')
            stdout.flush()
            continue
        if rid is not None:
            stdout.write(json.dumps({'jsonrpc': '2.0', 'id': rid, 'result': result}) + '\n')
            stdout.flush()


def main(argv=None):
    import sys
    argv = list(sys.argv[1:] if argv is None else argv)
    servers = []
    if '--servers' in argv:
        servers = [s for s in argv[argv.index('--servers') + 1].split(',') if s]
    raise SystemExit('transport pending real-VPS verification')