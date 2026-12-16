"""Offline example qualification plus optional loopback-only Cosmos emulator test."""
import argparse
import base64
from contextlib import contextmanager
from email.utils import formatdate
import hashlib
import hmac
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from threading import Thread
import time
from urllib.parse import quote

ROOT = Path(__file__).resolve().parents[2]
TARGET = ROOT / 'rust/target'
BIN = TARGET / 'release/examples'
sys.path.insert(0, str(ROOT / 'rust/examples/fulfillment'))
import check
from Live import temporary_postgres


def encode(data):
    return json.dumps(data, ensure_ascii=False, separators=(',', ':')).encode()


@contextmanager
def serve(handle):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            size = int(self.headers['Content-Length'])
            assert 0 < size <= 2 ** 23
            code, response = handle(self.path, json.loads(self.rfile.read(size)))
            body = encode(response)
            self.send_response(code)
            self.send_header('Content-Type', 'application/json')
            self.send_header('Content-Length', str(len(body)))
            try:
                self.end_headers()
                self.wfile.write(body)
            except (BrokenPipeError, ConnectionResetError):
                pass  # The timeout case intentionally abandons the response.

    with ThreadingHTTPServer(('127.0.0.1', 0), Handler) as host:
        worker = Thread(target=host.serve_forever, daemon=True)
        worker.start()
        try:
            yield str(host.server_port)
        finally:
            host.shutdown()
            worker.join()


def freight():
    spec = json.loads((TARGET / 'freight-http.json').read_bytes())
    calls = []
    provider = dict(id='routing/local', revision=1)
    delay = 0

    def route(path, body):
        assert path == '/v1/distance'
        assert body == dict(provider=provider, dataset='routes-v1', input=dict(origin='SEA', middle='OLM', destination='PDX'))
        calls.append(body)
        status, reply = response
        if delay:
            time.sleep(delay)
        return status, dict({'provider': provider}, **reply)

    with serve(route) as port:
        def run(doc):
            return subprocess.run([BIN / 'freight_http'], input=encode(doc), timeout=6,
                                  env=dict(os.environ, COHESIVE_ROUTING_PORT=port), capture_output=True)

        for response, expected in [
            ((200, dict(dataset='routes-v1', result=dict(meters=270000))), dict(rateMills=420000, pending=False)),
            ((422, dict(dataset='routes-v1', error=dict(reason='closed'))), dict(problem='closed', pending=False)),
            ((503, dict(dataset='routes-v1', error=dict(reason='outage'))), None),
            ((200, dict(provider=dict(provider, revision=2), dataset='routes-v1', result=dict(meters=1))), None),
            ((200, dict(dataset='other', result=dict(meters=1))), None),
            ((200, dict(dataset='routes-v1', result=dict(meters='bad'))), None),
            ((200, dict(dataset='routes-v1', result=dict(meters=1, extra='x'*5000))), None),
        ]:
            result = run(spec)
            assert (result.returncode == 0) == bool(expected), result.stderr
            state = json.loads(result.stdout)
            assert (expected or dict(pending=True, problem='')).items() <= state.items(), state
        assert len(calls) == 7
        delay = .4
        response = (200, dict(dataset='routes-v1', result=dict(meters=270000)))
        timed_out = run(dict(spec, timeoutMs=100))
        assert timed_out.returncode and json.loads(timed_out.stdout)['pending']
        assert len(calls) == 8
        for edit in (lambda d: d['binding']['offer'].update(provides=['sideEffectFree']),
                     lambda d: d['contract']['target'].update(revision=2),
                     lambda d: d['contract'].update(output=[['miles', 'integer']]),
                     lambda d: d.update(path='/../other')):
            bad = json.loads(encode(spec))
            edit(bad)
            assert run(bad).returncode != 0
        assert len(calls) == 8
    print('Freight HTTP: success, decline, unknown outcomes and pre-dispatch rejection passed')


