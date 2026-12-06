"""Public TLS for one SafeCode mirror. Run renewal from the root-owned installed copy."""
import errno
import fcntl
import hashlib
import http.client
import ipaddress
import json
import os
from pathlib import Path
import pwd
import re
import secrets
import socket
import ssl
import stat
import subprocess
import tempfile
from urllib.parse import urlsplit

ROOT = Path('/opt/safe-code/mirror-site')
ACME = Path('/var/lib/safe-code-mirror-acme')
WEBROOT = ROOT / 'acme-webroot'
DEFAULT_WEBROOT = Path('/var/www/html')
DIRECTORY = 'https://acme-v02.api.letsencrypt.org/directory'


def run(args, timeout=45):
    try:
        return subprocess.run([str(v) for v in args], stdin=subprocess.DEVNULL, capture_output=True,
                              text=True, timeout=timeout, env={**os.environ,'LC_ALL':'C'})
    except subprocess.TimeoutExpired as error:
        raise ValueError('网站证书操作超时，请检查 VPS 的网络连接后重试。') from error


def public_host(origin):
    parsed = urlsplit(origin)
    host = parsed.hostname or ''
    if parsed.scheme != 'https' or parsed.username is not None or '%' in host:
        raise ValueError('请先设置镜像站使用的 HTTPS 公网地址。')
    try:
        ip = ipaddress.ip_address(host)
    except ValueError:
        host = host.rstrip('.').encode('idna').decode('ascii').lower()
        if len(host) <= 253 and '.' in host and all(re.fullmatch(r'[a-z0-9](?:[-a-z0-9]{0,61}[a-z0-9])?',p) for p in host.split('.')):
            return host, False
    else:
        if ip.is_global and not ip.is_multicast:
            return str(ip), True
    raise ValueError('镜像站需要可从公网访问的 IP 或域名，证书机构无法为这个地址签发证书。')


def directory(path, mode):
    for part in [*reversed(path.parents), path]:
        if part == path and not part.exists():
            part.mkdir(mode=mode)
            part.chmod(mode)
        st = part.lstat()
        if not stat.S_ISDIR(st.st_mode) or st.st_uid != 0 or st.st_mode & 0o022:
            raise ValueError('网站证书目录权限不安全，请检查 '+str(part)+' 的所有者和写入权限。')


def certbot(ip):
    def installed():
        for path in ('/snap/bin/certbot','/usr/bin/certbot','/usr/local/bin/certbot'):
            if Path(path).is_file():
                p = run([path,'--version'])
                version = re.search(r'certbot (\d+)\.(\d+)',p.stdout)
                if p.returncode == 0 and version and (not ip or tuple(map(int,version.groups())) >= (5,4)):
                    return path
        return None
    binary = installed()
    if binary: return binary
    if Path('/usr/bin/snap').is_file():
        # Existing distribution packages and all other snaps keep their update policy.
        action = 'refresh' if Path('/snap/bin/certbot').exists() else 'install'
        args = ['/usr/bin/snap',action,'certbot']
        if action == 'install': args.append('--classic')
        run(args,timeout=180)
    elif Path('/usr/bin/apt-get').is_file():
        run(['/usr/bin/apt-get','-y','-o','Dpkg::Lock::Timeout=35','install','certbot'],timeout=150)
    binary = installed()
    if not binary:
        raise ValueError('未能安装可用的 Certbot。请在 VPS 安装 Certbot'+(' 5.4 或以上版本以签发 IP 证书' if ip else '')+'后重新部署。')
    return binary


def challenge(host, ip):
    families = [socket.AF_INET6 if ':' in host else socket.AF_INET] if ip else [socket.AF_INET,socket.AF_INET6]
    available = False
    for family in families:
        wildcard = '::' if family == socket.AF_INET6 else '0.0.0.0'
        try:
            with socket.socket(family,socket.SOCK_STREAM) as probe:
                bind = host if ip else wildcard
                try:
                    probe.bind((bind,80))
                except OSError as error:
                    if not ip or error.errno != errno.EADDRNOTAVAIL: raise
                    bind = wildcard
                    probe.bind((bind,80))
                available = True
        except OSError as error:
            if error.errno in (errno.EAFNOSUPPORT,errno.EPROTONOSUPPORT): continue
            available = False
            break
    if available:
        return ['--standalone','--http-01-address',bind] if ip else ['--standalone']
    for root in [WEBROOT, DEFAULT_WEBROOT]:
        if root != WEBROOT and not root.exists(): continue
        try:
            for path in [root,root/'.well-known',root/'.well-known/acme-challenge']:
                directory(path,0o755)
        except (ValueError,OSError):
            continue
        name = secrets.token_urlsafe(30)
        uri = '/.well-known/acme-challenge/'+name
        target = root / uri[1:]
        expected = secrets.token_hex(32).encode()
        fd = os.open(target,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o644)
        try:
            with os.fdopen(fd,'wb') as writer:
                os.fchmod(writer.fileno(),0o644)
                writer.write(expected)
            conn = http.client.HTTPConnection(host,80,timeout=4)
            try:
                conn.request('GET',uri)
                resp = conn.getresponse()
                if resp.status == 200 and resp.read(len(expected)+1) == expected:
                    return ['--webroot','--webroot-path',str(root)]
            except (OSError,http.client.HTTPException):
                pass
            finally:
                conn.close()
        finally:
            target.unlink()
    raise ValueError('公网 80 端口已被占用。请让现有 Web 服务将 /.well-known/acme-challenge/ 映射到 '
                     +str(WEBROOT/'.well-known/acme-challenge/')+'，再点击「部署网站」。')


