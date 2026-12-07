"""TLS byte-stream relay for TwinPlay rooms (Python 3.10+)."""

import argparse
import asyncio
from collections import OrderedDict, deque
from contextlib import closing
from dataclasses import dataclass, field
from datetime import datetime, timezone
import hashlib
import hmac
import ipaddress
import json
import math
from pathlib import Path
from queue import Full, Queue
import secrets
import signal
import sqlite3
import ssl
import struct
import sys
from threading import Thread
import time


MAGIC = b"TPR1"
REGISTER, JOIN, PAIR = (bytes([n]) for n in range(1, 4))
REGISTER_CODE, RESOLVE_CODE, REVOKE_CODE = (bytes([n]) for n in range(4, 7))
REPORT_DIRECT_ROUTE = b"\x08"
REPORT_MEMBER_ROUTE = b"\x09"
REGISTER_WAN, RESOLVE_WAN, WAN_OFFER, WAN_ANSWER = (bytes([n]) for n in range(0x20, 0x24))
OK, UNAVAILABLE, BUSY, INVALID, ENDED = (bytes([n]) for n in range(5))
ROUTE_CONFLICT = b"\x05"
PULSE, OFFER, PONG, END = (bytes([n]) for n in range(1, 5))
TOKEN_SIZE = 32
OFFER_SIZE = 16
CODE_SIZE = 8
NEW_CODE = bytes(CODE_SIZE)
MAX_DESCRIPTOR_SIZE = 4096
MAX_WAN_DESCRIPTION_SIZE = 8192
WAN_ANSWER_TIMEOUT = 6
MAX_ISSUED_CODES = 1_000_000
MAX_GUESTS = 16
MEMBER_ID_SIZE = 16
HOST_TICK = struct.Struct("<d")  # Wire.Ping's host Stopwatch timestamp, in seconds.
DIRECT_ROUTES = {b"\x02": "loopback", b"\x03": "lan", b"\x04": "radmin", b"\x06": "wan"}
ECS_PROBES_EXHAUSTED = b"\x80"
MAX_ROUTE_REPORTS_PER_ROOM = 8192
MAX_ROUTE_CONNECTIONS = 8
MAX_PENDING_RELAY_ROUTES = 512
MAX_PENDING_HEADERS = 64
HANDSHAKE_TIMEOUT = 5
PAIR_TIMEOUT = 6
PULSE_INTERVAL = 4
CONTROL_TIMEOUT = 12
WRITE_TIMEOUT = 4
RESUME_GRACE = 60
BUFFER_SIZE = 64 * 1024


class Rejected(Exception):
    def __init__(self, reply):
        self.reply = reply


