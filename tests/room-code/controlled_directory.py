"""Isolated acceptance fixture that can hide direct candidates from the next lookup."""

import argparse
import asyncio
from pathlib import Path
import ssl
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "relay"))
sys.dont_write_bytecode = True
import server


class LookupReply:
    def __init__(self, writer, omit_candidates):
        self.writer = writer
        self.omit_candidates = omit_candidates

    def __getattr__(self, name):
        return getattr(self.writer, name)

    def write(self, payload):
        if self.omit_candidates and payload[:1] == server.OK:
            fields_end = 1 + 2 * server.TOKEN_SIZE
            payload = payload[:fields_end] + b"\x00\x00"
        self.writer.write(payload)


class ObservedRelay(server.Relay):
    def __init__(self, database, omit_file):
        super().__init__(64, 512, database)
        self.omit_file = omit_file

    async def resolve_code(self, writer, code):
        omit = self.omit_file.exists()
        if omit:
            self.omit_file.unlink()
        room = self.rooms.get(self.codes.get(code))
        prior = (len(room.guests), len(room.offers)) if room else None
        await super().resolve_code(LookupReply(writer, omit), code)
        if room:
            print(f"lookup route={'relay-only' if omit else 'advertised'} "
                  f"relay_members={prior[0]} relay_offers={prior[1]}", flush=True)

    async def join(self, *args):
        print("relay join requested", flush=True)
        await super().join(*args)


async def main(args):
    if args.bind != "127.0.0.1":
        raise ValueError("The acceptance fixture listens on loopback only")
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(args.cert, args.key)
    database = server.CodeReservations(args.room_code_db)
    try:
        await server.serve_relay(args, context, ObservedRelay(database, args.omit_file))
    finally:
        database.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", required=True)
    parser.add_argument("--port", required=True, type=int)
    parser.add_argument("--cert", required=True)
    parser.add_argument("--key", required=True)
    parser.add_argument("--room-code-db", required=True)
    parser.add_argument("--omit-file", required=True, type=Path)
    asyncio.run(main(parser.parse_args()))
