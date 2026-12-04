"""Exercise .31 directory and .30 relay behavior over isolated loopback TLS."""

import asyncio
from contextlib import asynccontextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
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
            await relay.close_routes()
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


async def wan_checks(tls):
    host, guest, other_host = (os.urandom(32) for _ in range(3))
    identity = room_id(host)

    def field(description):
        return len(description).to_bytes(2, "big") + description

    async def next_offer(reader, expected):
        while True:
            notice = await read(reader, 1 + server.OFFER_SIZE)
            if notice[:1] == server.PULSE:
                await server.send(control_writer, server.PONG)
                continue
            assert notice[:1] == server.WAN_OFFER
            assert await read(reader, 2 + len(expected)) == field(expected)
            return notice[1:]

    async with tls.fixture() as relay:
        control, control_writer = await tls.connect(server.REGISTER_WAN, register_fields(host, guest))
        try:
            assert await read(control, 1) == server.OK
            code = await read(control, server.CODE_SIZE)
            lookup = identity + guest + field(b"")
            assert await tls.check(server.RESOLVE_CODE, code, server.OK, len(lookup)) == lookup
            assert await tls.check(server.RESOLVE_WAN, code, server.OK, len(lookup) + 1) == lookup + b"\x01"
            offer = b"sample ICE offer"
            answer = b"sample ICE answer"
            await tls.check(server.WAN_OFFER, identity + bytes(32) + field(offer), server.UNAVAILABLE)
            await tls.check(server.WAN_OFFER, identity + guest + field(b"\xff"), server.INVALID)
            signal, signal_writer = await tls.connect(server.WAN_OFFER, identity + guest + field(offer))
            try:
                token = await next_offer(control, offer)
                await tls.check(server.WAN_ANSWER, other_host + token + field(answer), server.UNAVAILABLE)
                await tls.check(server.WAN_ANSWER, host + token + field(answer), server.OK)
                assert await read(signal, 1 + 2 + len(answer)) == server.OK + field(answer)
                await tls.check(server.WAN_ANSWER, host + token + field(answer), server.UNAVAILABLE)
            finally:
                await server.close(signal_writer)
            room = relay.rooms[identity]
            assert not room.guests and not room.offers and not room.wan_offers
            print("PASS old and new lookup headers, both room credentials, one-use signaling, and no relay pair")

            _, signal_writer = await tls.connect(server.WAN_OFFER, identity + guest + field(offer))
            token = await next_offer(control, offer)
            await server.close(signal_writer)

            async def no_pending():
                return not room.wan_offers and relay.wan_pending == 0

            await until(no_pending)
            await tls.check(server.WAN_ANSWER, host + token + field(answer), server.UNAVAILABLE)
            with patch.object(server, "WAN_ANSWER_TIMEOUT", 0.25):
                signal, signal_writer = await tls.connect(server.WAN_OFFER, identity + guest + field(offer))
                try:
                    token = await next_offer(control, offer)
                    assert await read(signal, 1) == server.UNAVAILABLE
                    await tls.check(server.WAN_ANSWER, host + token + field(answer), server.UNAVAILABLE)
                finally:
                    await server.close(signal_writer)
            signal, signal_writer = await tls.connect(server.WAN_OFFER, identity + guest + field(offer))
            try:
                await next_offer(control, offer)
                await server.send(control_writer, server.END)
                assert await read(signal, 1) == server.UNAVAILABLE
                assert await tls.status(code) == server.UNAVAILABLE
            finally:
                await server.close(signal_writer)
            print("PASS signaling releases on guest cancellation, timeout, and room closure")
        finally:
            await server.close(control_writer)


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


def frame(message, payload=b""):
    return (1 + len(payload)).to_bytes(4, "little") + bytes([message]) + payload


@asynccontextmanager
async def paired_streams(tls, control, control_writer, host, credentials):
    guest_reader, guest_writer = await tls.connect(server.JOIN, credentials)
    try:
        offer = await read(control, 1 + server.OFFER_SIZE)
        while offer[:1] == server.PULSE:
            await server.send(control_writer, server.PONG)
            offer = await read(control, 1 + server.OFFER_SIZE)
        assert offer[:1] == server.OFFER
        host_reader, host_writer = await tls.connect(server.PAIR, host + offer[1:])
        try:
            assert await read(guest_reader, 1) == await read(host_reader, 1) == server.OK
            yield guest_reader, guest_writer, host_reader, host_writer
        finally:
            await server.close(host_writer)
    finally:
        await server.close(guest_writer)