class RequestBudget:
    """One minute of admitted requests, with bounded per-source accounting."""

    def __init__(self, per_source, total):
        self.per_source = per_source
        self.total = total
        self.window = -1
        self.used = 0
        self.sources = {}

    def charge(self, writer):
        window = int(time.monotonic() // 60)
        if window != self.window:
            self.window = window
            self.used = 0
            self.sources.clear()
        if self.used >= self.total:
            raise Rejected(BUSY)
        address = ipaddress.ip_address(writer.get_extra_info("peername")[0])
        if isinstance(address, ipaddress.IPv6Address):
            source = address.ipv4_mapped or int(address) >> 64
        else:
            source = address
        count = self.sources.get(source, 0)
        if count >= self.per_source:
            raise Rejected(BUSY)
        self.sources[source] = count + 1
        self.used += 1


class CodeReservations:
    """Durable room code ownership and anonymous route records."""

    def __init__(self, path):
        db = sqlite3.connect(path, timeout=0.25)
        try:
            db.execute("""CREATE TABLE IF NOT EXISTS room_codes (
                code BLOB PRIMARY KEY NOT NULL,
                room_id BLOB UNIQUE NOT NULL,
                guest_hash BLOB NOT NULL,
                revoked INTEGER NOT NULL DEFAULT 0
            )""")
            db.execute("""CREATE TABLE IF NOT EXISTS member_routes (
                room TEXT NOT NULL,
                member TEXT NOT NULL,
                host_tick REAL NOT NULL,
                route TEXT NOT NULL,
                time TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (room, member, host_tick)
            ) WITHOUT ROWID""")
            self.issued = db.execute("SELECT count(*) FROM room_codes").fetchone()[0]
        except BaseException:
            db.close()
            raise
        self.db = db
        self.path = path

    def find(self, room_id):
        return self.db.execute(
            "SELECT code, guest_hash, revoked FROM room_codes WHERE room_id = ?", (room_id,)
        ).fetchone()

    def allocate(self, room_id, guest_hash):
        if self.issued >= MAX_ISSUED_CODES:
            raise Rejected(BUSY)
        for _ in range(16):
            code = f"{secrets.randbelow(10 ** CODE_SIZE):0{CODE_SIZE}d}".encode("ascii")
            with self.db:
                result = self.db.execute(
                    "INSERT OR IGNORE INTO room_codes (code, room_id, guest_hash) VALUES (?, ?, ?)",
                    (code, room_id, guest_hash),
                )
            if result.rowcount == 1:
                self.issued += 1
                return code
        raise Rejected(BUSY)

    def revoke(self, room_id):
        with self.db:
            self.db.execute("UPDATE room_codes SET revoked = 1 WHERE room_id = ?", (room_id,))

    def close(self):
        self.db.close()


def save_member_route(path, event):
    """Commit in a short transaction on a connection owned by the route worker."""
    with closing(sqlite3.connect(path, timeout=0.25)) as db, db:
        db.execute("BEGIN IMMEDIATE")
        key = (event.room, event.member, event.host_tick)
        existing = db.execute(
            "SELECT route FROM member_routes WHERE room = ? AND member = ? AND host_tick = ?", key
        ).fetchone()
        if event.route is None:
            if existing is None:
                raise Rejected(UNAVAILABLE)
            if existing[0] != "relay":
                raise Rejected(ROUTE_CONFLICT)
            db.execute(
                "UPDATE member_routes SET attempts = 2 WHERE room = ? AND member = ? AND host_tick = ? AND attempts = 0",
                key,
            )
            return False
        if existing is not None:
            if existing[0] != event.route:
                raise Rejected(ROUTE_CONFLICT)
            return False
        if event.route != "relay" and db.execute(
            "SELECT count(*) FROM member_routes WHERE room = ? AND route != 'relay'", (event.room,)
        ).fetchone()[0] >= MAX_ROUTE_REPORTS_PER_ROOM:
            raise Rejected(BUSY)
        db.execute(
            "INSERT INTO member_routes (room, member, host_tick, route, time) VALUES (?, ?, ?, ?, ?)",
            (*key, event.route, event.time),
        )
    return True


def query_member_routes(path, room=None, member=None):
    # Use the same database, read-only. Do not create schema or change its files.
    uri = Path(path).resolve().as_uri() + "?mode=ro"
    filters = []
    values = []
    if room is not None:
        filters.append("r.room = ?")
        values.append(room)
    if member is not None:
        filters.append("r.member = ?")
        values.append(member)
    where = "WHERE " + " AND ".join(filters) if filters else ""
    with closing(sqlite3.connect(uri, uri=True)) as db:
        db.row_factory = sqlite3.Row
        rows = db.execute(f"""
            SELECT r.*, NOT EXISTS (
                SELECT 1 FROM member_routes n
                WHERE n.room = r.room AND n.member = r.member AND n.host_tick > r.host_tick
            ) AS latest
            FROM member_routes r
            {where}
            ORDER BY r.room, r.member, r.host_tick
        """, values)
        for row in rows:
            result = dict(row)
            result["latest"] = bool(result["latest"])
            yield result


def read_host_tick(data):
    tick, = HOST_TICK.unpack(data)
    return tick if math.isfinite(tick) and tick >= 0 else None


@dataclass(frozen=True)
class MemberRoute:
    room: str
    member: str
    route: str | None
    host_tick: float
    time: str

    @classmethod
    def observed(cls, room_id, member_id, route, host_tick):
        # The domain-separated aliases cannot be used in an invitation or handshake.
        room = hashlib.sha256(b"TwinPlay route room\0" + room_id).hexdigest()[:32]
        member = hashlib.sha256(b"TwinPlay route member\0" + room_id + member_id).hexdigest()[:32]
        timestamp = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
        return cls(room, member, route, host_tick, timestamp)


class MemberRouteLog:
    def __init__(self):
        self.pending = Queue(maxsize=512)
        Thread(target=self.write, name="member-route-log", daemon=True).start()

    def record(self, event):
        self.enqueue(f"MEMBER_ROUTE time={event.time} room={event.room} member={event.member} "
                     f"host_tick={event.host_tick!r} route={event.route}")

    def enqueue(self, line):
        try:
            self.pending.put_nowait(line)
        except Full:
            pass

    def write(self):
        while True:
            line = self.pending.get()
            try:
                print(line, flush=True)
            except (OSError, ValueError):
                pass


class FramePrefixes:
    """Observe split/coalesced room frames without retaining their payloads."""

    MAX_FRAME_SIZE = 27 * 4096 + 512  # Wire.MaxPlaybackPayload

    def __init__(self, prefix_sizes):
        self.prefix_sizes = prefix_sizes
        self.header = bytearray()
        self.prefix = bytearray()
        self.remaining = 0
        self.frames_left = 32

    def feed(self, data, observe):
        view = memoryview(data)
        while view:
            if not self.remaining:
                size = min(5 - len(self.header), len(view))
                self.header.extend(view[:size])
                view = view[size:]
                if len(self.header) != 5:
                    return True
                self.length = int.from_bytes(self.header[:4], "little")
                if not 1 <= self.length <= self.MAX_FRAME_SIZE:
                    return False
                self.message = self.header[4]
                self.remaining = self.length - 1
                self.header.clear()
            size = min(self.remaining, len(view))
            wanted = max(0, self.prefix_sizes.get(self.message, 0) - len(self.prefix))
            self.prefix.extend(view[:min(size, wanted)])
            view = view[size:]
            self.remaining -= size
            if not self.remaining:
                self.frames_left -= 1
                if not observe(self.message, self.length, bytes(self.prefix)) or not self.frames_left:
                    return False
                self.prefix.clear()
        return True


class RelayAdmission:
    """Recognize an admitted guest on this actual bidirectional bridge."""

    # src/Wire.cs. A legacy relay guest uses RelayHello/RelayRoster.
    RELAY_HELLO, ROOM_HELLO = 25, 29
    RELAY_ROSTER, ROOM_ROSTER = 27, 30
    JOINED_PLAYLIST, RESUMED, PLAYBACK = 22, 26, 10
    PING, PONG = 6, 7
    ROOM_VERSIONS = (10, 11, 12, 13)

    def __init__(self, record):
        self.record = record
        self.active = True
        self.deadline = time.monotonic() + 30
        self.member = None
        self.expected_host = ()
        self.host_tick = None
        self.pings = deque(maxlen=4)
        self.guest_frames = FramePrefixes({self.RELAY_HELLO: 20, self.ROOM_HELLO: 20, self.PONG: HOST_TICK.size})
        self.host_frames = FramePrefixes({self.PING: HOST_TICK.size})

    def feed(self, data, from_host):
        if self.active:
            frames, observe = (self.host_frames, self.host_frame) if from_host else (self.guest_frames, self.guest_frame)
            self.active = time.monotonic() < self.deadline and frames.feed(data, observe)

    def guest_frame(self, message, length, prefix):
        if self.member is None:
            if (message not in (self.RELAY_HELLO, self.ROOM_HELLO)
                    or int.from_bytes(prefix[:4], "little") not in self.ROOM_VERSIONS):
                return False
            member = prefix[4:]
            if len(member) != MEMBER_ID_SIZE or not any(member):
                return False
            self.member = member
            roster = self.ROOM_ROSTER if message == self.ROOM_HELLO else self.RELAY_ROSTER
            self.expected_host = ((self.JOINED_PLAYLIST, self.RESUMED), (roster,), (self.PLAYBACK,))
        elif message == self.PONG and length == 1 + HOST_TICK.size and prefix in self.pings:
            self.record(self.member, self.host_tick)
            return False
        return True

    def host_frame(self, message, length, prefix):
        if self.member is None:
            return False
        if self.expected_host:
            if message not in self.expected_host[0]:
                return False
            self.expected_host = self.expected_host[1:]
        elif message == self.PING and length == 1 + HOST_TICK.size:
            if self.host_tick is None:
                self.host_tick = read_host_tick(prefix)
                if self.host_tick is None:
                    return False
            self.pings.append(prefix)
        return True


@dataclass(eq=False)
class Guest:
    writer: asyncio.StreamWriter
    ready: asyncio.Future
    released: asyncio.Event
    peer: asyncio.StreamWriter = None

    def abort(self):
        self.writer.transport.abort()
        if self.peer is not None:
            self.peer.transport.abort()
        if not self.ready.done():
            self.ready.cancel()


@dataclass
class Room:
    guest_token: bytes
    code: bytes = None
    direct_descriptor: bytes = b""
    control: asyncio.StreamWriter = None
    detached_at: float = 0.0
    guests: set = field(default_factory=set)
    offers: dict = field(default_factory=dict)
    wan_enabled: bool = False
    wan_offers: dict = field(default_factory=dict)


async def send(writer, data):
    writer.write(data)
    await asyncio.wait_for(writer.drain(), WRITE_TIMEOUT)


async def close(writer):
    writer.close()
    try:
        await asyncio.wait_for(writer.wait_closed(), 1)
    except (OSError, asyncio.TimeoutError):
        writer.transport.abort()


async def copy(source, destination, admission, from_host):
    while True:
        data = await source.read(BUFFER_SIZE)
        if not data:
            return
        if admission.active:
            admission.feed(data, from_host)
        await send(destination, data)


async def bridge(guest_reader, guest_writer, host_reader, host_writer, admission):
    flows = (asyncio.create_task(copy(guest_reader, host_writer, admission, False)),
             asyncio.create_task(copy(host_reader, guest_writer, admission, True)))
    try:
        await asyncio.wait(flows, return_when=asyncio.FIRST_COMPLETED)
    finally:
        for flow in flows:
            flow.cancel()
        await asyncio.gather(*flows, return_exceptions=True)


class Relay:
    def __init__(self, max_rooms, max_connections, reservations=None):
        self.max_rooms = max_rooms
        self.max_connections = max_connections
        self.rooms = {}
        self.ended = OrderedDict()
        self.connections = set()
        self.pending_headers = set()
        self.room_connections = set()
        self.route_connections = set()
        self.wan_connections = set()
        self.reservations = reservations
        self.codes = {}
        self.lookup_budget = RequestBudget(per_source=60, total=600)
        self.allocation_budget = RequestBudget(per_source=16, total=120)
        self.report_budget = RequestBudget(per_source=60, total=600)
        self.route_log = MemberRouteLog()
        self.pending_relay_routes = {}
        self.relay_route_task = None
        self.wan_budget = RequestBudget(per_source=40, total=400)
        self.wan_offer_limit = max(1, min(64, max_connections // 8))
        self.wan_pending = 0

    @staticmethod
    def clear_wan_offers(room):
        for answer in room.wan_offers.values():
            if not answer.done():
                answer.set_result(b"")
        room.wan_offers.clear()

    def retire(self, room_id, remember=False):
        room = self.rooms.pop(room_id)
        if room.code is not None:
            self.codes.pop(room.code, None)
        if remember:
            self.ended[room_id] = (room.guest_token, time.monotonic())
            if len(self.ended) > self.max_rooms * 4:
                self.ended.popitem(last=False)
        if room.control is not None:
            room.control.close()
        self.clear_wan_offers(room)
        for guest in room.guests:
            guest.abort()

    async def reap(self):
        while True:
            await asyncio.sleep(1)
            cutoff = time.monotonic() - RESUME_GRACE
            for room_id, room in list(self.rooms.items()):
                if room.control is None and room.detached_at <= cutoff:
                    self.retire(room_id)
            while self.ended and next(iter(self.ended.values()))[1] <= cutoff:
                self.ended.popitem(last=False)

    async def pulse(self, writer):
        try:
            while True:
                await asyncio.sleep(PULSE_INTERVAL)
                await send(writer, PULSE + bytes(OFFER_SIZE))
        except (OSError, asyncio.TimeoutError):
            writer.transport.abort()

    def reserve_code(self, writer, room_id, guest_token, expected):
        guest_hash = hashlib.sha256(guest_token).digest()
        reservation = self.reservations.find(room_id)
        if reservation is None:
            if expected != NEW_CODE:
                raise Rejected(UNAVAILABLE)
            self.allocation_budget.charge(writer)
            return self.reservations.allocate(room_id, guest_hash)
        code, saved_hash, revoked = reservation
        if not hmac.compare_digest(saved_hash, guest_hash) or expected not in (NEW_CODE, code):
            raise Rejected(INVALID)
        if revoked:
            raise Rejected(ENDED)
        return code

    def lookup_code(self, writer, code):
        self.lookup_budget.charge(writer)
        room_id = self.codes.get(code)
        room = self.rooms.get(room_id)
        if room is None or room.control is None or room.control.is_closing():
            raise Rejected(UNAVAILABLE)
        return room_id, room

    async def resolve_code(self, writer, code):
        room_id, room = self.lookup_code(writer, code)
        await send(writer, OK + room_id + room.guest_token
                   + len(room.direct_descriptor).to_bytes(2, "big") + room.direct_descriptor)

    async def resolve_wan(self, writer, code):
        room_id, room = self.lookup_code(writer, code)
        await send(writer, OK + room_id + room.guest_token
                   + len(room.direct_descriptor).to_bytes(2, "big") + room.direct_descriptor
                   + bytes([room.wan_enabled]))

    async def revoke_code(self, writer, host_token, guest_token, code):
        room_id = hashlib.sha256(host_token).digest()
        reservation = self.reservations.find(room_id)
        if reservation is None:
            raise Rejected(UNAVAILABLE)
        saved_code, guest_hash, revoked = reservation
        if saved_code != code or not hmac.compare_digest(guest_hash, hashlib.sha256(guest_token).digest()):
            raise Rejected(INVALID)
        if not revoked:
            self.reservations.revoke(room_id)
            if room_id in self.rooms:
                self.retire(room_id, remember=True)
        await send(writer, OK)

    async def report_direct_route(self, writer, room_id, guest_token, member, tick_bytes, path):
        if path == ECS_PROBES_EXHAUSTED:
            raise Rejected(INVALID)
        try:
            await self.report_member_route(writer, room_id, guest_token, member, tick_bytes, path)
        except Rejected as error:
            if error.reply == ROUTE_CONFLICT:
                raise Rejected(INVALID) from error
            if error.reply == ENDED:
                raise Rejected(UNAVAILABLE) from error
            raise

    async def report_member_route(self, writer, room_id, guest_token, member, tick_bytes, path):
        route = DIRECT_ROUTES.get(path)
        host_tick = read_host_tick(tick_bytes)
        if (route is None and path != ECS_PROBES_EXHAUSTED) or not any(member) or host_tick is None:
            raise Rejected(INVALID)
        ended = self.ended.get(room_id)
        if ended is not None and hmac.compare_digest(ended[0], guest_token):
            raise Rejected(ENDED)
        room = self.rooms.get(room_id)
        if room is None or room.code is None or not hmac.compare_digest(room.guest_token, guest_token):
            raise Rejected(UNAVAILABLE)
        if route == "wan" and not room.wan_enabled:
            raise Rejected(UNAVAILABLE)
        self.report_budget.charge(writer)
        try:
            await self.persist_member_route(MemberRoute.observed(room_id, member, route, host_tick))
        except sqlite3.Error as error:
            raise Rejected(BUSY) from error
        await send(writer, OK)

    async def persist_member_route(self, event):
        if await asyncio.to_thread(save_member_route, self.reservations.path, event):
            self.route_log.record(event)

    def observe_relay_route(self, room_id, member_id, host_tick):
        event = MemberRoute.observed(room_id, member_id, "relay", host_tick)
        if self.reservations is None:
            self.route_log.record(event)
            return
        if len(self.pending_relay_routes) >= MAX_PENDING_RELAY_ROUTES:
            self.route_log.enqueue("TwinPlay member route storage backlog is full")
            return
        key = (event.room, event.member, event.host_tick)
        self.pending_relay_routes.setdefault(key, event)
        if self.relay_route_task is None:
            self.relay_route_task = asyncio.create_task(self.persist_relay_routes())

    async def persist_relay_routes(self):
        try:
            retry_delay = 0.25
            while self.pending_relay_routes:
                key, event = next(iter(self.pending_relay_routes.items()))
                try:
                    await self.persist_member_route(event)
                except sqlite3.Error:
                    if retry_delay == 0.25:
                        self.route_log.enqueue("TwinPlay member route storage unavailable; retrying relay admissions")
                    await asyncio.sleep(retry_delay)
                    retry_delay = min(retry_delay * 2, 5)
                    continue
                except Rejected:
                    self.route_log.enqueue("TwinPlay member route conflict after observing a relay admission")
                self.pending_relay_routes.pop(key)
                retry_delay = 0.25
        finally:
            self.relay_route_task = None

    async def close_routes(self):
        if self.relay_route_task is not None:
            try:
                await asyncio.wait_for(self.relay_route_task, 1)
            except asyncio.TimeoutError:
                self.route_log.enqueue("TwinPlay member route storage closed with pending relay admissions")

    async def register(self, reader, writer, host_token, guest_token, expected=None, descriptor=b"", wan=False):
        room_id = hashlib.sha256(host_token).digest()
        if room_id in self.ended:
            raise Rejected(ENDED)
        room = self.rooms.get(room_id)
        if room is None:
            if len(self.rooms) >= self.max_rooms:
                raise Rejected(BUSY)
        elif not hmac.compare_digest(room.guest_token, guest_token):
            raise Rejected(INVALID)

        code = None
        if expected is not None:
            code = self.reserve_code(writer, room_id, guest_token, expected)
        elif self.reservations is not None and self.reservations.find(room_id) is not None:
            # Coded control connections must resume with their descriptor and code binding.
            raise Rejected(INVALID)
        if room is None:
            room = self.rooms[room_id] = Room(guest_token)
        if code is not None:
            room.code = code
            room.direct_descriptor = descriptor
            self.codes[code] = room_id

        previous = room.control
        room.control = writer
        room.wan_enabled = wan
        if previous is not None:
            previous.transport.abort()
        # Pending offers belonged to the previous control connection. Established streams do not.
        for offer in room.offers.values():
            offer.abort()
        room.offers.clear()
        self.clear_wan_offers(room)

        heartbeat = asyncio.create_task(self.pulse(writer))
        try:
            await send(writer, OK if code is None else OK + code)
            while True:
                command = await asyncio.wait_for(reader.readexactly(1), CONTROL_TIMEOUT)
                if command == END:
                    if room.control is writer:
                        if code is not None:
                            self.reservations.revoke(room_id)
                        self.retire(room_id, remember=True)
                    return
                if command != PONG:
                    return
        finally:
            if room.control is writer:
                room.control = None
                room.detached_at = time.monotonic()
                if code is not None:
                    self.codes.pop(code, None)
                for offer in room.offers.values():
                    offer.abort()
                room.offers.clear()
                self.clear_wan_offers(room)
            heartbeat.cancel()
            await asyncio.gather(heartbeat, return_exceptions=True)

    async def wan_offer(self, reader, writer, room_id, guest_token, description):
        self.wan_budget.charge(writer)
        room = self.rooms.get(room_id)
        if (room is None or not hmac.compare_digest(room.guest_token, guest_token)
                or not room.wan_enabled or room.control is None or room.control.is_closing()):
            raise Rejected(UNAVAILABLE)
        if len(room.wan_offers) >= MAX_GUESTS or self.wan_pending >= self.wan_offer_limit:
            raise Rejected(BUSY)
        token = secrets.token_bytes(OFFER_SIZE)
        answer = asyncio.get_running_loop().create_future()
        room.wan_offers[token] = answer
        self.wan_pending += 1
        disconnected = asyncio.create_task(reader.read(1))
        try:
            await send(room.control, WAN_OFFER + token + len(description).to_bytes(2, "big") + description)
            done, _ = await asyncio.wait((answer, disconnected), timeout=WAN_ANSWER_TIMEOUT,
                                         return_when=asyncio.FIRST_COMPLETED)
            if disconnected in done:
                return
            if answer not in done or not answer.result():
                raise Rejected(UNAVAILABLE)
            payload = answer.result()
            await send(writer, OK + len(payload).to_bytes(2, "big") + payload)
        finally:
            self.wan_pending -= 1
            room.wan_offers.pop(token, None)
            answer.cancel()
            disconnected.cancel()
            await asyncio.gather(disconnected, return_exceptions=True)

    async def wan_answer(self, writer, host_token, token, description):
        room = self.rooms.get(hashlib.sha256(host_token).digest())
        pending = room.wan_offers.get(token) if room is not None else None
        if pending is None or pending.done():
            raise Rejected(UNAVAILABLE)
        pending.set_result(description)
        await send(writer, OK)

    async def join(self, reader, writer, room_id, guest_token):
        ended = self.ended.get(room_id)
        if ended is not None and hmac.compare_digest(ended[0], guest_token):
            raise Rejected(ENDED)
        room = self.rooms.get(room_id)
        if room is None or not hmac.compare_digest(room.guest_token, guest_token):
            raise Rejected(UNAVAILABLE)
        if room.control is None or room.control.is_closing():
            raise Rejected(UNAVAILABLE)
        if len(room.guests) >= MAX_GUESTS:
            raise Rejected(BUSY)

        token = secrets.token_bytes(OFFER_SIZE)
        loop = asyncio.get_running_loop()
        guest = Guest(writer, loop.create_future(), asyncio.Event())
        room.guests.add(guest)
        room.offers[token] = guest
        try:
            await send(room.control, OFFER + token)
            try:
                host_reader, host_writer = await asyncio.wait_for(guest.ready, PAIR_TIMEOUT)
            except asyncio.TimeoutError as error:
                raise Rejected(UNAVAILABLE) from error
            await send(host_writer, OK)
            await send(writer, OK)
            admission = RelayAdmission(lambda member, tick: self.observe_relay_route(room_id, member, tick))
            await bridge(reader, writer, host_reader, host_writer, admission)
        finally:
            room.offers.pop(token, None)
            room.guests.remove(guest)
            guest.released.set()

    async def pair(self, reader, writer, host_token, token):
        room = self.rooms.get(hashlib.sha256(host_token).digest())
        if room is None or room.control is None or room.control.is_closing():
            raise Rejected(UNAVAILABLE)
        offer = room.offers.pop(token, None)
        if offer is None or offer.ready.done():
            raise Rejected(UNAVAILABLE)
        offer.peer = writer
        offer.ready.set_result((reader, writer))
        await offer.released.wait()

    async def handle(self, reader, writer):
        if len(self.pending_headers) >= MAX_PENDING_HEADERS:
            writer.transport.abort()
            return
        task = asyncio.current_task()
        self.connections.add(task)
        self.pending_headers.add(task)
        try:
            op, fields = await asyncio.wait_for(self.request(reader, task), HANDSHAKE_TIMEOUT)
            writer.transport.set_write_buffer_limits(high=BUFFER_SIZE)
            if op in (REGISTER, REGISTER_CODE, REGISTER_WAN):
                await self.register(reader, writer, *fields)
            elif op == JOIN:
                await self.join(reader, writer, *fields)
            elif op == PAIR:
                await self.pair(reader, writer, *fields)
            elif op == RESOLVE_CODE:
                await self.resolve_code(writer, *fields)
            elif op == REPORT_DIRECT_ROUTE:
                await self.report_direct_route(writer, *fields)
            elif op == REPORT_MEMBER_ROUTE:
                await self.report_member_route(writer, *fields)
            elif op == RESOLVE_WAN:
                await self.resolve_wan(writer, *fields)
            elif op == WAN_OFFER:
                await self.wan_offer(reader, writer, *fields)
            elif op == WAN_ANSWER:
                await self.wan_answer(writer, *fields)
            else:
                await self.revoke_code(writer, *fields)
        except Rejected as error:
            try:
                await send(writer, error.reply)
            except (OSError, asyncio.TimeoutError):
                pass
        except (asyncio.IncompleteReadError, OSError, asyncio.TimeoutError):
            pass
        except sqlite3.Error:
            print("TwinPlay room code storage operation failed", flush=True)
            writer.transport.abort()
        finally:
            try:
                await close(writer)
            finally:
                self.pending_headers.discard(task)
                self.room_connections.discard(task)
                self.route_connections.discard(task)
                self.wan_connections.discard(task)
                self.connections.remove(task)

    async def request(self, reader, task):
        header = await reader.readexactly(len(MAGIC) + 1)
        op = header[-1:]
        if header[:-1] != MAGIC:
            raise Rejected(INVALID)
        # Classify before waiting for the body. Each pool has its own bound, and an
        # incomplete header retains only a header slot until the handshake times out.
        if op in (REPORT_DIRECT_ROUTE, REPORT_MEMBER_ROUTE):
            connections, limit = self.route_connections, MAX_ROUTE_CONNECTIONS
        elif op in (WAN_OFFER, WAN_ANSWER):
            connections, limit = self.wan_connections, self.wan_offer_limit + 16
        else:
            connections, limit = self.room_connections, self.max_connections
        if len(connections) >= limit:
            raise Rejected(BUSY)
        self.pending_headers.remove(task)
        connections.add(task)
        if op in (REGISTER, JOIN, PAIR):
            first = await reader.readexactly(TOKEN_SIZE)
            second = await reader.readexactly(OFFER_SIZE if op == PAIR else TOKEN_SIZE)
            return op, (first, second)
        if op in (REPORT_DIRECT_ROUTE, REPORT_MEMBER_ROUTE):
            room = await reader.readexactly(TOKEN_SIZE)
            guest = await reader.readexactly(TOKEN_SIZE)
            member = await reader.readexactly(MEMBER_ID_SIZE)
            tick = await reader.readexactly(HOST_TICK.size)
            return op, (room, guest, member, tick, await reader.readexactly(1))
        if (op not in (REGISTER_CODE, RESOLVE_CODE, REVOKE_CODE, REGISTER_WAN, RESOLVE_WAN, WAN_OFFER, WAN_ANSWER)
                or self.reservations is None):
            raise Rejected(INVALID)
        if op in (RESOLVE_CODE, RESOLVE_WAN):
            return op, (await self.read_code(reader),)
        host = await reader.readexactly(TOKEN_SIZE)
        if op in (WAN_OFFER, WAN_ANSWER):
            credential = await reader.readexactly(TOKEN_SIZE if op == WAN_OFFER else OFFER_SIZE)
            size = int.from_bytes(await reader.readexactly(2), "big")
            if size > MAX_WAN_DESCRIPTION_SIZE or (op == WAN_OFFER and size == 0):
                raise Rejected(INVALID)
            description = await reader.readexactly(size)
            if not description.isascii():
                raise Rejected(INVALID)
            return op, (host, credential, description)
        guest = await reader.readexactly(TOKEN_SIZE)
        code = await self.read_code(reader, allow_new=op in (REGISTER_CODE, REGISTER_WAN))
        if op == REVOKE_CODE:
            return op, (host, guest, code)
        size = int.from_bytes(await reader.readexactly(2), "big")
        if size > MAX_DESCRIPTOR_SIZE:
            raise Rejected(INVALID)
        return op, (host, guest, code, await reader.readexactly(size), op == REGISTER_WAN)

    @staticmethod
    async def read_code(reader, allow_new=False):
        code = await reader.readexactly(CODE_SIZE)
        if not code.isdigit() and not (allow_new and code == NEW_CODE):
            raise Rejected(INVALID)
        return code


async def serve(args):
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(args.cert, args.key)
    reservations = CodeReservations(args.room_code_db) if args.room_code_db else None
    try:
        await serve_relay(args, context, Relay(args.max_rooms, args.max_connections, reservations))
    finally:
        if reservations is not None:
            reservations.close()


async def serve_relay(args, context, relay):
    listener = await asyncio.start_server(relay.handle, args.bind, args.port, ssl=context,
                                          ssl_handshake_timeout=HANDSHAKE_TIMEOUT,
                                          limit=BUFFER_SIZE, backlog=128)
    stopped = asyncio.Event()
    loop = asyncio.get_running_loop()
    for name in (signal.SIGTERM, signal.SIGINT):
        if hasattr(loop, "add_signal_handler"):
            try:
                loop.add_signal_handler(name, stopped.set)
            except NotImplementedError:
                break
    print(f"TwinPlay relay listening on TCP {listener.sockets[0].getsockname()[1]}", flush=True)
    reaper = asyncio.create_task(relay.reap())
    try:
        await stopped.wait()
    finally:
        listener.close()
        for room_id in list(relay.rooms):
            relay.retire(room_id)
        pending = [reaper, *relay.connections]
        for task in pending:
            task.cancel()
        await asyncio.gather(*pending, return_exceptions=True)
        await relay.close_routes()
        await listener.wait_closed()


def positive(value):
    number = int(value)
    if number < 1:
        raise argparse.ArgumentTypeError("must be positive")
    return number


def print_routes(argv):
    parser = argparse.ArgumentParser(description="Query anonymous TwinPlay member routes from the relay database.")
    parser.add_argument("--room-code-db", required=True)
    parser.add_argument("--room", help="filter by anonymous room alias")
    parser.add_argument("--member", help="filter by anonymous member alias")
    args = parser.parse_args(argv)
    try:
        for row in query_member_routes(args.room_code_db, args.room, args.member):
            print(json.dumps(row))
    except sqlite3.Error as error:
        parser.exit(1, f"Unable to query member routes: {error}\n")


if __name__ == "__main__" and sys.argv[1:2] == ["routes"]:
    print_routes(sys.argv[2:])
elif __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=49443)
    parser.add_argument("--cert", required=True)
    parser.add_argument("--key", required=True)
    parser.add_argument("--max-rooms", type=positive, default=64)
    parser.add_argument("--max-connections", type=positive, default=512)
    parser.add_argument("--room-code-db", help="persistent SQLite file for the optional room code directory")
    asyncio.run(serve(parser.parse_args()))
