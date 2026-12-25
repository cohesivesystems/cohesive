"""Interrupt the generic HTTP host on both sides of an independent saga commit."""
import argparse
from contextlib import nullcontext
from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
from threading import Event

from realization import Gateway, ROOT, TARGET, check, emulator, encode, serve, temporary_postgres
from recovery import interrupt as interrupt_journal, until


class ConditionalItem:
    """One test item for CI. Rust owns addressing, decisions and receipt contents."""
    def __init__(self):
        self.value = None
        self.version = 0

    def __call__(self, path, body):
        etag = str(self.version) if self.version else None
        if path == '/read':
            return (200, dict(etag=etag, value=self.value)) if etag else (404, {})
        assert path == '/write'
        if body['etag'] != etag:
            return 412, {}
        self.value = body['value']
        self.version += 1
        return 200, dict(committed=True)

    def read(self):
        return dict(value=self.value)


def rejected_blocks(host, artifact, tmp):
    """Rehash valid control flow with an unsatisfiable storage boundary."""
    for case in ('prefix', 'correction', 'point', 'scan', 'second'):
        model = json.loads(artifact.read_bytes())['model']
        entry = model['program']['workflows'][0][1]['entry']['perform']
        stock = entry[1]['perform']
        pair = stock[1]['choice'][1]['saga']
        index = 3 if case == 'correction' else 1
        task = entry[0]
        if case == 'point':
            task = stock[0]
        if case == 'scan':
            task = dict(someRows=[dict(id='fulfillment/details', revision=1),
                                  dict(orderId=dict(input='orderId'))])
        if case == 'second':
            task = pair[1]['perform'][0]
        pair[index] = dict(perform=[task, pair[index], dict(fail='ExecutionFailed')])
        path = tmp / case
        path.write_bytes(encode(dict(sha256=hashlib.sha256(encode(model)).hexdigest(), model=model)))
        check_plan = subprocess.run([host, 'inspect-infra', path], capture_output=True, timeout=10)
        assert check_plan.returncode and b'independent atomic block' in check_plan.stderr, (case, check_plan.stderr)


