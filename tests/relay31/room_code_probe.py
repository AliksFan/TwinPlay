"""Exercise .31 directory and .30 relay behavior over isolated loopback TLS."""

import asyncio
from contextlib import asynccontextmanager
import hashlib
import os
from pathlib import Path
import ssl
import subprocess
import sys
import tempfile
from types import SimpleNamespace
from unittest.mock import patch


RELAY = Path(__file__).resolve().parents[2] / "relay"
sys.path.insert(0, str(RELAY))
import server


async def read(reader, size):
    return await asyncio.wait_for(reader.readexactly(size), 6)


async def until(predicate, interval=0.025):
    async def wait():
        while not await predicate():
            await asyncio.sleep(interval)

    await asyncio.wait_for(wait(), 10)


def register_fields(host, guest, code=server.NEW_CODE, descriptor=b""):
    return host + guest + code + len(descriptor).to_bytes(2, "big") + descriptor


def room_id(host):
    return hashlib.sha256(host).digest()


class TLS:
    def __init__(self, directory, legacy_server):
        self.cert = directory / "cert.pem"
        self.key = directory / "key.pem"
        self.db_path = directory / "room-codes.sqlite3"
        self.legacy_server = legacy_server
        self.client_context = ssl.create_default_context(cafile=str(self.cert))
        self.pin = hashlib.sha256(ssl.PEM_cert_to_DER_cert(self.cert.read_text())).hexdigest()
        self.port = 0

    async def connect(self, op, contents):
        reader, writer = await asyncio.open_connection(
            "127.0.0.1", self.port, ssl=self.client_context, server_hostname="relay.test"
        )
        try:
            await server.send(writer, server.MAGIC + op + contents)
        except BaseException:
            await server.close(writer)
            raise
        return reader, writer

    async def check(self, op, contents, expected, size=0):
        reader, writer = await self.connect(op, contents)
        try:
            assert await read(reader, 1) == expected
            return await read(reader, size)
        finally:
            await server.close(writer)

    async def status(self, code):
        reader, writer = await self.connect(server.RESOLVE_CODE, code)
        try:
            reply = await read(reader, 1)
            if reply == server.OK:
                body = await read(reader, 2 * server.TOKEN_SIZE + 2)
                await read(reader, int.from_bytes(body[-2:], "big"))
            return reply
        finally:
            await server.close(writer)

    @asynccontextmanager
    async def fixture(self):
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(self.cert, self.key)
        reservations = server.CodeReservations(self.db_path)
        relay = server.Relay(8, 64, reservations)
        listener = await asyncio.start_server(
            relay.handle, "127.0.0.1", self.port, ssl=context,
            ssl_handshake_timeout=server.HANDSHAKE_TIMEOUT,
        )
        self.port = listener.sockets[0].getsockname()[1]
        reaper = asyncio.create_task(relay.reap())
        try:
            yield relay
        finally:
            listener.close()
            for identity in list(relay.rooms):
                relay.retire(identity)
            tasks = [reaper, *relay.connections]
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            await listener.wait_closed()
            reservations.close()

    async def start_process(self, with_directory=True):
        args = ["--room-code-db", str(self.db_path)] if with_directory else []
        program = self.legacy_server if not with_directory and self.legacy_server else RELAY / "server.py"
        process = await asyncio.create_subprocess_exec(
            sys.executable, "-B", str(program), "--port", str(self.port),
            "--cert", str(self.cert), "--key", str(self.key), *args,
            stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE,
        )
        try:
            line = await asyncio.wait_for(process.stdout.readline(), 10)
            header = b"TwinPlay relay listening on TCP "
            assert line.startswith(header)
            self.port = int(line[len(header):])
            return process
        except BaseException:
            await stop_process(process)
            raise

    def environment(self):
        return {**os.environ, "TWINPLAY_RELAY_HOST": "127.0.0.1", "TWINPLAY_RELAY_PORT": str(self.port),
                "TWINPLAY_RELAY_CERT_SHA256": self.pin}


async def stop_process(process):
    if process.returncode is None:
        process.terminate()
    await asyncio.wait_for(process.wait(), 6)


async def raw_host(tls, host, guest, code=server.NEW_CODE, descriptor=b""):
    reader, writer = await tls.connect(server.REGISTER_CODE, register_fields(host, guest, code, descriptor))
    try:
        response = await read(reader, 1 + server.CODE_SIZE)
        assert response[:1] == server.OK
        return reader, writer, response[1:]
    except BaseException:
        await server.close(writer)
        raise