async def paired_route(tls, control, control_writer, host, credentials, hello, reply, pong):
    async with paired_streams(tls, control, control_writer, host, credentials) as streams:
        guest_reader, guest_writer, host_reader, host_writer = streams
        # Split headers and bodies, while the initial host response also coalesces frames.
        for writer, reader, data in ((guest_writer, host_reader, hello),
                                     (host_writer, guest_reader, reply),
                                     (guest_writer, host_reader, pong)):
            for part in (data[:2], data[2:7], data[7:]):
                if part:
                    await server.send(writer, part)
                    assert await read(reader, len(part)) == part


async def route_capacity_checks(tls):
    host, guest = os.urandom(32), os.urandom(32)
    credentials = room_id(host) + guest
    async with tls.fixture() as relay:
        relay.max_connections = 3
        control, writer, _ = await raw_host(tls, host, guest)
        slow_reports = []
        try:
            for _ in range(server.MAX_ROUTE_CONNECTIONS):
                _, slow_report = await tls.connect(server.REPORT_DIRECT_ROUTE, credentials)
                slow_reports.append(slow_report)

            async def report_pool_full():
                return len(relay.route_connections) == server.MAX_ROUTE_CONNECTIONS

            await until(report_pool_full)
            await tls.check(server.REPORT_DIRECT_ROUTE, credentials, server.BUSY)
            # Control + guest JOIN + host PAIR must fit even while the report body is incomplete.
            async with paired_streams(tls, control, writer, host, credentials) as streams:
                guest_reader, guest_writer, host_reader, host_writer = streams
                assert len(relay.room_connections) == 3 and len(relay.route_connections) == len(slow_reports)
                assert len(relay.connections) == 3 + len(slow_reports)
                await tls.check(server.JOIN, credentials, server.BUSY)
                await server.send(guest_writer, b"guest")
                assert await read(host_reader, 5) == b"guest"
                await server.send(host_writer, b"host")
                assert await read(guest_reader, 4) == b"host"
        finally:
            await asyncio.gather(*(server.close(report) for report in slow_reports))
            await server.close(writer)
        async def slots_released():
            return not (relay.connections or relay.room_connections or relay.route_connections or relay.pending_headers)

        await until(slots_released)
    print(f"PASS {server.MAX_ROUTE_CONNECTIONS} held reports leave the last normal slot for JOIN/PAIR; both pools are bounded")