@contextmanager
def emulator():
    """Use only the disposable emulator and its public development key."""
    def docker(*args):
        return subprocess.check_output(['docker', *args], timeout=100, text=True).strip()

    cid = docker('run', '--pull=never', '--rm', '-d', '-e', 'PROTOCOL=http',
                 '-p', '127.0.0.1::8081', '-p', '127.0.0.1::8080',
                 'mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-EN20260810')
    try:
        def mapped(port):
            return int(docker('port', cid, str(port) + '/tcp').split(':')[-1])
        health = mapped(8080)
        for _ in range(120):
            try:
                client = http.client.HTTPConnection('127.0.0.1', health, timeout=2)
                client.request('GET', '/ready')
                if client.getresponse().status == 200:
                    break
            except OSError:
                pass
            finally:
                client.close()
            time.sleep(.5)
        else:
            raise RuntimeError('Cosmos emulator did not become ready')
        yield mapped(8081)
    finally:
        docker('rm', '-f', cid)


class Gateway:
    """Test-only transport for point reads and conditional writes on dedicated items.
    No business logic, state cache, or receipt implementation lives in this fixture.
    """
    def __init__(self, port):
        self.port = port
        source = (ROOT / 'eng/materialization-harness/harness.sh').read_text()
        self.key = base64.b64decode(re.search(r'AccountKey=(C2y6y[^;"]+)', source)[1])
        self.call('POST', 'dbs', '', {'id': 'inventory'})
        self.call('POST', 'colls', 'dbs/inventory', dict(id='stock',
                  partitionKey={'paths': ['/partitionKey'], 'kind': 'Hash', 'version': 2}))
        self.base = 'dbs/inventory/colls/stock'
        self.item = self.base + '/docs/aggregate'
        self.reads = 0
        self.fault = None
        self.lose_reply = False

    def call(self, verb, kind, resource, body=None, etag=None, partition='local'):
        date = formatdate(usegmt=True)
        signed = f'{verb.lower()}\n{kind}\n{resource}\n{date.lower()}\n\n'.encode()
        mac = base64.b64encode(hmac.digest(self.key, signed, 'sha256')).decode()
        headers = {'x-ms-date': date, 'x-ms-version': '2018-12-31',
                   'Authorization': quote('type=master&ver=1.0&sig=' + mac, safe=''),
                   'Content-Type': 'application/json'}
        if kind == 'docs':
            headers['x-ms-documentdb-partitionkey'] = json.dumps([partition], separators=(',', ':'))
        if etag is not None:
            headers['If-Match'] = etag
        url = resource
        if verb == 'POST':
            url = (resource + '/' if resource else '') + kind
        client = http.client.HTTPConnection('127.0.0.1', self.port, timeout=10)
        try:
            client.request(verb, '/' + url, encode(body) if body else None, headers)
            response = client.getresponse()
            raw = response.read()
            assert response.status in (200, 201, 404, 409, 412), (verb, url, response.status, raw[:240])
            return response.status, json.loads(raw) if raw else {}
        finally:
            client.close()

    def read(self, partition='local', item='aggregate'):
        self.reads += 1
        code, doc = self.call('GET', 'docs', self.base + '/docs/' + item, partition=partition)
        return doc if code == 200 else None

    def __call__(self, path, body):
        address = dict(body if path == '/read' else body['address'])
        partition = address.pop('partition')
        name = address.pop('item', 'aggregate')
        if name not in ('directory', 'aggregate') or address != dict(
                database='inventory', container='stock',
                provider=dict(id='cosmos/local', revision=1), connection='inventory'):
            return 400, {}
        if path == '/read':
            document = self.read(partition, name)
            if document is None:
                return 404, {}
            if self.fault and name == 'aggregate':
                return self.fault(partition, document)
            return 200, dict(etag=document['_etag'], value=document['value'])
        assert path == '/write'
        etag = body['etag']
        item = dict(id=name, partitionKey=partition, value=body['value'])
        code, _ = self.call('POST' if etag is None else 'PUT', 'docs',
                            self.base if etag is None else self.base + '/docs/' + name, item, etag, partition)
        if self.lose_reply and code == 200:
            self.lose_reply = False
            return 503, {}  # Provider committed but the client sees an ambiguous outcome.
        return (200, dict(committed=True)) if code in (200, 201) else (code, {})