def exercise(binaries, tmp, gateway):
    def build(name):
        path = tmp / f'{name}.cohesive'
        subprocess.run([binaries / 'cohesive', 'deployment', f'Examples/{name}.lean', path],
                       cwd=ROOT / 'lean', check=True)
        return path

    local = build('Saga')
    mixed = build('MixedSaga')
    assert json.loads(local.read_bytes())['model']['program'] == json.loads(mixed.read_bytes())['model']['program']
    args = argparse.Namespace(host=binaries / 'cohesive-runtime', artifact=mixed)
    rejected_blocks(args.host, mixed, tmp)
    unreachable = Event()
    before_write = Event()
    conflict = Event()
    conflicting_reads = 0

    def interrupt(path, body):
        # Lose each command acknowledgment, then deny access until the host
        # has actually exited. No timeout or poll race can permit recovery.
        nonlocal conflicting_reads
        if unreachable.is_set():
            return 503, {}
        if path == '/write' and before_write.is_set():
            before_write.clear()
            unreachable.set()
            return 503, {}
        reply = gateway(path, body)
        if path == '/read' and conflict.is_set() and reply[0] == 200:
            # Return the correct occurrence with a different intent. Leave
            # the durable item untouched so recovery can later reconcile it.
            reply = deepcopy(reply)
            reply[1]['value']['receipts'][-1][2]['payload']['quantity'] += 1
            conflicting_reads += 1
        if path == '/write' and body['etag'] is not None and reply[0] == 200:
            unreachable.set()
            return 503, {}
        return reply

    with serve(interrupt) as port, temporary_postgres('postgres:17-alpine') as (url, sql):
        os.environ['COHESIVE_RESOURCE_inventory'] = port
        seed = dict(orders=[dict(id='A', status='Submitted'), dict(id='B', status='Draft')],
                    inventory=[dict(sku='X', available=3)], reservations=[])
        body = dict(requestId='reverse', orderId='A', sku='X', quantity=3)

        def receipt_check(operations, available):
            doc = gateway.read()['value']
            assert doc['rows'][0][1]['available'] == available, doc['rows']
            receipts = doc['receipts']
            assert [r['operation'] for _, _, r in receipts] == ['fulfillment/' + x for x in operations]
            assert len(set((i, slot) for i, slot, _ in receipts)) == len(receipts)
            return receipts

        def pending(base, size):
            assert unreachable.wait(12), "expected an unacknowledged remote commit"
            assert check.send(base, 'GET', admission['resultUrl'], 202) is None
            assert sql("SELECT jsonb_array_length(history) FROM cohesive.invocations WHERE outcome IS NULL") == str(size)

        def restart():
            unreachable.clear()
            return check.serve(args, tmp, url, None, crash=True)

        with check.serve(args, tmp, url, seed, crash=True) as base:
            admission = check.send(base, 'POST', '/fulfillment', 202, body)
            pending(base, 2)
            receipt_check(['reserve'], 0)
            assert sql("SELECT count(*) FROM cohesive.receipts") == '0'
        assert sql("SELECT operation FROM cohesive.command_intents") == 'fulfillment/reserve'

        # No resubmission. The first receipt must win even though a new
        # reservation against today's zero stock would be declined.
        with restart() as base:
            pending(base, 6)
            first, second = receipt_check(['reserve', 'release'], 3)
            assert first[0] == second[0] and first[1] != second[1]
            assert sql("SELECT body->>'released' FROM cohesive.entities WHERE root='example/reservation'") == 'true'
        assert sql("SELECT count(*) FROM cohesive.command_intents") == '2'

        conflict.set()
        with restart() as base:
            # One startup probe and repeated attempts at receipt adoption.
            until(lambda: conflicting_reads >= 3)
            assert check.send(base, 'GET', admission['resultUrl'], 202) is None
            assert sql("SELECT jsonb_array_length(history) FROM cohesive.invocations") == '6'
        conflict.clear()

        # A confirmed remote correction can also lose its coordinator append.
        interrupt_journal(sql, "jsonb_array_length(NEW.history) = 7")
        with restart() as base:
            until(lambda: sql("SELECT is_called FROM interrupted") == 't')
            assert check.send(base, 'GET', admission['resultUrl'], 202) is None
            receipt_check(['reserve', 'release'], 3)
        sql("DROP TRIGGER interrupt ON cohesive.invocations")
        with restart() as base:
            outcome = until(lambda: check.send(base, 'GET', admission['resultUrl'], (200, 202)))
            assert outcome == dict(status='Rejected', outcome='OrderRejected'), outcome
            assert check.send(base, 'POST', '/fulfillment', 202, body) == admission
            receipt_check(['reserve', 'release'], 3)

            # Rejection also needs evidence. It earns no correction.
            admission = check.send(base, 'POST', '/fulfillment', 202,
                                   dict(body, requestId='decline', orderId='B', quantity=4))
            pending(base, 2)
            assert not receipt_check(['reserve', 'release', 'reserve'], 3)[-1][2]['decision']['applied']
        with restart() as base:
            result = until(lambda: check.send(base, 'GET', admission['resultUrl'], (200, 202)))
            assert result == dict(status='Rejected', outcome='InsufficientStock'), result
            before_write.set()
            admission = check.send(base, 'POST', '/fulfillment', 202,
                                   dict(body, requestId='done', orderId='B'))
            pending(base, 2)
            receipt_check(['reserve', 'release', 'reserve'], 3)
        # The intent exists but the item has no receipt. Retry the original
        # command once, then lose its reply after publication.
        with restart() as base:
            pending(base, 2)
            receipt_check(['reserve', 'release', 'reserve', 'reserve'], 0)
        with restart() as base:
            result = until(lambda: check.send(base, 'GET', admission['resultUrl'], (200, 202)))
            assert result == dict(status='Submitted', outcome='ReservedAndSubmitted'), result
            receipt_check(['reserve', 'release', 'reserve', 'reserve'], 0)
        assert sql("SELECT count(*) FROM cohesive.receipts WHERE root='example/inventory'") == '0'
        report = json.loads(subprocess.check_output(
            [args.host, 'inspect-infra', mixed], timeout=20,
            env=dict(os.environ, COHESIVE_RESOURCE_primary=url)))
        assert report['deployment']['atomicResources'] == ['inventory'] * 2 + ['primary'] * 3
        print('Recovered independent reserve, reversal, refusal and success across HTTP host crashes')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--bin', type=Path, default=TARGET / 'release')
    parser.add_argument('--emulator', action='store_true', help='use the pinned local Cosmos DB emulator')
    options = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory, (emulator() if options.emulator else nullcontext()) as endpoint:
        exercise(options.bin.resolve(), Path(directory), Gateway(endpoint) if options.emulator else ConditionalItem())