async def route_checks(tls):
    host, guest = os.urandom(32), os.urandom(32)
    member, relay_member = (os.urandom(16) for _ in range(2))
    credentials = room_id(host) + guest
    direct = server.REPORT_DIRECT_ROUTE
    tick = server.HOST_TICK.pack
    lines = []
    rejected_writes = []

    def output(line, *, flush):
        assert flush
        if not rejected_writes:
            rejected_writes.append(True)
            raise OSError("test log destination outage")
        lines.append(line)

    async with tls.fixture() as relay, captured_route_output(output):
        control, writer, code = await raw_host(tls, host, guest)
        try:
            await tls.check(direct, credentials + member + tick(1) + b"\x02", server.OK)
            # A broken journal mirror no longer loses the acknowledged record.
            assert [(row["host_tick"], row["route"]) for row in server.query_member_routes(tls.db_path)] == [(1, "loopback")]
            await tls.check(direct, room_id(host) + os.urandom(32) + member + tick(2) + b"\x02", server.UNAVAILABLE)
            await tls.check(direct, credentials + member + tick(2) + b"\x05", server.INVALID)
            await tls.check(direct, credentials + bytes(16) + tick(2) + b"\x02", server.INVALID)
            for bad_tick in (float("nan"), float("inf"), -1):
                await tls.check(direct, credentials + member + tick(bad_tick) + b"\x02", server.INVALID)
            # Concurrent replays, including a changed route for the same admission, cannot add rows.
            await tls.check(direct, credentials + member + tick(2) + b"\x02", server.OK)
            await asyncio.gather(tls.check(direct, credentials + member + tick(2) + b"\x02", server.OK),
                                 tls.check(direct, credentials + member + tick(2) + b"\x03", server.INVALID),
                                 tls.check(direct, credentials + member + tick(2) + b"\x04", server.INVALID))
            await tls.check(direct, credentials + member + tick(3) + b"\x03", server.OK)
            await tls.check(direct, credentials + member + tick(4) + b"\x04", server.OK)
            room = relay.rooms[room_id(host)]
            assert not room.guests and not room.offers

            ping = tick(10.001)
            hello = frame(29, b"\x0a\x00\x00\x00" + relay_member + b"\x04test" + os.urandom(16) + b"\0")
            joined = frame(22, b"\x00\x00") + frame(30, b"test roster") + frame(10, b"test state")
            args = (tls, control, writer, host, credentials, hello)
            await paired_route(*args, b"", b"")
            await paired_route(*args, frame(5), frame(7, ping))
            await paired_route(*args, joined + frame(6, ping), frame(7, bytes(8)))
            # Hold the earlier direct report open until this same member's later relay admission.
            late_reader, late_writer = await tls.connect(direct, credentials + relay_member + tick(9.99))
            try:
                heartbeat = tick(15.001)
                await paired_route(*args, joined + frame(6, ping) + frame(6, heartbeat), frame(7, heartbeat) * 2)

                async def relay_saved():
                    return any(row["host_tick"] == 10.001 for row in server.query_member_routes(tls.db_path))

                await until(relay_saved)
                await server.send(late_writer, b"\x02")
                assert await read(late_reader, 1) == server.OK
            finally:
                await server.close(late_writer)
            legacy_hello = frame(25, hello[5:-1] + b"\x01")
            legacy_resume = frame(26) + frame(27, b"legacy roster") + frame(10, b"test state")
            await paired_route(tls, control, writer, host, credentials, legacy_hello,
                               legacy_resume + frame(6, tick(21)), frame(7, tick(21)))
            await tls.check(server.REVOKE_CODE, host + guest + code, server.OK)
            await tls.check(direct, credentials + member + tick(2) + b"\x02", server.UNAVAILABLE)
        finally:
            await server.close(writer)

        async def written():
            return len(lines) >= 6

        await until(written)
    pattern = r"MEMBER_ROUTE time=[0-9T:Z.\-]+ room=([0-9a-f]{32}) member=([0-9a-f]{32}) host_tick=(\S+) route=(\w+)"
    parsed = [re.fullmatch(pattern, line).groups() for line in lines]
    assert [route for _, _, _, route in parsed] == ["loopback", "lan", "radmin", "relay", "loopback", "relay"]
    assert len({room for room, _, _, _ in parsed}) == 1
    assert parsed[0][1] == parsed[1][1] == parsed[2][1] != parsed[3][1] == parsed[4][1] == parsed[5][1]
    ordered = sorted((float(host_tick), route) for _, _, host_tick, route in parsed[3:])
    assert ordered == [(9.99, "loopback"), (10.001, "relay"), (21.0, "relay")]
    assert all(code.decode() not in line and member.hex() not in line
               and relay_member.hex() not in line and room_id(host).hex() not in line for line in lines)
    print("PASS TLS route reports reject wrong credentials, invalid fields and closed rooms, and deduplicate concurrent replays")
    print("PASS paired transport forwards untouched bytes and records only acknowledged admissions, including the legacy room handshake")
    print("PASS the delayed direct report lands after relay but host ticks recover 9.99 loopback -> 10.001 relay -> 21.0 relay")
    print("PASS after a journal write failure the TLS-acknowledged row survives in SQLite; later mirror lines keep the anonymous format")


