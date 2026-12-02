"""Exercise the .NET Framework adapter and relay on an isolated TLS loopback."""

import asyncio
import base64
import hashlib
import os
from pathlib import Path
import socket
import ssl
import subprocess
import sys
import tempfile


RELAY_DIRECTORY = Path(__file__).resolve().parents[2] / "relay"
sys.path.insert(0, str(RELAY_DIRECTORY))
import server


async def until(condition, seconds=5):
    deadline = asyncio.get_running_loop().time() + seconds
    while not condition():
        if asyncio.get_running_loop().time() > deadline:
            raise AssertionError("relay condition did not occur before the deadline")
        await asyncio.sleep(0.01)


class Fixture:
    def __init__(self, cert, key):
        self.context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        self.context.minimum_version = ssl.TLSVersion.TLSv1_2
        self.context.load_cert_chain(cert, key)
        self.client_context = ssl.create_default_context(cafile=str(cert))
        self.pin = hashlib.sha256(ssl.PEM_cert_to_DER_cert(cert.read_text())).hexdigest()
        self.port = 0

    async def start(self):
        self.relay = server.Relay(8, 64)
        self.listener = await asyncio.start_server(self.relay.handle, "127.0.0.1", self.port,
                                                   ssl=self.context, limit=server.BUFFER_SIZE,
                                                   ssl_handshake_timeout=server.HANDSHAKE_TIMEOUT)
        self.port = self.listener.sockets[0].getsockname()[1]
        self.reaper = asyncio.create_task(self.relay.reap())

    async def stop(self):
        self.listener.close()
        for room_id in list(self.relay.rooms):
            self.relay.retire(room_id)
        active = [self.reaper, *self.relay.connections]
        for task in active:
            task.cancel()
        await asyncio.gather(*active, return_exceptions=True)
        await self.listener.wait_closed()

    async def request(self, op, first, second):
        reader, writer = await asyncio.open_connection("127.0.0.1", self.port, ssl=self.client_context,
                                                       server_hostname="relay.test")
        try:
            await server.send(writer, server.MAGIC + op + first + second)
            reply = await asyncio.wait_for(reader.readexactly(1), 5)
            return writer, reply
        except BaseException:
            await server.close(writer)
            raise

    async def check_reply(self, op, first, second, expected):
        writer, reply = await self.request(op, first, second)
        await server.close(writer)
        assert reply == expected, "unexpected relay route or authentication result"


def decode_invitation(value):
    assert value.startswith("TPR1.")
    payload = base64.urlsafe_b64decode(value[5:] + "==")
    return payload[:32], payload[32:]


async def expiry_check(fixture):
    server.RESUME_GRACE = 0.1
    host = os.urandom(32)
    guest = os.urandom(32)
    room = hashlib.sha256(host).digest()
    writer, reply = await fixture.request(server.REGISTER, host, guest)
    assert reply == server.OK and room in fixture.relay.rooms
    pending = asyncio.create_task(fixture.request(server.JOIN, room, guest))
    await until(lambda: fixture.relay.rooms[room].offers)
    writer.transport.abort()
    try:
        await pending
    except asyncio.IncompleteReadError:
        pass
    else:
        raise AssertionError("an unpaired guest survived loss of the control connection")
    await until(lambda: not fixture.relay.rooms and not fixture.relay.connections and not fixture.relay.ended)
    await fixture.check_reply(server.JOIN, room, guest, server.UNAVAILABLE)
    print("PASS pending offer, detached room and expired invitation reclaimed", flush=True)


