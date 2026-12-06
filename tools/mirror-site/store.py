"""Local website tables live in the same transaction domain as the gateway's balances."""
import base64
import hashlib
import hmac
import os
import re
import secrets
import time

from management import premium_notice
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.scrypt import Scrypt


class Problem(Exception):
    def __init__(self, status, text):
        super().__init__(text)
        self.status = status


def digest(text):
    return hashlib.sha256(text.encode()).hexdigest()


def secret(value):
    return isinstance(value, str) and re.fullmatch('[0-9a-f]{64}', value) is not None


def password_hash(password, salt):
    return Scrypt(salt=salt, length=64, n=2**15, r=8, p=1).derive(password.encode())


def code_id(code):
    raw = re.sub(r'[\s-]', '', code).upper() if isinstance(code, str) else ''
    if not re.fullmatch(r'SCV[A-Z2-7]{32}', raw):
        raise Problem(400, '请完整粘贴以 SCV 开头的兑换码。')
    return digest(raw)


class Store:
    def __init__(self, registry, make_ticket):
        self.registry = registry
        self.make_ticket = make_ticket
        with registry.connect() as db:
            db.executescript("""
                CREATE TABLE IF NOT EXISTS site_owner (
                  id INTEGER PRIMARY KEY CHECK(id=1), name TEXT, salt BLOB, password BLOB,
                  setup_hash TEXT, setup_until INTEGER, signing_key BLOB NOT NULL);
                CREATE TABLE IF NOT EXISTS site_sessions (
                  token TEXT PRIMARY KEY, expires INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS site_batches (
                  id TEXT PRIMARY KEY, created INTEGER NOT NULL, cents INTEGER NOT NULL,
                  quantity INTEGER NOT NULL, expires INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS site_codes (
                  id TEXT PRIMARY KEY, batch TEXT NOT NULL, suffix TEXT NOT NULL,
                  operation TEXT UNIQUE, event TEXT, claimed INTEGER, key_id TEXT,
                  fingerprint TEXT, box TEXT, taker TEXT, balance INTEGER);
                CREATE INDEX IF NOT EXISTS site_codes_batches ON site_codes(batch);
                CREATE INDEX IF NOT EXISTS site_codes_keys ON site_codes(fingerprint);
                CREATE INDEX IF NOT EXISTS site_codes_claims ON site_codes(claimed);
            """)
            db.execute('INSERT OR IGNORE INTO site_owner(id,signing_key) VALUES(1,?)',(secrets.token_bytes(32),))

    def owner_link(self):
        with self.registry.connect() as db:
            db.execute('BEGIN IMMEDIATE')
            if db.execute('SELECT name FROM site_owner').fetchone()[0] is not None:
                return '/admin'
            token = secrets.token_hex(32)
            db.execute('UPDATE site_owner SET setup_hash=?,setup_until=?',(digest(token),int(time.time())+900))
            return '/admin#setup=' + token

    def login(self, data, setup=False):
        name, password = data.get('name'), data.get('password')
        if not isinstance(name,str) or not 1<=len(name.strip())<=64 or not isinstance(password,str) or not 1<=len(password)<=256:
            raise Problem(400,'请填写管理员账号和密码。')
        name = name.strip()
        with self.registry.connect() as db:
            owner = db.execute('SELECT * FROM site_owner').fetchone()
            if setup:
                token = data.get('setup')
                if owner['name'] or not secret(token) or owner['setup_until'] is None or owner['setup_until']<=time.time() or not hmac.compare_digest(owner['setup_hash'],digest(token)):
                    raise Problem(403,'设置链接已失效，请从 SafeCode 客户端重新打开「部署网站」。')
                if len(password)<12:
                    raise Problem(400,'请设置至少 12 个字符的管理员密码。')
                salt = secrets.token_bytes(16)
                hashed = password_hash(password,salt)
                if not db.execute('UPDATE site_owner SET name=?,salt=?,password=?,setup_hash=NULL,setup_until=NULL WHERE name IS NULL AND setup_hash=? AND setup_until>?',
                                  (name,salt,hashed,digest(token),int(time.time()))).rowcount:
                    raise Problem(409,'设置链接已经使用或失效，请重新登录。')
            else:
                if not owner['name']:
                    raise Problem(403,'站主需要先从 SafeCode 客户端打开「部署网站」设置管理员。')
                valid = hmac.compare_digest(password_hash(password,owner['salt']),owner['password'])
                if not valid or name!=owner['name']:
                    raise Problem(401,'管理员账号或密码不正确。')
            token = secrets.token_urlsafe(32)
            now = int(time.time())
            db.execute('DELETE FROM site_sessions WHERE expires<=?',(now,))
            db.execute('INSERT INTO site_sessions VALUES(?,?)',(digest(token),now+8*3600))
            return token

    def authorize(self, db, session):
        if not db.execute('SELECT 1 FROM site_sessions WHERE token=? AND expires>?',(digest(session),int(time.time()))).fetchone():
            raise Problem(401,'请登录后台管理。')

    def generate(self, session, data):
        cents, quantity, expires, batch = (data.get(k) for k in ('cents','quantity','expires','batch'))
        if type(cents) is not int or not 1<=cents<=100_000_000 or type(quantity) is not int or not 1<=quantity<=1000 or type(expires) is not int or not secret(batch):
            raise Problem(400,'请填写有效的美元面额、数量（1 至 1000 张）和到期时间。')
        def new_batch(db):
            self.authorize(db,session)
            previous = db.execute('SELECT cents,quantity,expires FROM site_batches WHERE id=?',(batch,)).fetchone()
            if previous and tuple(previous)!=(cents,quantity,expires):
                raise Problem(409,'本次生成记录已经存在，请刷新后重试。')
            now = int(time.time())
            if not previous and not now<expires<=253402300799:
                raise Problem(400,'到期时间必须晚于当前时间。')
            return previous is None

        with self.registry.premium_write('voucher_batch', new_batch) as (db, is_new):
            signing_key = db.execute('SELECT signing_key FROM site_owner').fetchone()[0]
            codes = []
            for index in range(quantity):
                material = hmac.digest(signing_key,(batch+'.'+str(index)).encode(),'sha256')[:20]
                raw = base64.b32encode(material).decode()
                codes.append('SCV-'+'-'.join(raw[i:i+4] for i in range(0,32,4)))
            if is_new:
                db.execute('INSERT INTO site_batches VALUES(?,?,?,?,?)',(batch,int(time.time()),cents,quantity,expires))
                db.executemany('INSERT INTO site_codes(id,batch,suffix) VALUES(?,?,?)',
                               [(code_id(code),batch,code[-4:]) for code in codes])
            return {'codes':codes}

    def history(self, session, data):
        page = data.get('page',0)
        kind = data.get('kind','generated')
        if type(page) is not int or not 0<=page<=1_000_000 or kind not in ('generated','used'):
            raise Problem(400,'记录页码无效。')
        with self.registry.connect() as db:
            self.authorize(db,session)
            if kind=='generated':
                sql = """SELECT b.created,b.cents,b.quantity,b.expires,COUNT(c.claimed) AS used
                         FROM site_batches b JOIN site_codes c ON c.batch=b.id
                         GROUP BY b.id ORDER BY b.created DESC,b.rowid DESC"""
            else:
                sql = """SELECT c.claimed,c.suffix,c.event,b.cents,substr(c.key_id,-8) AS key_suffix
                         FROM site_codes c JOIN site_batches b ON b.id=c.batch
                         WHERE c.claimed IS NOT NULL ORDER BY c.claimed DESC,c.rowid DESC"""
            rows=db.execute(sql+' LIMIT 21 OFFSET ?',(page*20,)).fetchall()
            return {'rows':[dict(row) for row in rows[:20]], 'more':len(rows)>20, 'premium_notice':premium_notice()}

    def redeem(self, action, data):
        token = data.get('token')
        if not secret(token):
            raise Problem(400,'兑换凭证不完整，请重新打开兑换窗口。')
        operation = digest('site-voucher:'+token)
        with self.registry.connect() as db:
            db.execute('BEGIN IMMEDIATE')
            if action=='start':
                vid = code_id(data.get('code'))
                row = db.execute('SELECT c.*,b.cents,b.expires FROM site_codes c JOIN site_batches b ON b.id=c.batch WHERE c.id=?',(vid,)).fetchone()
                target = data.get('target')
                if target is not None and not secret(target):
                    raise Problem(400,'请粘贴本站兑换的完整 API Key。')
                if not row:
                    raise Problem(404,'本站没有这张兑换码，请核对兑换码和网站地址。')
                if row['operation'] and row['operation']!=operation:
                    raise Problem(409,'这张兑换码已使用。')
                if not row['operation']:
                    if row['expires']<=time.time():
                        raise Problem(410,'这张兑换码已到期。')
                    if db.execute('SELECT 1 FROM site_codes WHERE operation=?',(operation,)).fetchone():
                        raise Problem(409,'这次兑换记录已存在，请重新打开窗口。')
                    self.credit(db,row,operation,token,target)
            row = db.execute('SELECT c.*,b.cents FROM site_codes c JOIN site_batches b ON b.id=c.batch WHERE operation=?',(operation,)).fetchone()
            if not row:
                raise Problem(404,'未找到本次兑换记录，请重新输入兑换码。')
        # Commit the funded key before creating its gateway marker. A retry on the
        # same operation completes interrupted delivery without crediting it again.
        with self.registry.connect() as db:
            db.execute('BEGIN IMMEDIATE')
            row = db.execute('SELECT c.*,b.cents FROM site_codes c JOIN site_batches b ON b.id=c.batch WHERE operation=?',(operation,)).fetchone()
            if row['event']=='issue' and row['box']:
                key = db.execute('SELECT revoked FROM keys WHERE id=?',(row['key_id'],)).fetchone()
                if not key or key[0]:
                    raise Problem(409,'这把 API Key 已由网关管理员停用。')
                (self.registry.root/'keys'/row['key_id']).touch(mode=0o600,exist_ok=True)
            if action=='take':
                proof = data.get('proof')
                if not secret(proof) or row['event']!='issue' or (row['taker'] and row['taker']!=digest(proof)):
                    raise Problem(409,'这把 API Key 已领取或领取凭证无效。')
                db.execute('UPDATE site_codes SET taker=?,box=NULL WHERE operation=?',(digest(proof),operation))
                return {'state':'delivered'}
            if row['box']:
                return {'state':'ready','box':row['box'],'cents':row['cents']}
            return {'state':'used','topup':row['event']=='topup','balance_cents':row['balance'],'cents':row['cents']}

    def credit(self, db, voucher, operation, token, target):
        cents = voucher['cents']
        increment = cents*10_000_000
        now = int(time.time())
        box = None
        fingerprint = None
        if target:
            parent=db.execute("SELECT key_id FROM site_codes WHERE fingerprint=? AND taker IS NOT NULL",(target,)).fetchone()
            if not parent or not self.registry.has_marker(parent[0]):
                raise Problem(400,'未找到本站签发的有效 API Key，兑换码仍可使用。')
            key_id=parent[0]
            updated=db.execute("""UPDATE keys SET budget_nanos=budget_nanos+? WHERE id=? AND revoked=0
                                  AND (expires_at IS NULL OR expires_at>?) AND budget_nanos BETWEEN 0 AND ?""",
                               (increment,key_id,now,2**63-1-increment))
            if not updated.rowcount:
                raise Problem(400,'这把 API Key 已停用、到期或没有可充值的限额；兑换码仍可使用。')
            balance=db.execute('SELECT budget_nanos-(SELECT COALESCE(SUM(cost_nanos),0) FROM usage WHERE key_id=?) FROM keys WHERE id=?',(key_id,key_id)).fetchone()[0]
        else:
            if db.execute('SELECT COUNT(*) FROM keys').fetchone()[0]>=500:
                raise Problem(409,'网关已达到 Key 数量上限，请联系站主。兑换码仍可使用。')
            ticket,key_id=self.make_ticket()
            fingerprint=digest(ticket)
            iv=os.urandom(12)
            wrap=hashlib.sha256(('voucher-key:'+token).encode()).digest()
            box=base64.urlsafe_b64encode(iv+AESGCM(wrap).encrypt(iv,ticket.encode(),None)).decode()
            db.execute('INSERT INTO keys(id,note,created,budget_nanos) VALUES(?,?,?,?)',
                       (key_id,'网站兑换 · '+voucher['suffix'],now,increment))
            balance=increment
        db.execute('UPDATE site_codes SET operation=?,event=?,claimed=?,key_id=?,fingerprint=?,box=?,balance=? WHERE id=?',
                   (operation,'topup' if target else 'issue',now,key_id,fingerprint,box,max(0,balance)//10_000_000,voucher['id']))
