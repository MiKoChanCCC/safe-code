import io
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import threading
import time
from datetime import datetime, timezone
from types import SimpleNamespace
from unittest import TestCase, mock

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / 'src/SafeCode.Core/Remote'), str(ROOT / 'tools/desktop-api')]
import desktop_gateway as gateway
from management import KeyRegistry, RequestQueue
from realtime_usage import RealtimeUsage
from server import PublicManager


class RealtimeUsageTest(TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.home = Path(folder.name)
        (self.home / 'keys').mkdir()
        self.registry = KeyRegistry(self.home)
        self.key = 'a' * 64
        self.other = 'b' * 64
        with self.registry.connect() as db:
            db.executemany('INSERT INTO keys(id,created,budget_nanos) VALUES(?,1,?)',
                           [(self.key, 1_200_000), (self.other, None)])
        for key in (self.key, self.other):
            (self.home / 'keys' / key).touch()
        self.session = 'cloudcli-session'
        self.native = '01234567-89ab-cdef-1234-56789abcdef0'
        self.parent = self.home / '.claude/projects/project' / (self.native + '.jsonl')
        self.child = self.parent.parent / self.native / 'subagents/agent-one.jsonl'
        self.child.parent.mkdir(parents=True)
        auth = self.home / '.local/state/safe-code-cloud/auth.db'
        auth.parent.mkdir(parents=True)
        with sqlite3.connect(auth) as db:
            db.execute('CREATE TABLE sessions(session_id,provider,provider_session_id,jsonl_path)')
            db.execute('INSERT INTO sessions VALUES(?,?,?,?)',
                       (self.session, 'claude', self.native, str(self.parent)))
        self.dispatch = int(time.time() * 1000) - 1000

    def append(self, path, identifier, input_tokens, output_tokens, *, age=0):
        row = {'type': 'assistant', 'sessionId': self.native,
               'timestamp': datetime.fromtimestamp(time.time() - age, timezone.utc).isoformat(),
               'message': {'id': identifier, 'model': 'claude-opus-5-5',
                           'usage': {'input_tokens': input_tokens, 'output_tokens': output_tokens}}}
        with path.open('a') as out:
            out.write(json.dumps(row) + '\n')

    def test_running_balance_parent_subagent_dedup_and_final_record(self):
        self.append(self.parent, 'old', 10000, 0, age=10)
        self.append(self.parent, 'first', 100, 10)
        meter = RealtimeUsage(self.registry, self.key, self.home)
        self.assertFalse(meter.poll(self.session, self.dispatch))
        self.assertEqual(self.registry.balance(self.key)['used_nanos'], 600_000)
        self.append(self.parent, 'first', 100, 15)
        self.append(self.child, 'second', 100, 10)
        self.assertTrue(meter.poll(self.session, self.dispatch))
        self.assertEqual(self.registry.balance(self.key)['used_nanos'], 1_300_000)
        # A replayed observer or another Key cannot bill the same native response.
        for key in (self.key, self.other):
            RealtimeUsage(self.registry, key, self.home).poll(self.session, self.dispatch)
        self.assertEqual(self.registry.balance(self.other)['used_nanos'], 0)
        request = {'model': 'claude-opus-5-5', 'outcome': 'failed', 'status': 402,
                   'wait_ms': 0, 'duration_ms': 1}
        # The final summary overlaps native receipts, but reports five extra output tokens.
        manager = SimpleNamespace(accounting=SimpleNamespace(live_usage=[meter]))
        residual, billed = PublicManager.take_metered_usage(manager, {'input_tokens': 100, 'output_tokens': 30})
        self.assertEqual(residual['output_tokens'], 5)
        self.registry.record(self.key, request['model'], True, residual, request=request, metered_tokens=billed)
        with self.registry.connect() as db:
            self.assertEqual(db.execute('SELECT tokens FROM request_log').fetchone()[0], 230)
        self.assertEqual(self.registry.balance(self.key)['used_nanos'], 1_400_000)

    def test_budgeted_key_rechecks_balance_after_tail_before_second_dispatch(self):
        queue = RequestQueue(self.registry, max_wait=3, concurrency=0)
        waiting = threading.Event()
        outcome = []

        def second_request():
            try:
                with queue.slot(self.key, on_wait=waiting.set):
                    outcome.append('dispatched')
            except gateway.GatewayError as error:
                outcome.append(error.status)

        with queue.slot(self.key):
            thread = threading.Thread(target=second_request)
            thread.start()
            self.assertTrue(waiting.wait(2))
            with queue.slot(self.other):
                self.assertEqual(queue.snapshot()[0], {self.key: 1, self.other: 1})
            self.append(self.parent, 'during-first-request', 400, 0)
            RealtimeUsage(self.registry, self.key, self.home).poll(self.session, self.dispatch)
        thread.join(2)
        self.assertEqual(outcome, [402])
        self.assertEqual(queue.snapshot(), ({}, {}, 0))

    def test_overspend_sends_native_abort_and_reports_balance(self):
        self.append(self.child, 'charge', 400, 0)
        progress = gateway.CloudCliProgress(None, None)
        progress.live_usage = RealtimeUsage(self.registry, self.key, self.home)
        stop_sent = threading.Event()
        socket = mock.Mock()
        socket.send.side_effect = lambda data: stop_sent.set()
        backend = SimpleNamespace(config={'desktopQuestions': True},
                                  running_since=lambda session: self.dispatch,
                                  web_socket=lambda connect: socket)
        observer = gateway.CloudCliStopWatch(backend, progress, self.dispatch)
        observer.session = self.session
        observer.opened_ms = self.dispatch + 1
        with mock.patch.object(gateway, 'cloudcli_websocket', return_value=(object(), OSError)):
            worker = threading.Thread(target=observer.watch, daemon=True)
            worker.start()
            try:
                self.assertTrue(stop_sent.wait(2))
            finally:
                observer.finished.set()
                worker.join(2)
        self.assertEqual(json.loads(socket.send.call_args.args[0]),
                         {'type': 'chat.abort', 'sessionId': self.session})
        response = io.BytesIO(b'data: {"kind":"complete","aborted":true}\n')
        with self.assertRaises(gateway.CloudCliBalanceStop) as warning:
            next(gateway.cloudcli_events(response, progress))
        self.assertEqual(warning.exception.status, 402)
        self.assertIn('余额不足', str(warning.exception))
        # CloudCLI can append a subagent's last usage after confirming the abort.
        def late_usage():
            time.sleep(.08)
            self.append(self.child, 'charge', 400, 4)
            self.append(self.child, 'tail-response', 20, 1)

        tail = threading.Thread(target=late_usage)
        tail.start()
        observer.settlement_poll_seconds = .025
        observer.stopped_settlement_seconds = .15
        observer.settle_usage()
        tail.join(2)
        self.assertEqual(self.registry.balance(self.key)['used_nanos'], 1_780_000)
        # A restarted observer reads the original log again with the same dispatch marker.
        RealtimeUsage(KeyRegistry(self.home), self.key, self.home).poll(self.session, self.dispatch)
        self.assertEqual(self.registry.balance(self.key)['used_nanos'], 1_780_000)

    def test_new_sessions_are_metered_before_cloudcli_indexes_the_path(self):
        with sqlite3.connect(self.home / '.local/state/safe-code-cloud/auth.db') as db:
            db.execute('UPDATE sessions SET jsonl_path=NULL')
        self.append(self.parent, 'new-response', 100, 20)
        self.assertFalse(RealtimeUsage(self.registry, self.key, self.home).poll(self.session, self.dispatch))
        self.assertEqual(self.registry.balance(self.key)['used_nanos'], 800_000)
