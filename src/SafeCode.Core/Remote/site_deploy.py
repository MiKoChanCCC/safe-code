"""Install the optional mirror independently of the running inference service."""
import base64
import fcntl
import hashlib
import http.client
import ipaddress
import json
import os
from pathlib import Path
import re
import socket
import ssl
import subprocess
import tempfile
import time
from urllib.parse import urlsplit

ROOT = Path('/opt/safe-code/mirror-site')
UNIT = Path('/etc/systemd/system/safe-code-mirror-site.service')


def replace(path, data, mode=0o644):
    with tempfile.NamedTemporaryFile(dir=path.parent,delete=False) as output:
        try:
            output.write(data)
            output.flush()
            os.fsync(output.fileno())
            os.fchmod(output.fileno(),mode)
        except BaseException:
            os.unlink(output.name)
            raise
    os.replace(output.name,path)


def free_port(bind):
    address = ipaddress.ip_address(bind)
    for port in range(45144,45165):
        with socket.socket(socket.AF_INET6 if address.version==6 else socket.AF_INET,socket.SOCK_STREAM) as listener:
            try:
                listener.bind((bind,port))
                return port
            except OSError:
                continue
    raise ValueError('网站端口 45144 至 45164 均无法监听，请检查 VPS 端口占用。')


def ready(config, public_hash):
    host = config['bind']
    if ipaddress.ip_address(host).is_unspecified:
        host = '::1' if ':' in host else '127.0.0.1'
    # Loopback or an assigned local address. Match the exact bundled homepage.
    connection = http.client.HTTPSConnection(host,config['port'],timeout=2,context=ssl._create_unverified_context())
    try:
        connection.request('GET','/')
        response=connection.getresponse()
        return response.status==200 and hashlib.sha256(response.read(200000)).hexdigest()==public_hash
    except (OSError,http.client.HTTPException):
        return False
    finally:
        connection.close()


def install(entry,state,settings,origin,options,run,secure_directory,work_python):
    if not re.fullmatch(r'[a-z_][a-z0-9_-]*',entry.pw_name) or not re.fullmatch(r'/[a-zA-Z0-9_./-]+',str(state)) or '..' in state.parts:
        raise ValueError('工作账户路径不支持部署网站，请检查 VPS 账户。')
    raw=options.get('package','')
    if not isinstance(raw,str) or not 1<=len(raw)<=4_000_000:
        raise ValueError('网站文件不完整，请重新安装客户端。')
    bundle=base64.b64decode(raw,validate=True)
    version=hashlib.sha256(bundle).hexdigest()
    if options.get('version')!=version or not re.fullmatch('[a-f0-9]{64}',options.get('homeHash','')):
        raise ValueError('网站文件校验失败，请重新安装客户端。')
    host=urlsplit(origin).hostname
    if not host or urlsplit(origin).scheme!='https':
        raise ValueError('请先在网关设置中填写有效的 HTTPS 公网地址。')
    secure_directory(ROOT.parent,0o755)
    secure_directory(ROOT,0o755)
    with (ROOT/'.deploy.lock').open('a') as lock:
        fcntl.flock(lock,fcntl.LOCK_EX)
        config_path=ROOT/'site.json'
        previous=config_path.read_bytes() if config_path.exists() else None
        old_unit=UNIT.read_bytes() if UNIT.exists() else None
        if old_unit and b'# SafeCode mirror site' not in old_unit:
            raise ValueError('网站服务名称已被占用，请检查服务器上的同名服务。')
        current=json.loads(previous) if previous else {}
        if current and current.get('user')!=entry.pw_name:
            raise ValueError('已部署的网站属于另一个 VPS 工作账户，请核对当前连接。')
        bind=str(ipaddress.ip_address(settings['bind']))
        if ipaddress.ip_address(bind).is_loopback:
            bind='::' if ':' in bind else '0.0.0.0'
        port=current.get('port') or free_port(bind)
        config={'bind':bind,'port':port,'origin':origin,'user':entry.pw_name}
        package=ROOT/(version+'.pyz')
        if not package.exists() or hashlib.sha256(package.read_bytes()).hexdigest()!=version:
            replace(package,bundle)
        candidate=ROOT/'candidate.json'
        replace(candidate,json.dumps(config).encode())
        launch=[*work_python,'-I',str(package)]
        args=[str(state),'--config',str(config_path)]
        try:
            run([*launch,'check',str(state),'--config',str(candidate)],timeout=15)
        except RuntimeError as e:
            raise ValueError('网站启动检查失败，请检查网关证书及系统 Python 的 cryptography 组件。') from e
        finally:
            candidate.unlink(missing_ok=True)
        unit=f"""# SafeCode mirror site
[Unit]
Description=SafeCode mirror website
After=network-online.target safe-code-desktop-api.service
[Service]
User={entry.pw_name}
ExecStart=/usr/bin/python3 -I {package} serve {state} --config {config_path}
Restart=on-failure
RestartSec=3
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ReadWritePaths={state}
UMask=0077
[Install]
WantedBy=multi-user.target
""".encode()
        encoded=json.dumps(config).encode()
        changed=unit!=old_unit or previous!=encoded
        enabled_before=run(['systemctl','is-enabled','--quiet',UNIT.name],False).returncode==0
        running_before=run(['systemctl','is-active','--quiet',UNIT.name],False).returncode==0
        try:
            if changed:
                replace(config_path,encoded)
                replace(UNIT,unit)
                run(['systemctl','daemon-reload'])
            if changed or not running_before:
                run(['systemctl','restart',UNIT.name])
            for _ in range(16):
                if ready(config,options['homeHash']):
                    break
                time.sleep(.25)
            else:
                raise ValueError('网站未能启动，请检查绑定地址和端口后重新部署。')
            if not enabled_before:
                run(['systemctl','--no-reload','enable',UNIT.name])
        except BaseException:
            if changed:
                if not enabled_before:
                    run(['systemctl','--no-reload','disable',UNIT.name],False)
                run(['systemctl','stop',UNIT.name],False)
                for path,data in ((config_path,previous),(UNIT,old_unit)):
                    if data is not None:
                        replace(path,data)
                    else:
                        path.unlink(missing_ok=True)
                run(['systemctl','daemon-reload'],False)
                if old_unit and running_before:
                    run(['systemctl','start',UNIT.name],False)
            raise
        owner=json.loads(run([*launch,'owner',*args],timeout=15).stdout)['path']
        if not re.fullmatch(r'/admin(?:#setup=[a-f0-9]{64})?',owner):
            raise ValueError('网站已部署，获取后台设置地址失败，请重试。')
        address=f'https://{"["+host+"]" if ":" in host else host}:{port}'
        return {'url':address+'/','adminUrl':address+owner,'port':port}