async def durable_route_checks(tls):
    host, guest = os.urandom(32), os.urandom(32)
    room = room_id(host)
    credentials = room + guest
    active, retained = (os.urandom(16) for _ in range(2))
    tick = server.HOST_TICK.pack
    report = server.REPORT_MEMBER_ROUTE
    exhausted = server.ECS_PROBES_EXHAUSTED
    first = credentials + active
    second = credentials + retained
    alias = server.MemberRoute.observed(room, active, None, 0).room

    def routes():
        return list(server.query_member_routes(tls.db_path, room=alias))

    def summary(member):
        member_alias = server.MemberRoute.observed(room, member, None, 0).member
        return [(row["host_tick"], row["route"], row["attempts"], row["latest"])
                for row in routes() if row["member"] == member_alias]

    async def observed(control, writer, member, stamp):
        hello = frame(29, b"\x0a\x00\x00\x00" + member + b"\x04test" + os.urandom(16) + b"\0")
        joined = frame(22, b"\x00\x00") + frame(30, b"roster") + frame(10, b"test state")
        await paired_route(tls, control, writer, host, credentials, hello,
                           joined + frame(6, tick(stamp)), frame(7, tick(stamp)))

    async with tls.fixture() as relay:
        control, writer, code = await raw_host(tls, host, guest)
        # A read transaction holds a shared rollback-journal lock. The route writer can insert,
        # but SQLite cannot upgrade the writer's reserved lock at COMMIT.
        blocker = sqlite3.connect(tls.db_path)
        try:
            blocker.execute("BEGIN")
            blocker.execute("SELECT * FROM member_routes").fetchall()
            await tls.check(report, first + tick(8) + exhausted, server.UNAVAILABLE)
            await tls.check(report, first + tick(9) + b"\x04", server.BUSY)
            assert not blocker.execute("SELECT * FROM member_routes WHERE room = ?", (alias,)).fetchall()
            with patch.object(relay.route_log, "enqueue", wraps=relay.route_log.enqueue) as journal:
                # A storage failure in observation must not interrupt the actual relay bridge.
                await observed(control, writer, active, 8)

                async def observed_commit_failed():
                    return any("retrying relay admissions" in call.args[0] for call in journal.call_args_list)

                await until(observed_commit_failed)
            assert not blocker.execute("SELECT * FROM member_routes WHERE room = ?", (alias,)).fetchall()
            blocker.rollback()

            async def observed_retry_saved():
                return summary(active) == [(8, "relay", 0, True)]

            await until(observed_retry_saved)
            await tls.check(report, first + tick(9) + b"\x04", server.OK)
            assert summary(active) == [(8, "relay", 0, False), (9, "radmin", 0, True)]
            await tls.check(report, first + tick(9) + b"\x04", server.OK)
            await tls.check(report, first + tick(9) + b"\x03", server.ROUTE_CONFLICT)
            await tls.check(report, first + tick(9) + exhausted, server.ROUTE_CONFLICT)
            await tls.check(report, first + tick(8) + exhausted, server.OK)
            assert summary(active) == [(8, "relay", 2, False), (9, "radmin", 0, True)]
            await observed(control, writer, retained, 10)

            async def retained_saved():
                return summary(retained) == [(10, "relay", 0, True)]

            await until(retained_saved)
            await tls.check(report, second + tick(10) + exhausted, server.OK)
            assert summary(retained) == [(10, "relay", 2, True)]
            expected = routes()
        finally:
            blocker.close()
            await server.close(writer)

    async with tls.fixture():
        assert routes() == expected
        _, writer, resumed_code = await raw_host(tls, host, guest, code)
        try:
            assert resumed_code == code
            await tls.check(report, first + tick(9) + b"\x04", server.OK)
            await tls.check(report, first + tick(8) + exhausted, server.OK)
            await tls.check(report, second + tick(10) + exhausted, server.OK)
            await tls.check(report, first + tick(9) + b"\x03", server.ROUTE_CONFLICT)
            assert routes() == expected
            active_alias = server.MemberRoute.observed(room, active, None, 0).member
            output = subprocess.check_output(
                [sys.executable, "-B", str(RELAY / "server.py"), "routes",
                 "--room-code-db", str(tls.db_path), "--room", alias, "--member", active_alias],
                text=True,
            )
            assert [json.loads(line) for line in output.splitlines()] == [
                row for row in expected if row["member"] == active_alias
            ]
        finally:
            await server.close(writer)
    print("PASS SQLite COMMIT failure has no OK or row; relay traffic forwards and queued relay admission persists after recovery")
    print("PASS SQLite reopen and replays preserve rows and timestamps; CLI query leaves newest Radmin current and another member on ECS")


@asynccontextmanager
async def captured_route_output(output):
    with patch.object(server, "print", output, create=True):
        yield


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
    await route_capacity_checks(tls)
    await route_checks(tls)
    await durable_route_checks(tls)
    await wan_checks(tls)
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
