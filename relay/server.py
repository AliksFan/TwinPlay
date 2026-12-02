"""TLS byte-stream relay for TwinPlay rooms (Python 3.10+)."""

import argparse
import asyncio
from collections import OrderedDict
from dataclasses import dataclass, field
import hashlib
import hmac
import ipaddress
import secrets
import signal
import sqlite3
import ssl
import time


MAGIC = b"TPR1"
REGISTER, JOIN, PAIR = (bytes([n]) for n in range(1, 4))
REGISTER_CODE, RESOLVE_CODE, REVOKE_CODE = (bytes([n]) for n in range(4, 7))
OK, UNAVAILABLE, BUSY, INVALID, ENDED = (bytes([n]) for n in range(5))
PULSE, OFFER, PONG, END = (bytes([n]) for n in range(1, 5))
TOKEN_SIZE = 32
OFFER_SIZE = 16
CODE_SIZE = 8
NEW_CODE = bytes(CODE_SIZE)
MAX_DESCRIPTOR_SIZE = 4096
MAX_ISSUED_CODES = 1_000_000
MAX_GUESTS = 16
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
    """Durable ownership only. Live descriptors and invitations stay in memory."""

    def __init__(self, path):
        db = sqlite3.connect(path, timeout=0.25)
        try:
            db.execute("""CREATE TABLE IF NOT EXISTS room_codes (
                code BLOB PRIMARY KEY NOT NULL,
                room_id BLOB UNIQUE NOT NULL,
                guest_hash BLOB NOT NULL,
                revoked INTEGER NOT NULL DEFAULT 0
            )""")
            self.issued = db.execute("SELECT count(*) FROM room_codes").fetchone()[0]
        except BaseException:
            db.close()
            raise
        self.db = db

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


async def send(writer, data):
    writer.write(data)
    await asyncio.wait_for(writer.drain(), WRITE_TIMEOUT)


async def close(writer):
    writer.close()
    try:
        await asyncio.wait_for(writer.wait_closed(), 1)
    except (OSError, asyncio.TimeoutError):
        writer.transport.abort()


async def copy(source, destination):
    while True:
        data = await source.read(BUFFER_SIZE)
        if not data:
            return
        await send(destination, data)


async def bridge(guest_reader, guest_writer, host_reader, host_writer):
    flows = (asyncio.create_task(copy(guest_reader, host_writer)),
             asyncio.create_task(copy(host_reader, guest_writer)))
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
        self.reservations = reservations
        self.codes = {}
        self.lookup_budget = RequestBudget(per_source=60, total=600)
        self.allocation_budget = RequestBudget(per_source=16, total=120)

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

    async def resolve_code(self, writer, code):
        self.lookup_budget.charge(writer)
        room_id = self.codes.get(code)
        room = self.rooms.get(room_id)
        if room is None or room.control is None or room.control.is_closing():
            raise Rejected(UNAVAILABLE)
        await send(writer, OK + room_id + room.guest_token
                   + len(room.direct_descriptor).to_bytes(2, "big") + room.direct_descriptor)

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

    async def register(self, reader, writer, host_token, guest_token, expected=None, descriptor=b""):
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
        if previous is not None:
            previous.transport.abort()
        # Pending offers belonged to the previous control connection. Established streams do not.
        for offer in room.offers.values():
            offer.abort()
        room.offers.clear()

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
            heartbeat.cancel()
            await asyncio.gather(heartbeat, return_exceptions=True)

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
            await bridge(reader, writer, host_reader, host_writer)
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
        if len(self.connections) >= self.max_connections:
            writer.transport.abort()
            return
        task = asyncio.current_task()
        self.connections.add(task)
        try:
            op, fields = await asyncio.wait_for(self.request(reader), HANDSHAKE_TIMEOUT)
            writer.transport.set_write_buffer_limits(high=BUFFER_SIZE)
            if op in (REGISTER, REGISTER_CODE):
                await self.register(reader, writer, *fields)
            elif op == JOIN:
                await self.join(reader, writer, *fields)
            elif op == PAIR:
                await self.pair(reader, writer, *fields)
            elif op == RESOLVE_CODE:
                await self.resolve_code(writer, *fields)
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
                self.connections.remove(task)

    async def request(self, reader):
        header = await reader.readexactly(len(MAGIC) + 1)
        op = header[-1:]
        if header[:-1] != MAGIC:
            raise Rejected(INVALID)
        if op in (REGISTER, JOIN, PAIR):
            first = await reader.readexactly(TOKEN_SIZE)
            second = await reader.readexactly(OFFER_SIZE if op == PAIR else TOKEN_SIZE)
            return op, (first, second)
        if op not in (REGISTER_CODE, RESOLVE_CODE, REVOKE_CODE) or self.reservations is None:
            raise Rejected(INVALID)
        if op == RESOLVE_CODE:
            return op, (await self.read_code(reader),)
        host = await reader.readexactly(TOKEN_SIZE)
        guest = await reader.readexactly(TOKEN_SIZE)
        code = await self.read_code(reader, allow_new=op == REGISTER_CODE)
        if op == REVOKE_CODE:
            return op, (host, guest, code)
        size = int.from_bytes(await reader.readexactly(2), "big")
        if size > MAX_DESCRIPTOR_SIZE:
            raise Rejected(INVALID)
        return op, (host, guest, code, await reader.readexactly(size))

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
        await listener.wait_closed()


def positive(value):
    number = int(value)
    if number < 1:
        raise argparse.ArgumentTypeError("must be positive")
    return number


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=49443)
    parser.add_argument("--cert", required=True)
    parser.add_argument("--key", required=True)
    parser.add_argument("--max-rooms", type=positive, default=64)
    parser.add_argument("--max-connections", type=positive, default=512)
    parser.add_argument("--room-code-db", help="persistent SQLite file for the optional room code directory")
    asyncio.run(serve(parser.parse_args()))
