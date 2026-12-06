"""Regressions for serving public mirror certificates independently of the paired API."""
import http.client
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import socket
import sys
import tempfile
from threading import Thread
import unittest
from unittest.mock import patch

ROOT=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'src/SafeCode.Core/Remote'))
import mirror_tls


class MirrorCertificateTests(unittest.TestCase):
    def test_public_identifiers(self):
        self.assertEqual(mirror_tls.public_host('https://Mirror.Example:45144'),('mirror.example',False))
        self.assertEqual(mirror_tls.public_host('https://[2606:4700:4700::1111]:45144'),('2606:4700:4700::1111',True))
        for host in ['localhost','127.0.0.1','[::1]','10.1.1.2','224.0.0.1','bad_name.example','user@mirror.example']:
            with self.subTest(host=host),self.assertRaises(ValueError):
                mirror_tls.public_host('https://'+host+':45144')

    def test_busy_port_requires_real_challenge_file_and_cleans_probe(self):
        with tempfile.TemporaryDirectory() as tmp:
            path=Path(tmp)
            class Quiet(SimpleHTTPRequestHandler):
                def log_message(self,*args): pass
            site=ThreadingHTTPServer(('127.0.0.1',0),partial(Quiet,directory=str(path)))
            thread=Thread(target=site.serve_forever,daemon=True)
            thread.start()
            connection=http.client.HTTPConnection
            real_directory=lambda p,mode:p.mkdir(exist_ok=True,mode=mode)
            try:
                # Use an unprivileged port while keeping the actual HTTP server and nonce check.
                with patch.object(mirror_tls,'WEBROOT',path), patch.object(mirror_tls,'DEFAULT_WEBROOT',path/'unused'), patch.object(mirror_tls,'directory',real_directory), \
                     patch.object(socket.socket,'bind',side_effect=OSError('occupied')), \
                     patch.object(http.client,'HTTPConnection',side_effect=lambda h,p,timeout:connection('127.0.0.1',site.server_port,timeout=timeout)):
                    self.assertEqual(mirror_tls.challenge('mirror.example',False),['--webroot','--webroot-path',str(path)])
                    self.assertEqual(list((path/'.well-known/acme-challenge').iterdir()),[])
                    with patch.object(Quiet,'translate_path',return_value=str(path/'absent')),self.assertRaisesRegex(ValueError,'80'):
                        mirror_tls.challenge('mirror.example',False)
            finally:
                site.shutdown();site.server_close();thread.join()


if __name__=='__main__': unittest.main()
