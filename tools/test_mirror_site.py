"""Voucher lifecycle against two independent, real gateway registries."""
from concurrent.futures import ThreadPoolExecutor
import base64
import hashlib
from pathlib import Path
import secrets
import sys
import tempfile
import time
import unittest
from unittest.mock import patch

ROOT=Path(__file__).resolve().parents[1]
sys.path[:0]=[str(ROOT/'tools/mirror-site'),str(ROOT/'tools/desktop-api'),str(ROOT/'src/SafeCode.Core/Remote')]
from management import KeyRegistry
from store import Store, Problem, code_id, digest
from cryptography.hazmat.primitives.ciphers.aead import AESGCM


class WebsiteTests(unittest.TestCase):
    def setUp(self):
        premium = patch("management.premium_request")
        self.premium = premium.start()
        self.addCleanup(premium.stop)
        self.folder=tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        def website(label):
            path=Path(self.folder.name)/label
            (path/'keys').mkdir(parents=True)
            registry=KeyRegistry(path)
            def make_ticket():
                ticket='ticket-'+secrets.token_hex(32)
                return ticket,digest(ticket)
            site=Store(registry,make_ticket)
            owner=site.owner_link().split('=')[1]
            session=site.login(dict(name='站主',password='test-password-012',setup=owner),True)
            return site,session
        self.a,self.session=website('first')
        self.b,self.other=website('second')

    def issue_codes(self,quantity=2):
        request=dict(batch=secrets.token_hex(32),cents=5000,quantity=quantity,expires=int(time.time())+86400)
        codes=self.a.generate(self.session,request)['codes']
        self.assertEqual(self.a.generate(self.session,request)['codes'],codes)
        return codes

    def claim(self,code):
        token=secrets.token_hex(32)
        receipt=self.a.redeem('start',dict(code=code,token=token))
        sealed=base64.urlsafe_b64decode(receipt['box'])
        key=AESGCM(hashlib.sha256(('voucher-key:'+token).encode()).digest()).decrypt(sealed[:12],sealed[12:],None).decode()
        self.a.redeem('take',dict(token=token,proof=secrets.token_hex(32)))
        return key,token

    def test_claim_credit_and_isolation(self):
        code,credit=self.issue_codes()
        with self.assertRaises(Problem):
            self.b.redeem('start',dict(code=code,token=secrets.token_hex(32)))
        key,token=self.claim(code)
        self.assertEqual(self.a.redeem('status',dict(token=token))['state'],'used')
        with self.assertRaises(Problem):
            self.a.redeem('start',dict(code=code,token=secrets.token_hex(32)))
        with self.assertRaises(Problem):
            self.a.redeem('start',dict(code=credit,token=secrets.token_hex(32),target=secrets.token_hex(32)))
        def credit_once(_):
            try:
                return self.a.redeem('start',dict(code=credit,target=digest(key),token=secrets.token_hex(32)))['balance_cents']
            except Problem as exc:
                return exc.status
        with ThreadPoolExecutor(2) as pool:
            self.assertCountEqual(pool.map(credit_once,range(2)),[10000,409])
        self.assertEqual(self.a.registry.balance(digest(key))['budget_nanos'],100_000_000_000)
        self.assertFalse(self.b.registry.enabled(digest(key)))
        self.assertEqual(self.a.history(self.session,{'kind':'generated'})['rows'][0]['used'],2)
        self.assertCountEqual([r['event'] for r in self.a.history(self.session,{'kind':'used'})['rows']],['issue','topup'])

    def test_only_new_authorized_batches_need_the_authority(self):
        from gateway_directory import DirectoryError
        request = dict(batch=secrets.token_hex(32), cents=5000, quantity=3, expires=int(time.time())+3600)
        with self.assertRaises(Problem):
            self.a.generate(self.other, request)
        self.premium.assert_not_called()
        self.premium.side_effect = DirectoryError(503, '在线验证暂不可用。')
        with self.assertRaises(DirectoryError):
            self.a.generate(self.session, request)
        self.assertEqual(self.a.history(self.session, {})['rows'], [])
        self.premium.side_effect = None
        with ThreadPoolExecutor(2) as pool:
            batches = list(pool.map(lambda _: self.a.generate(self.session, request), range(2)))
        self.assertEqual(batches[0], batches[1])
        with self.a.registry.connect() as db:
            self.assertEqual([r[0] for r in db.execute('SELECT feature FROM premium_receipts')], ['voucher_batch'])
        self.premium.reset_mock()
        self.premium.side_effect = DirectoryError(503, '在线验证暂不可用。')
        self.assertEqual(self.a.generate(self.session, request), batches[0])
        self.claim(batches[0]['codes'][0])
        self.premium.assert_not_called()

    def test_expired_code_and_wrong_owner(self):
        code=self.issue_codes(1)[0]
        with self.a.registry.connect() as db:
            db.execute('UPDATE site_batches SET expires=0')
        with self.assertRaises(Problem) as exc:
            self.a.redeem('start',dict(code=code,token=secrets.token_hex(32)))
        self.assertEqual(exc.exception.status,410)
        with self.assertRaises(Problem):
            self.a.history(self.other,{})
        self.assertEqual(self.a.history(self.session,{})['rows'][0]['used'],0)
        self.assertEqual(self.a.owner_link(),'/admin')
        with self.assertRaises(Problem):
            self.a.login(dict(name='替换',password='password12345',setup=secrets.token_hex(32)),True)

    def test_interrupted_issue_and_revoked_keys(self):
        code,credit=self.issue_codes()
        token=secrets.token_hex(32)
        # Simulate loss of the connection between the durable credit and delivery.
        with self.a.registry.connect() as db:
            row=db.execute('SELECT c.*,b.cents FROM site_codes c JOIN site_batches b ON b.id=c.batch WHERE c.id=?',(code_id(code),)).fetchone()
            self.a.credit(db,row,digest('site-voucher:'+token),token,None)
        receipt=self.a.redeem('start',dict(token=token,code=code))
        self.assertEqual(receipt['state'],'ready')
        with self.a.registry.connect() as db:
            key=db.execute('SELECT key_id FROM site_codes WHERE id=?',(code_id(code),)).fetchone()[0]
        self.assertTrue(self.a.registry.enabled(key))
        self.a.redeem('take',dict(token=token,proof=secrets.token_hex(32)))
        self.a.registry.revoke(key)
        with self.assertRaises(Problem):
            self.a.redeem('start',dict(token=secrets.token_hex(32),code=credit,target=key))
        with self.a.registry.connect() as db:
            self.assertIsNone(db.execute('SELECT claimed FROM site_codes WHERE id=?',(code_id(credit),)).fetchone()[0])

if __name__=='__main__':
    unittest.main()