async def protocol_checks(tls):
    host, guest, other_host, other_guest = (os.urandom(32) for _ in range(4))
    identity = room_id(host)
    descriptor = b"\x00\xffopaque test descriptor"
    async with tls.fixture() as relay:
        with patch.object(server.secrets, "randbelow", side_effect=[7, 7, 8]):
            primary, other = await asyncio.gather(raw_host(tls, host, guest, descriptor=descriptor),
                                                  raw_host(tls, other_host, other_guest))
        _, writer, code = primary
        _, other_writer, other_code = other
        assert {code, other_code} == {b"00000007", b"00000008"}
        response = identity + guest + len(descriptor).to_bytes(2, "big") + descriptor
        results = await asyncio.gather(*(tls.check(server.RESOLVE_CODE, code, server.OK, len(response))
                                         for _ in range(24)))
        assert all(result == response for result in results)
        room = relay.rooms[identity]
        assert not room.guests and not room.offers
        for supplied, expected in [(b"99999999", server.UNAVAILABLE), (b"00bad000", server.INVALID)]:
            await tls.check(server.RESOLVE_CODE, supplied, expected)
        for supplied, credential in [(other_code, guest), (code, other_guest)]:
            await tls.check(server.REGISTER_CODE, register_fields(host, credential, supplied), server.INVALID)
        await tls.check(server.REGISTER_CODE, host + guest + code + b"\x10\x01", server.INVALID)
        await tls.check(server.REVOKE_CODE, other_host + other_guest + code, server.INVALID)
        print("PASS parallel allocations, forced collision, leading zeros, malformed and unauthorized requests")
        print("PASS 24 concurrent lookups disclose only guest capability and open no relay streams")

        pending = await asyncio.gather(*(tls.connect(server.JOIN, identity + guest)
                                         for _ in range(server.MAX_GUESTS)))

        async def full():
            return len(room.offers) == server.MAX_GUESTS

        await until(full)
        assert len(room.guests) == server.MAX_GUESTS
        await tls.check(server.JOIN, identity + guest, server.BUSY)
        assert await tls.check(server.RESOLVE_CODE, code, server.OK, len(response)) == response
        assert len(room.guests) == len(room.offers) == server.MAX_GUESTS
        await server.close(writer)
        for reader, connection in pending:
            assert not await asyncio.wait_for(reader.read(), 6)
            await server.close(connection)
        await tls.check(server.RESOLVE_CODE, code, server.UNAVAILABLE)
        _, writer, resumed = await raw_host(tls, host, guest, code)
        assert resumed == code
        await tls.check(server.RESOLVE_CODE, code, server.OK, 66)
        await server.send(writer, server.END)
        await asyncio.wait_for(writer.wait_closed(), 6)
        await tls.check(server.RESOLVE_CODE, code, server.UNAVAILABLE)
        await tls.check(server.JOIN, identity + guest, server.ENDED)
        await tls.check(server.REVOKE_CODE, host + guest + code, server.OK)
        print("PASS lookup remains available at the .30 guest limit and consumes no slot")
        print("PASS control detach hides code, re-register restores it, END removes it")

        with patch.object(server, "RESUME_GRACE", 0.1):
            await server.close(other_writer)

            async def expired():
                return room_id(other_host) not in relay.rooms

            await until(expired)
            await tls.check(server.RESOLVE_CODE, other_code, server.UNAVAILABLE)
            await tls.check(server.REVOKE_CODE, other_host + other_guest + other_code, server.OK)
        print("PASS detached expiry removes live state and owner can revoke through a separate connection")

    async with tls.fixture():
        await tls.check(server.RESOLVE_CODE, code, server.UNAVAILABLE)
        await tls.check(server.RESOLVE_CODE, other_code, server.UNAVAILABLE)
        await tls.check(server.REGISTER_CODE, register_fields(host, guest, code), server.ENDED)
        await tls.check(server.REGISTER_CODE, register_fields(other_host, other_guest, other_code), server.ENDED)
        await tls.check(server.REGISTER, host + guest, server.INVALID)
        with patch.object(server.secrets, "randbelow", side_effect=[int(code), int(other_code), 99]):
            _, writer, new_code = await raw_host(tls, os.urandom(32), os.urandom(32))
        assert new_code == b"00000099"
        await server.close(writer)
        print("PASS restart preserves revocations and a retired code cannot be reassigned")


