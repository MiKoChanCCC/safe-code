"""HTTPS showcase and owner console, run by the VPS workspace account."""
import argparse
from collections import OrderedDict
from http.cookies import SimpleCookie, CookieError
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import ipaddress
import json
import mimetypes
import os
from pathlib import Path
import socket
import sqlite3
import ssl
import sys
from threading import BoundedSemaphore, Lock
import time
from urllib.parse import urlsplit
import zipfile

sys.path.insert(0,'/opt/safe-code/desktop-api')
from gateway_directory import DirectoryError
from store import Store, Problem, digest

COOKIE = '__Host-SafeCodeSite'
ADMIN_PATH = '/site/admin/'


class WebsiteTLS:
    def __init__(self, path):
        self.path, self.lock = path, Lock()
        self.identity, self.context = None, None
        self.current()

    def current(self):
        with self.lock:
            # Renewal publishes one key/chain file with an atomic rename. In-flight requests keep their context.
            with self.path.open('rb') as stream:
                info = os.fstat(stream.fileno())
                identity = (info.st_dev,info.st_ino,info.st_mtime_ns)
                if identity != self.identity:
                    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
                    context.minimum_version = ssl.TLSVersion.TLSv1_2
                    context.load_cert_chain(self.path)
                    self.context, self.identity = context, identity
            return self.context


class Site(ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, address, store, assets, enabled, tls):
        self.store, self.assets, self.enabled, self.tls = store, assets, enabled, tls
        self.attempts = OrderedDict()
        self.guard = Lock()
        self.slots = BoundedSemaphore(40)
        self.password_slots = BoundedSemaphore(3)
        if ipaddress.ip_address(address[0]).version==6:
            self.address_family=socket.AF_INET6
        super().__init__(address, Handler)

    def process_request(self, request, address):
        if not self.slots.acquire(False):
            self.shutdown_request(request)
            return
        try:
            super().process_request(request,address)
        except BaseException:
            self.slots.release()
            raise

    def process_request_thread(self, request, address):
        try:
            request.settimeout(12)
            with self.tls.current().wrap_socket(request,server_side=True) as connection:
                self.finish_request(connection,address)
        except (OSError,ssl.SSLError):
            pass
        finally:
            self.shutdown_request(request)
            self.slots.release()

    def limit(self, key, maximum, interval):
        now = time.monotonic()
        with self.guard:
            count, start = self.attempts.pop(key,(0,now))
            if now-start>=interval:
                count,start=0,now
            self.attempts[key]=(count+1,start)
            if len(self.attempts)>8192:
                self.attempts.popitem(last=False)
        if count>=maximum:
            raise Problem(429,'操作过于频繁，请稍后再试。')