def verified(live, host, ip):
    leaf, chain, full, key = (live/name for name in ['cert.pem','chain.pem','fullchain.pem','privkey.pem'])
    option = '-verify_ip' if ip else '-verify_hostname'
    try:
        if not leaf.is_file() or run(['/usr/bin/openssl','verify','-purpose','sslserver',option,host,'-untrusted',chain,leaf]).returncode:
            return False
        if full.read_bytes().strip() != (leaf.read_bytes().strip()+b'\n'+chain.read_bytes().strip()):
            return False
        ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER).load_cert_chain(full,key)
        return True
    except (OSError,ssl.SSLError):
        return False


def provision(origin, user):
    host, ip = public_host(origin)
    ident = hashlib.sha256(host.encode()).hexdigest()[:24]
    for path, mode in [(ACME,0o700),(ROOT/'tls',0o711)]:
        directory(path,mode)
    lineage = 'safecode-mirror-'+ident
    live = ACME/'config/live'/lineage
    if not verified(live,host,ip) or run(['/usr/bin/openssl','x509','-in',live/'cert.pem','-noout','-checkend','259200']).returncode:
        auth = challenge(host,ip)
        binary = certbot(ip)
        args = [binary,'certonly','--non-interactive','--agree-tos','--register-unsafely-without-email',
                '--server',DIRECTORY,'--preferred-challenges','http','--keep-until-expiring',
                '--cert-name',lineage,'--config-dir',ACME/'config','--work-dir',ACME/'work','--logs-dir',ACME/'logs',
                *auth,*(['--required-profile','shortlived','--ip-address',host] if ip else ['--domains',host])]
        p = run(args,timeout=160)
        if p.returncode:
            detail = p.stdout+p.stderr
            if 'rateLimited' in detail or 'too many' in detail.lower():
                raise ValueError('网站证书签发次数已达限额，请按签发机构的重试时间稍后部署。')
            raise ValueError('网站证书签发失败。请核对公网地址、DNS 和入站 TCP 80，再重新部署。Certbot 日志位于 '+str(ACME/'logs')+'。')
        if not verified(live,host,ip):
            raise ValueError('签发结果未通过网站地址或系统信任链验证，请检查 VPS 时间和系统 CA 证书。')
    entry = pwd.getpwnam(user)
    # A private primary group is not guaranteed. Grant read access to this account only.
    path = ROOT/'tls'/(ident+'.pem')
    data = (live/'fullchain.pem').read_bytes().rstrip()+b'\n'+(live/'privkey.pem').read_bytes()
    if path.exists():
        st = path.lstat()
        if stat.S_ISREG(st.st_mode) and st.st_uid == entry.pw_uid and stat.S_IMODE(st.st_mode) == 0o400 and path.read_bytes() == data:
            return path
    with tempfile.NamedTemporaryFile(dir=path.parent,delete=False) as f:
        temp = Path(f.name)
        try:
            f.write(data); f.flush()
            os.fchown(f.fileno(),entry.pw_uid,entry.pw_gid)
            os.fchmod(f.fileno(),0o400)
            os.fsync(f.fileno())
            os.replace(temp,path)
        finally:
            temp.unlink(missing_ok=True)
    return path


if __name__ == '__main__':
    # Both the installed script and site.json are controlled by root.
    with (ROOT/'.deploy.lock').open('a') as lock:
        fcntl.flock(lock,fcntl.LOCK_EX)
        config = json.loads((ROOT/'site.json').read_text())
        if config.get('tlsFile'):
            provision(config['origin'],config['user'])