async def budget_checks(tls):
    async with tls.fixture() as relay:
        clock = SimpleNamespace(monotonic=lambda: 120)
        with patch.object(server, "time", clock):
            for _ in range(60):
                await tls.check(server.RESOLVE_CODE, b"99999999", server.UNAVAILABLE)
            await tls.check(server.RESOLVE_CODE, b"99999999", server.BUSY)
            assert len(relay.lookup_budget.sources) == 1
            clock.monotonic = lambda: 180
            await tls.check(server.RESOLVE_CODE, b"99999999", server.UNAVAILABLE)
            # Shorten the aggregate limit to test it independently of the per-source limit.
            relay.lookup_budget = server.RequestBudget(per_source=10, total=2)
            for _ in range(2):
                await tls.check(server.RESOLVE_CODE, b"99999999", server.UNAVAILABLE)
            await tls.check(server.RESOLVE_CODE, b"99999999", server.BUSY)
            relay.allocation_budget = server.RequestBudget(per_source=1, total=2)
            host, guest = os.urandom(32), os.urandom(32)
            _, writer, code = await raw_host(tls, host, guest)
            await tls.check(server.REGISTER_CODE, register_fields(os.urandom(32), guest), server.BUSY)
            _, resumed, returned = await raw_host(tls, host, guest, code)
            assert returned == code
            await server.close(writer)
            await server.close(resumed)
    print("PASS per-source and aggregate lookup limits and allocation limit permit existing owners to resume")


async def guest_probe(harness, tls, *args):
    process = await asyncio.create_subprocess_exec(harness, "guest", *args, env=tls.environment())
    try:
        assert await asyncio.wait_for(process.wait(), 15) == 0
    finally:
        await stop_process(process)


async def host_command(process, command):
    process.stdin.write(command + b"\n")
    await process.stdin.drain()
    return int(await asyncio.wait_for(process.stdout.readline(), 8))


async def process_checks(tls, harness):
    relay_process = await tls.start_process()
    host_process = None
    relay_logs = []
    try:
        host_process = await asyncio.create_subprocess_exec(
            harness, "host", env=tls.environment(), stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE
        )
        line = await asyncio.wait_for(host_process.stdout.readline(), 15)
        code, invitation = line.decode("ascii").strip().split()
        assert len(code) == 8 and code.isascii() and code.isdigit()
        await guest_probe(harness, tls, "malformed")
        await guest_probe(harness, tls, "resolve", code, invitation)
        assert await host_command(host_process, b"count") == 0
        await guest_probe(harness, tls, "join", code, invitation)
        assert await host_command(host_process, b"count") == 1
        print("PASS independent .NET host and guest normalize spaces, look up 4096 bytes, then join once and relay data")

        await stop_process(relay_process)
        relay_logs.extend(await relay_process.communicate())
        await guest_probe(harness, tls, "offline", code)
        relay_process = await tls.start_process(with_directory=False)
        await guest_probe(harness, tls, "unsupported", code)
        attempts = await host_command(host_process, b"attempts")

        async def retried():
            return await host_command(host_process, b"attempts") >= attempts + 2

        await until(retried)
        await stop_process(relay_process)
        relay_logs.extend(await relay_process.communicate())
        relay_process = await tls.start_process()

        async def resumed():
            return await tls.status(code.encode("ascii")) == server.OK

        await until(resumed, interval=0.25)
        await guest_probe(harness, tls, "resume-join", code, invitation)
        assert await host_command(host_process, b"count") == 2
        assert await host_command(host_process, b"close") == 2

        async def hidden():
            return await tls.status(code.encode("ascii")) == server.UNAVAILABLE

        await until(hidden)
        await guest_probe(harness, tls, "unavailable", code)
        host_process.stdin.write(b"exit\n")
        await host_process.stdin.drain()
        assert await asyncio.wait_for(host_process.wait(), 6) == 0
        await stop_process(relay_process)
        relay_logs.extend(await relay_process.communicate())
        assert all(code.encode("ascii") not in log and invitation.encode("ascii") not in log
                   for log in relay_logs)
        rollback = "the .30 server" if tls.legacy_server else "directory-disabled mode"
        print(f"PASS rollback to {rollback} and re-upgrade restores the code, descriptor and relay")
        print("PASS offline, closed, and directory-disabled errors are distinct and service logs omit room credentials")
    finally:
        if host_process is not None:
            await stop_process(host_process)
        await stop_process(relay_process)


async def run(tls, harness):
    errors = []
    asyncio.get_running_loop().set_exception_handler(lambda _, context: errors.append(context["message"]))
    await protocol_checks(tls)
    await budget_checks(tls)
    await process_checks(tls, harness)
    assert not errors, errors


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="twinplay-room-code-") as temporary:
        directory = Path(temporary)
        subprocess.run(
            [sys.argv[2], "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2",
             "-subj", "/CN=relay.test", "-addext", "subjectAltName=DNS:relay.test",
             "-out", str(directory / "cert.pem"), "-keyout", str(directory / "key.pem")],
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True,
        )
        legacy_server = Path(sys.argv[3]) if len(sys.argv) > 3 else None
        asyncio.run(run(TLS(directory, legacy_server), sys.argv[1]))
