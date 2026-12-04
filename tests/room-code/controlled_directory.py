"""Isolated acceptance fixture that can hide direct candidates from the next lookup."""

import argparse
import asyncio
import os
from pathlib import Path
import ssl
import sys

module = os.getenv("TP31_TEST_DIRECTORY_SERVER")
sys.path.insert(0, str(Path(module).resolve().parent if module else Path(__file__).resolve().parents[2] / "relay"))
sys.dont_write_bytecode = True
import server
from ecs_fault_proxy import EcsFault
from probe_boundary import ProbeBoundary


class LookupReply:
    def __init__(self, writer, omit_candidates, wan=False, replace_descriptor=None, disable_wan=False):
        self.writer = writer
        self.omit_candidates = omit_candidates
        self.wan = wan
        self.replace_descriptor = replace_descriptor
        self.disable_wan = disable_wan

    def __getattr__(self, name):
        return getattr(self.writer, name)

    def write(self, payload):
        if self.disable_wan and self.wan and payload[:1] == server.OK:
            payload = payload[:-1] + b"\x00"
        if self.omit_candidates and payload[:1] == server.OK:
            fields_end = 1 + 2 * server.TOKEN_SIZE
            payload = payload[:fields_end] + b"\x00\x00" + (payload[-1:] if self.wan else b"")
        elif self.replace_descriptor is not None and payload[:1] == server.OK:
            descriptor_begin = 3 + 2 * server.TOKEN_SIZE
            payload = (payload[:descriptor_begin - 2] + len(self.replace_descriptor).to_bytes(2, "big")
                       + self.replace_descriptor + (payload[-1:] if self.wan else b""))
        self.writer.write(payload)


class LostRouteAck:
    def __init__(self, writer):
        self.writer = writer

    def __getattr__(self, name):
        return getattr(self.writer, name)

    def write(self, payload):
        if payload == server.OK:
            print("first direct route ACK lost after local commit", flush=True)
            self.writer.transport.abort()
            return
        self.writer.write(payload)


class ObservedRelay(server.Relay):
    def __init__(self, database, omit_file, require_lookup, reject_wan_file, fault_file, route_report_fault, probe_boundary):
        super().__init__(64, 512, database)
        self.omit_file = omit_file
        self.waiting_for_lookup = require_lookup
        self.reject_wan_file = reject_wan_file
        self.fault = EcsFault(server, fault_file) if fault_file else None
        self.route_report_fault = route_report_fault
        self.probe_boundary = ProbeBoundary(server, probe_boundary, omit_file) if probe_boundary else None
        if self.fault:
            server.bridge = self.fault.bridge

    async def resolve_code(self, writer, code):
        await self.observed_lookup(super().resolve_code, writer, code)

    async def resolve_wan(self, writer, code):
        await self.observed_lookup(super().resolve_wan, writer, code, wan=True)

    async def observed_lookup(self, resolve, writer, code, wan=False):
        omit = self.omit_file.exists()
        if omit:
            self.omit_file.unlink()
        room = self.rooms.get(self.codes.get(code))
        prior = (len(room.guests), len(room.offers)) if room else None
        replacement = None
        if self.fault and room and not wan and not omit:
            replacement = await self.fault.rewrite_descriptor(room.direct_descriptor)
        if self.probe_boundary and room and not wan and not omit:
            replacement = await self.probe_boundary.describe(room)
        if self.route_report_fault and room and not wan and not omit:
            descriptor = room.direct_descriptor
            radmin = [descriptor[i:i+7] for i in range(66, len(descriptor), 7) if descriptor[i] == 4]
            if not radmin:
                raise RuntimeError("Radmin-only acceptance requires a local Radmin candidate")
            replacement = descriptor[:65] + bytes([len(radmin)]) + b"".join(radmin)
        await resolve(LookupReply(writer, omit, wan, replacement,
                                  disable_wan=bool(self.route_report_fault or self.probe_boundary)), code)
        if not omit:
            self.waiting_for_lookup = False
        if room:
            print(f"lookup route={'relay-only' if omit else 'advertised'} "
                  f"relay_members={prior[0]} relay_offers={prior[1]}", flush=True)

    async def join(self, *args):
        print("relay join requested", flush=True)
        if self.waiting_for_lookup:
            # Keep recovery deterministic if a cached invitation reaches the restarted
            # server before the guest has received the fresh loopback candidate.
            raise server.Rejected(server.UNAVAILABLE)
        await super().join(*args)

    async def report_direct_route(self, *args):
        if self.route_report_fault and self.route_report_fault.exists():
            self.route_report_fault.unlink()
            print("first direct route report rejected by local fixture", flush=True)
            raise server.Rejected(server.BUSY)
        await super().report_direct_route(*args)

    async def report_member_route(self, writer, room_id, guest_token, member, tick_bytes, path):
        if self.route_report_fault and os.getenv("TP31_MEMBER_ROUTE_FAULT") == "terminal":
            if path == server.ECS_PROBES_EXHAUSTED:
                print("FIXTURE_REPORT_ENDED", flush=True)
                raise server.Rejected(server.ENDED)
            if path in server.DIRECT_ROUTES:
                print("FIXTURE_REPORT_CONFLICT", flush=True)
                raise server.Rejected(server.ROUTE_CONFLICT)
        if path in server.DIRECT_ROUTES and self.route_report_fault and self.route_report_fault.exists():
            mode = self.route_report_fault.read_text(encoding="ascii").strip()
            self.route_report_fault.unlink()
            if mode == "reject":
                print("first direct route report rejected by local fixture", flush=True)
                raise server.Rejected(server.BUSY)
            if mode == "lose-ack":
                writer = LostRouteAck(writer)
        await super().report_member_route(writer, room_id, guest_token, member, tick_bytes, path)

    async def wan_offer(self, *args):
        if self.reject_wan_file is None or self.reject_wan_file.exists():
            if self.reject_wan_file is not None:
                mode = self.reject_wan_file.read_text(encoding="ascii").strip()
                if mode != "always":
                    self.reject_wan_file.unlink()
                if mode == "delay":
                    await asyncio.sleep(4)
            print("wan offer rejected by local fixture", flush=True)
            raise server.Rejected(server.UNAVAILABLE)
        print("wan offer forwarded", flush=True)
        await super().wan_offer(*args)


async def main(args):
    if args.bind != "127.0.0.1":
        raise ValueError("The acceptance fixture listens on loopback only")
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(args.cert, args.key)
    database = server.CodeReservations(args.room_code_db)
    try:
        relay = ObservedRelay(database, args.omit_file, args.require_lookup_before_join, args.reject_wan_file,
                              args.fault_file, args.route_report_fault, args.probe_boundary)
        await server.serve_relay(args, context, relay)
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
    parser.add_argument("--require-lookup-before-join", action="store_true")
    parser.add_argument("--reject-wan-file", type=Path)
    parser.add_argument("--fault-file", type=Path)
    parser.add_argument("--route-report-fault", type=Path)
    parser.add_argument("--probe-boundary", choices=("cancel-first", "cancel-second", "direct-fallback"))
    asyncio.run(main(parser.parse_args()))
