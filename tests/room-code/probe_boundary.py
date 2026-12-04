"""Disconnect an actual loopback room stream while its direct probe is active."""

import asyncio
import struct

from ecs_fault_proxy import EcsFault


class ProbeBoundary(EcsFault):
    def __init__(self, server, mode, omit_flag):
        super().__init__(server, omit_flag)
        self.mode = mode
        self.release = omit_flag.with_name("drop-confirmed-direct")
        self.room = None
        self.dials = 0

    async def describe(self, room):
        descriptor = room.direct_descriptor
        first = 66
        if descriptor[first:first + 5] != b"\x04\x7f\x00\x00\x01" or len(descriptor) != first + 7:
            raise ValueError("The boundary test requires exactly one simulated Radmin candidate.")
        if self.forwarder is None:
            self.room = room
            self.target = struct.unpack_from("<H", descriptor, first + 5)[0]
            self.forwarder = await asyncio.start_server(self.forward, "127.0.0.1", 0)
        port = self.forwarder.sockets[0].getsockname()[1]
        return descriptor[:first + 5] + struct.pack("<H", port)

    async def forward(self, reader, writer):
        self.dials += 1
        dial = self.dials
        if self.mode == "direct-fallback" and dial == 2:
            async def drop_when_requested():
                while not self.release.exists():
                    await asyncio.sleep(.05)
                self.release.unlink()
                for socket in tuple(self.sockets):
                    socket.transport.abort()
                print("FIXTURE_CONFIRMED_DIRECT_DISCONNECTED", flush=True)

            drop = asyncio.create_task(drop_when_requested())
            try:
                await super().forward(reader, writer)
            finally:
                drop.cancel()
                await asyncio.gather(drop, return_exceptions=True)
            return
        try:
            if dial == {"cancel-first": 1, "cancel-second": 2}.get(self.mode):
                # Never fail the candidate ahead of the ECS stream. Leaving it open means the
                # production probe stops via connection cancellation, not a candidate rejection.
                guests = [guest for guest in self.room.guests if not guest.writer.is_closing()]
                if len(guests) != 1:
                    raise RuntimeError("Expected one active ECS guest before aborting the room stream.")
                guests[0].abort()
                print(f"FIXTURE_ECS_DISCONNECTED_DURING_DIRECT_PROBE round={dial}", flush=True)
                await asyncio.sleep(3)
        finally:
            await self.server.close(writer)
