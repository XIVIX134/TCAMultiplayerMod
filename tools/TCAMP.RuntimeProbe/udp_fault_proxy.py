"""Loopback-only wire fault injection. A separate socket/port preserves each peer's identity."""
import argparse
import heapq
import json
import random
import select
import socket
import threading
import time
from pathlib import Path


class Proxy:
    def __init__(self, directory, server_port, ports):
        self.directory = Path(directory).resolve()
        self.directory.mkdir(parents=True, exist_ok=True)
        self.server = ('127.0.0.1', server_port)
        self.sockets = []
        self.clients = {}
        self.queue = []
        self.sequence = 0
        self.pending_bytes = 0
        self.random = random.Random(25143682)
        self.control = {}
        self.stats = dict(forwarded=0, dropped=0, duplicated=0, reordered=0, queued=0, socket_errors=0)
        self.last_delivered = {}
        self.stopping = threading.Event()
        for port in ports:
            sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            sock.bind(('127.0.0.1', port))
            sock.setblocking(False)
            if hasattr(socket, 'SIO_UDP_CONNRESET'):
                sock.ioctl(socket.SIO_UDP_CONNRESET, False)
            self.sockets.append(sock)

    def run(self):
        next_control = next_stats = 0
        with (self.directory / 'proxy-events.jsonl').open('a', encoding='utf-8', buffering=1) as log:
            try:
                while not self.stopping.is_set():
                    now = time.monotonic()
                    if now >= next_control:
                        next_control = now + .05
                        try:
                            self.control = json.loads((self.directory / 'control.json').read_text(encoding='utf-8-sig'))
                        except (FileNotFoundError, json.JSONDecodeError, PermissionError):
                            pass
                        if self.control.get('stop'):
                            break
                    ready, _, _ = select.select(self.sockets, [], [], .005)
                    for sock in ready:
                        try:
                            data, sender = sock.recvfrom(65535)
                        except OSError:
                            self.stats['socket_errors'] += 1
                            continue
                        if sender == self.server:
                            target = self.clients.get(sock)
                        else:
                            self.clients[sock] = sender
                            target = self.server
                        if target is None:
                            continue
                        port = str(sock.getsockname()[1])
                        rule = self.control.get('links', {}).get(port, self.control)
                        loss = max(0, min(1, float(rule.get('loss', 0))))
                        if time.time() < float(rule.get('drop_until', 0)) or self.random.random() < loss:
                            self.stats['dropped'] += 1
                            continue
                        delay = max(0, min(2000, float(rule.get('delay_ms', 0))))
                        jitter = max(0, min(1000, float(rule.get('jitter_ms', 0))))
                        delay = max(0, delay + self.random.uniform(-jitter, jitter)) / 1000
                        copies = 2 if self.random.random() < max(0, min(1, float(rule.get('duplicate', 0)))) else 1
                        self.stats['duplicated'] += copies - 1
                        for copy in range(copies):
                            if self.pending_bytes + len(data) > 4 * 1024 * 1024 or len(self.queue) >= 16384:
                                self.stats['dropped'] += 1
                                continue
                            self.sequence += 1
                            due = now + delay + copy * .003
                            heapq.heappush(self.queue, (due, self.sequence, sock, target, data))
                            self.pending_bytes += len(data)
                    now = time.monotonic()
                    while self.queue and self.queue[0][0] <= now:
                        _, sequence, sock, target, data = heapq.heappop(self.queue)
                        self.pending_bytes -= len(data)
                        try:
                            sock.sendto(data, target)
                            key = (sock, target)
                            previous = self.last_delivered.get(key, 0)
                            if sequence < previous:
                                self.stats['reordered'] += 1
                            self.last_delivered[key] = max(previous, sequence)
                            self.stats['forwarded'] += 1
                        except OSError:
                            self.stats['socket_errors'] += 1
                    if now >= next_stats:
                        next_stats = now + 1
                        self.stats['queued'] = len(self.queue)
                        log.write(json.dumps(dict(self.stats, utc=time.time(), control=self.control)) + '\n')
            finally:
                for sock in self.sockets:
                    sock.close()


def self_test(directory):
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as server, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as client:
        server.bind(('127.0.0.1', 0))
        client.bind(('127.0.0.1', 0))
        server.settimeout(1)
        client.settimeout(1)
        proxy = Proxy(directory, server.getsockname()[1], [0])
        address = proxy.sockets[0].getsockname()
        worker = threading.Thread(target=proxy.run)
        worker.start()
        try:
            client.sendto(b'hello', address)
            data, reply = server.recvfrom(100)
            assert data == b'hello'
            server.sendto(b'ack', reply)
            assert client.recvfrom(100)[0] == b'ack'
            (proxy.directory / 'control.json').write_text(json.dumps({'loss': 1}), encoding='utf-8')
            time.sleep(.1)
            client.sendto(b'must drop', address)
            server.settimeout(.15)
            try:
                server.recvfrom(100)
                raise AssertionError('Proxy failed to drop a datagram')
            except socket.timeout:
                pass
            (proxy.directory / 'control.json').write_text(json.dumps({'delay_ms': 40, 'duplicate': 1}), encoding='utf-8')
            time.sleep(.1)
            server.settimeout(1)
            started = time.monotonic()
            client.sendto(b'duplicate', address)
            assert server.recvfrom(100)[0] == b'duplicate'
            assert time.monotonic() - started >= .03
            assert server.recvfrom(100)[0] == b'duplicate'
            assert proxy.stats['dropped'] >= 1 and proxy.stats['duplicated'] >= 1
            print('PASS real loopback forwarding, reverse ACK, complete loss, delay, and duplication')
        finally:
            proxy.stopping.set()
            worker.join(timeout=2)
            assert not worker.is_alive()


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--directory', required=True)
    parser.add_argument('--server-port', type=int, default=17843)
    parser.add_argument('--ports', type=int, nargs='+', default=[17844, 17845])
    parser.add_argument('--self-test', action='store_true')
    options = parser.parse_args()
    if options.self_test:
        self_test(options.directory)
    else:
        Proxy(options.directory, options.server_port, options.ports).run()
