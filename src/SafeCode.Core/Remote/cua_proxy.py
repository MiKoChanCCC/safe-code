"""SafeCode CUA proxy core (VPS side) + local-helper protocol.

Testable core: permission gating (opt-in + per-session grant + kill switch),
screenshot metadata stripping (EXIF/GPS), bounded timeout and rate limit.
Actual GUI injection lives in the local helper (real-machine, unverified).
"""
import struct
import time

ALLOWED_TOOLS = ('screenshot', 'click', 'type', 'scroll')
CALL_TIMEOUT = 30
RATE_LIMIT_PER_MIN = 60


def strip_png_metadata(data):
    if data[:8] != b'\x89PNG\r\n\x1a\n':
        return data
    out = bytearray(data[:8])
    i = 8
    drop = {b'eXIf', b'tEXt', b'iTXt', b'zTXt'}
    while i + 8 <= len(data):
        length = struct.unpack('>I', data[i:i+4])[0]
        ctype = data[i+4:i+8]
        end = i + 12 + length
        if ctype not in drop:
            out += data[i:end]
        i = end
    return bytes(out)


def strip_jpeg_exif(data):
    if data[:2] != b'\xff\xd8':
        return data
    out = bytearray(data[:2])
    i = 2
    while i + 4 <= len(data):
        if data[i] != 0xFF:
            break
        marker = data[i+1]
        if marker in (0xD8, 0x01) or 0xD0 <= marker <= 0xD7:
            out += data[i:i+2]
            i += 2
            continue
        if marker == 0xDA:
            out += data[i:]
            break
        length = struct.unpack('>H', data[i+2:i+4])[0]
        end = i + 2 + length
        if marker == 0xE1 and data[i+4:i+10] == b'Exif\x00\x00':
            i = end
            continue
        out += data[i:end]
        i = end
    return bytes(out)


class CuaGate:
    def __init__(self, enabled=False, granted=False, killed=False):
        self.enabled = enabled
        self.granted = granted
        self.killed = killed
        self._calls = []

    def check(self, tool, now=None):
        now = time.monotonic() if now is None else now
        if not self.enabled or self.killed or not self.granted:
            return 'denied'
        if tool not in ALLOWED_TOOLS:
            return 'unknown_tool'
        self._calls = [t for t in self._calls if now - t < 60]
        if len(self._calls) >= RATE_LIMIT_PER_MIN:
            return 'rate_limited'
        self._calls.append(now)
        return 'ok'