def mixed(evals):
    for profile in ('mixed', 'bysku', 'byscopesku'):
        exercise_mixed(evals, profile)


def exercise_mixed(evals, profile):
    args = argparse.Namespace(host=BIN.parent / 'cohesive-runtime', artifact=TARGET / f'{profile}.cohesive')
    slot = 0 if profile == 'mixed' else 1
    primary = json.loads((TARGET / 'benchmark.cohesive').read_bytes())
    secondary = json.loads(args.artifact.read_bytes())
    assert primary['model']['program'] == secondary['model']['program']
    assert primary['sha256'] != secondary['sha256']
    with tempfile.TemporaryDirectory() as directory, emulator() as endpoint:
        tmp = Path(directory)
        gateway = Gateway(endpoint)
        with serve(gateway) as port, temporary_postgres('postgres:17-alpine') as (url, sql):
            env = dict(os.environ, COHESIVE_RESOURCE_primary=url, COHESIVE_RESOURCE_inventory=port)
            def inspect(path):
                return subprocess.run([args.host, 'inspect-infra', path], env=env,
                                      timeout=8, capture_output=True)

            def reject(edit, reason):
                payload = json.loads(args.artifact.read_bytes())['model']
                edit(payload['infrastructure'], payload['witnesses'])
                bad = tmp / 'bad.cohesive'
                bad.write_bytes(encode(dict(sha256=hashlib.sha256(encode(payload)).hexdigest(), model=payload)))
                result = inspect(bad)
                assert result.returncode and reason in result.stderr, result.stderr
            reject(lambda i, w: i.update(imports=[dict(i['imports'][1], mode='upsert')]),
                   b'single PostgreSQL authority')
            # Even retaining every remote receipt does not qualify this placement
            # for the single-authority serial journal.
            reject(lambda i, w: i.update(processes={"postgresJournal": "primary"},
                                         admission={"capacity": 1000}), b'schedulerUnavailable')
            reject(lambda i, w: i['placements'][slot].update(independent=[]), b'explicit independent')
            reject(lambda i, w: i['placements'][slot]['independent'][0].update(revision=99), b'explicit independent')
            reject(lambda i, w: i['resources'][1]['cosmos'].update(rows=0), b'invalid secondary')
            reject(lambda i, w: i['placements'][slot]['subject'].update(revision=99), b'incompatible')
            reject(lambda i, w: i['resources'][1]['cosmos']['offer'].update(
                provides=['conditionalReceipt', 'boundedRead']), b'retainedReceipts')
            reject(lambda i, w: i['placements'].append(i['placements'][slot]), b'ambiguous placement')
            reject(lambda i, w: i['resources'].append(i['resources'][1]), b'duplicate resource')
            reject(lambda i, w: i['placements'][slot].update(resource='lost'), b'missing resource')
            reject(lambda i, w: i.update(placements=[]), b'unused resource')
            reject(lambda i, w: w.pop(), b'witness mismatch')
            reject(lambda i, w: w[2].update(resource='primary'), b'witness mismatch')
            reject(lambda i, w: w[2].update(strategy='transaction'), b'witness mismatch')
            missing = env.copy()
            del missing['COHESIVE_RESOURCE_inventory']
            result = subprocess.run([args.host, 'inspect-infra', args.artifact], env=missing,
                                    timeout=8, capture_output=True)
            assert result.returncode and b'missing Cosmos connection' in result.stderr
            assert not gateway.reads
            run = check.visible(evals, tmp)
            os.environ['COHESIVE_RESOURCE_inventory'] = port
            seed = run('--seed')
            keys = [row['sku'] for row in seed['inventory']]
            partitions = {'mixed': ['local'], 'bysku': keys,
                          'byscopesku': [encode(['local', k]).decode() for k in keys]}[profile]
            with check.serve(args, tmp, url, seed) as base:
                stale = gateway.read(partitions[0])
                assert stale and stale['partitionKey'] == partitions[0]
                if profile != 'mixed':
                    assert gateway.read('local', 'directory')['value']['keys'] == keys
                    assert sql("SELECT bool_and(route=ARRAY[key]) FROM cohesive.entities WHERE root='example/order'") == 't'
                    assert sql("SELECT bool_and(route=ARRAY['local',key]) FROM cohesive.entities WHERE root='example/reservation'") == 't'
                answers = run(base)
                print(f'Mixed PostgreSQL/Cosmos {profile} public G0 passed ({len(answers)} observations)')
            result = inspect(args.artifact)
            assert result.returncode == 0, result.stderr
            report = json.loads(result.stdout)
            assert report['deployment']['witnesses'] == secondary['model']['witnesses']
            item, = report['secondary']
            assert item['subject'] == 'example/inventory' and item['resource'] == 'inventory'
            assert item['rule']['assumptions'] and 'retainedReceipts' in item['rule']['features']
            assert sql("SELECT count(*) FROM cohesive.entities WHERE root='example/inventory';") == '0'
            assert sql("SELECT count(*) FROM cohesive.receipts WHERE root='example/inventory';") == '0'
            assert int(sql("SELECT count(*) FROM cohesive.receipts;")) > 0
            docs = [gateway.read(k) for k in partitions]
            receipts = [r for d in docs for r in d['value']['receipts']]
            assert receipts and all(r['root']=='example/inventory' for _, _, r in receipts)
            for index, (partition, doc) in enumerate(zip(partitions, docs)):
                assert doc['partitionKey'] == partition
                payload = doc['value']
                assert payload['version'] == len(payload['receipts']) + 1
                if profile != 'mixed':
                    (key, row), = payload['rows']
                    assert key == row['sku'] == keys[index]
                    assert all(r['key'] == key for _, _, r in payload['receipts'])
            code, _ = gateway.call('PUT', 'docs', gateway.item,
                dict(id='aggregate', partitionKey=partitions[0], value=stale['value']),
                stale['_etag'], partitions[0])
            assert code == 412 and gateway.read(partitions[0]) == docs[0], code
            print(f"Verified partition count {len(docs)}, {len(receipts)} remote receipts and stale ETag rejection")
            gateway.lose_reply = True
            check.qualify("live_mixed_replay", url, args.artifact)
            after = [gateway.read(k) for k in partitions]
            assert not gateway.lose_reply
            assert sum(d['value']['version'] for d in after) == sum(d['value']['version'] for d in docs) + 1
            if profile != 'mixed':
                # A directory member cannot disappear, resolve to a sibling,
                # or change between the two passes of a bounded scan.
                for mode, reason in [('missing', b'read unavailable'), ('sibling', b'wrong Cosmos scope'),
                                     ('changed', b'snapshot changed')]:
                    first_reads = 0

                    def fault(partition, document):
                        nonlocal first_reads
                        if partition == partitions[0]:
                            first_reads += 1
                            if mode == 'missing':
                                return 404, {}
                            if mode == 'sibling':
                                document = after[1]
                            if mode == 'changed' and first_reads == 2:
                                document['_etag'] += '-changed'
                        return 200, dict(etag=document['_etag'], value=document['value'])

                    gateway.fault = fault
                    denied = inspect(args.artifact)
                    assert denied.returncode and reason in denied.stderr, denied.stderr
                gateway.fault = None
                print("Missing, misrouted and changing Cosmos partitions rejected")
            sql("ALTER TABLE cohesive.direct_routes SET UNLOGGED;")
            drift = inspect(args.artifact)
            assert b'loggedInvocations' in drift.stdout, drift.stderr
            print("Verified ambiguous publication, stable replay, route fencing and drift")


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--evals', type=Path, help='also run mixed storage using the pinned G0 suite')
    options = parser.parse_args()
    freight()
    if options.evals:
        mixed(options.evals)