class Handler(BaseHTTPRequestHandler):
    server_version = 'SafeCode'
    def log_message(self, *_):
        pass  # A request may contain owner setup or redemption credentials.

    def send(self, status, data, mime='application/json; charset=utf-8', cookie=None):
        if not isinstance(data,bytes):
            data=json.dumps(data,ensure_ascii=False).encode()
        self.send_response(status)
        self.send_header('Content-Type',mime)
        self.send_header('Content-Length',str(len(data)))
        self.send_header('Cache-Control','no-store')
        self.send_header('Referrer-Policy','no-referrer')
        self.send_header('X-Content-Type-Options','nosniff')
        self.send_header('X-Frame-Options','DENY')
        self.send_header('Content-Security-Policy',"default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'")
        if cookie is not None:
            self.send_header('Set-Cookie',f'{COOKIE}={cookie}; Max-Age={28800 if cookie else 0}; Path=/; Secure; HttpOnly; SameSite=Strict')
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if not self.server.enabled():
            return self.send(503,{'error':'本站网关已停用，请联系站主。'})
        path = self.path.partition('?')[0]
        name = {'/':'index.html','/admin':'admin.html'}.get(path,path[1:])
        item=self.server.assets.get(name)
        if item is None:
            return self.send(404,{'error':'找不到这个页面。'})
        self.send(200,item,mimetypes.guess_type(name)[0] or 'application/octet-stream')

    def do_POST(self):
        try:
            if not self.server.enabled():
                raise Problem(503,'本站网关已停用，请联系站主。')
            if self.headers.get('Origin')!='https://'+self.headers.get('Host','') or self.headers.get_content_type()!='application/json':
                raise Problem(403,'请从本站页面提交请求。')
            size=self.headers.get('Content-Length','')
            if not size.isdecimal() or not 0<int(size)<=12000:
                raise Problem(400,'请求内容过长或缺失，请重新填写。')
            data=json.loads(self.rfile.read(int(size)))
            if not isinstance(data,dict):
                raise Problem(400,'提交格式不正确，请重新填写。')
            self.dispatch(data)
        except Problem as e:
            self.send(e.status,{'error':str(e)})
        except (UnicodeError,json.JSONDecodeError,CookieError):
            self.send(400,{'error':'提交格式不正确，请重新打开页面。'})
        except DirectoryError as error:
            self.send(error.status,{'error':str(error)})
        except (sqlite3.Error,OSError,ValueError):
            self.send(503,{'error':'网关暂时无法处理请求，请稍后重试或联系站主。'})

    def dispatch(self,data):
        store=self.server.store
        if self.path in ('/site/voucher/start','/site/voucher/take','/site/voucher/status'):
            self.server.limit(('voucher',self.client_address[0]),180,60)
            return self.send(200,store.redeem(self.path.rsplit('/',1)[1],data))
        if not self.path.startswith(ADMIN_PATH):
            raise Problem(404,'找不到这个操作。')
        action=self.path[len(ADMIN_PATH):]
        if action in ('setup','login'):
            self.server.limit(('login',self.client_address[0]),10,120)
            if not self.server.password_slots.acquire(False):
                raise Problem(429,'登录繁忙，请稍后重试。')
            try:
                token=store.login(data,setup=action=='setup')
            finally:
                self.server.password_slots.release()
            return self.send(200,{'ok':True},cookie=token)
        cookies=SimpleCookie(self.headers.get('Cookie',''))
        session=cookies[COOKIE].value if COOKIE in cookies else ''
        if action=='generate':
            return self.send(200,store.generate(session,data))
        if action=='history':
            return self.send(200,store.history(session,data))
        if action=='logout':
            with store.registry.connect() as db:
                db.execute('DELETE FROM site_sessions WHERE token=?',(digest(session),))
            return self.send(200,{'ok':True},cookie='')
        raise Problem(404,'找不到这个后台操作。')


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('mode',choices=['serve','owner','check'])
    parser.add_argument('state',type=Path)
    parser.add_argument('--config',type=Path,required=True)
    args=parser.parse_args()
    from management import KeyRegistry
    from server import make_key,validate_origin
    state=args.state
    config=json.loads(args.config.read_text())
    def origin():
        path=state/'public-origin'
        return validate_origin(path.read_text().strip() if path.is_file() else config['origin'])
    def enabled():
        return (state/'public-enabled').is_file()
    if not enabled():
        raise SystemExit('请先在 SafeCode 中启用当前 VPS 的公网网关。')
    origin()
    store=Store(KeyRegistry(state),lambda:make_key(state,origin()))
    if args.mode=='owner':
        print(json.dumps({'path':store.owner_link()}))
        return
    tls=WebsiteTLS(Path(config['tlsFile']))
    with zipfile.ZipFile(sys.argv[0]) as payload:
        assets={p[7:]:payload.read(p) for p in payload.namelist() if p.startswith('public/')}
    if args.mode=='serve':
        with Site((config['bind'],config['port']),store,assets,enabled,tls) as site:
            site.serve_forever()


if __name__=='__main__':
    main()