async def run(harness, cert, key):
    background_errors = []
    loop = asyncio.get_running_loop()
    loop.set_exception_handler(lambda _, context: background_errors.append(context.get("message")))
    fixture = Fixture(cert, key)
    await fixture.start()
    process = None
    try:
        environment = {**os.environ, "TWINPLAY_RELAY_HOST": "127.0.0.1",
                       "TWINPLAY_RELAY_PORT": str(fixture.port), "TWINPLAY_RELAY_CERT_SHA256": fixture.pin}
        process = await asyncio.create_subprocess_exec(harness, env=environment, stdin=asyncio.subprocess.PIPE,
                                                       stdout=asyncio.subprocess.PIPE)
        while True:
            line = (await asyncio.wait_for(process.stdout.readline(), 30)).decode("ascii").strip()
            if not line:
                break
            if line.startswith("PASS "):
                print(line, flush=True)
                continue
            if line.startswith("AUTH "):
                primary, other = map(decode_invitation, line.split()[1:])
                room_id, guest_token = primary
                other_id, other_token = other
                await fixture.check_reply(server.JOIN, room_id, other_token, server.UNAVAILABLE)
                await fixture.check_reply(server.JOIN, other_id, guest_token, server.UNAVAILABLE)
                await fixture.check_reply(server.PAIR, room_id, bytes(server.OFFER_SIZE), server.UNAVAILABLE)
                await fixture.check_reply(server.PAIR, guest_token, bytes(server.OFFER_SIZE), server.UNAVAILABLE)
                await fixture.check_reply(server.REGISTER, room_id, guest_token, server.OK)
                assert hashlib.sha256(room_id).digest() in fixture.relay.rooms
                await fixture.check_reply(server.REGISTER, guest_token, room_id, server.OK)
                assert hashlib.sha256(guest_token).digest() in fixture.relay.rooms
                assert not fixture.relay.rooms[room_id].guests and not fixture.relay.rooms[other_id].guests
                print("PASS cross-room token substitution and guest credentials for the original host role rejected", flush=True)
            elif line == "MARK_HEALTHY":
                healthy = set(fixture.relay.rooms[room_id].guests)
                assert len(healthy) == 2
            elif line == "PREPARE_SLOW_PAIR":
                (slow,) = fixture.relay.rooms[room_id].guests - healthy
                session_socket = slow.writer.get_extra_info("socket")
                session_socket.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 4096)
            elif line == "WAIT_FOR_SLOW_WRITE":
                await until(lambda: slow.writer.transport.get_write_buffer_size() > server.BUFFER_SIZE, 3)
            elif line == "DROP_CONTROL":
                fixture.relay.rooms[room_id].control.transport.abort()
            elif line == "RESTART":
                await fixture.stop()
                await fixture.start()
            elif line == "CHECK_CLEANUP":
                await until(lambda: not fixture.relay.rooms and not fixture.relay.connections)
                assert set(fixture.relay.ended) == {room_id, other_id}
            else:
                raise AssertionError("probe sent an unknown instruction")
            process.stdin.write(b"OK\n")
            await process.stdin.drain()
        assert await process.wait() == 0, "Framework transport probe failed"
        await expiry_check(fixture)
    finally:
        if process is not None and process.returncode is None:
            process.kill()
            await process.wait()
        await fixture.stop()
    assert not background_errors, f"relay logged background errors: {background_errors}"


async def cli_smoke(cert, key):
    fixture = Fixture(cert, key)
    process = await asyncio.create_subprocess_exec(
        sys.executable, "-B", str(RELAY_DIRECTORY / "server.py"), "--port", "0",
        "--cert", str(cert), "--key", str(key), stdout=asyncio.subprocess.PIPE)
    try:
        ready = await asyncio.wait_for(process.stdout.readline(), 10)
        assert ready.startswith(b"TwinPlay relay listening on TCP ")
        fixture.port = int(ready.split()[-1])
        host, guest = os.urandom(32), os.urandom(32)
        writer, reply = await fixture.request(server.REGISTER, host, guest)
        assert reply == server.OK
        await server.send(writer, server.END)
        await server.close(writer)
        await fixture.check_reply(server.JOIN, hashlib.sha256(host).digest(), guest, server.ENDED)
    finally:
        if process.returncode is None:
            process.terminate()
        await process.wait()
    print("PASS production command-line entry point with TLS register and end", flush=True)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="TwinPlay-relay-test-") as directory:
        cert, key = Path(directory, "cert.pem"), Path(directory, "key.pem")
        subprocess.run([sys.argv[2], "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                        "-subj", "/CN=relay.test", "-addext", "subjectAltName=DNS:relay.test",
                        "-keyout", str(key), "-out", str(cert)], check=True, capture_output=True)
        asyncio.run(cli_smoke(cert, key))
        asyncio.run(run(sys.argv[1], cert, key))
