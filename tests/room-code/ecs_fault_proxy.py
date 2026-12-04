"""Loopback-only fault injector for the ECS handoff integration test."""

import asyncio
import struct


class EcsFault:
    ROOM_HELLO = 29
    LEAVE = 3
    UPGRADE_COMMIT = 37
    UPGRADE_BARRIER = 38

    def __init__(self, server, flag):
        self.server = server
        self.flag = flag
        self.mode = None
        self.controlled_release = False
        self.release = flag.with_name("ecs-fault-release")
        self.target = None
        self.forwarder = None
        self.sockets = set()
        self.delay_count = 0
        self.delaying = False

    async def rewrite_descriptor(self, descriptor):
        if self.mode is not None or not self.flag.exists():
            return None
        first = 66
        if len(descriptor) < first + 7 or descriptor[0] != 2 or descriptor[first:first + 5] != b"\x02\x7f\x00\x00\x01":
            return None
        self.target = struct.unpack_from("<H", descriptor, first + 5)[0]
        mode = self.flag.read_text(encoding="ascii").strip()
        self.controlled_release = mode.endswith("-ready")
        self.mode = mode.removesuffix("-ready")
        self.flag.unlink()
        self.forwarder = await asyncio.start_server(self.forward, "127.0.0.1", 0)
        port = self.forwarder.sockets[0].getsockname()[1]
        print(f"FIXTURE_ARMED mode={self.mode}", flush=True)
        return descriptor[:first + 5] + struct.pack("<H", port) + descriptor[first + 7:]

    async def forward(self, guest_reader, guest_writer):
        host_writer = None
        tasks = []
        self.sockets.add(guest_writer)
        try:
            host_reader, host_writer = await asyncio.open_connection("127.0.0.1", self.target)
            self.sockets.add(host_writer)

            async def copy(reader, writer):
                while data := await reader.read(65536):
                    await self.server.send(writer, data)

            tasks = [asyncio.create_task(copy(guest_reader, host_writer)),
                     asyncio.create_task(copy(host_reader, guest_writer))]
            await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            for writer in (guest_writer, host_writer):
                if writer is not None:
                    self.sockets.discard(writer)
                    await self.server.close(writer)

    async def bridge(self, guest_reader, guest_writer, host_reader, host_writer, admission):
        targeted = False

        async def copy(reader, writer, from_host):
            nonlocal targeted
            try:
                while True:
                    header = await reader.readexactly(4)
                    size, = struct.unpack("<i", header)
                    if not 1 <= size <= 65572:
                        raise ValueError("Invalid room frame size in the test bridge.")
                    frame = await reader.readexactly(size)
                    message = frame[0]
                    if not from_host and message == self.ROOM_HELLO:
                        targeted = frame[21:30] == b"\x08QA-guest"
                    if targeted and not from_host and message == self.UPGRADE_COMMIT:
                        print("FIXTURE_COMMIT_RECEIVED", flush=True)
                        if self.controlled_release and not self.delay_count:
                            print("FIXTURE_COMMIT_HELD", flush=True)
                            deadline = asyncio.get_running_loop().time() + 20
                            while not self.release.exists() and asyncio.get_running_loop().time() < deadline:
                                await asyncio.sleep(.05)
                        if self.mode == "drop":
                            for socket in tuple(self.sockets):
                                socket.transport.abort()
                            print("FIXTURE_DROP_AFTER_PREVIEW", flush=True)
                            await asyncio.sleep(.15)
                    if targeted and not from_host and message == self.LEAVE and self.delaying:
                        print("FIXTURE_LEAVE_DURING_DELAY", flush=True)
                    if (targeted and from_host and message == self.UPGRADE_BARRIER
                            and self.mode in ("delay", "leave") and not self.delay_count):
                        self.delay_count += 1
                        self.delaying = True
                        print("FIXTURE_DELAY_BEGIN seconds=9", flush=True)
                        try:
                            await asyncio.sleep(9)
                        finally:
                            self.delaying = False
                        print("FIXTURE_DELAY_END", flush=True)
                    packet = header + frame
                    if admission.active:
                        admission.feed(packet, from_host)
                    await self.server.send(writer, packet)
            except (asyncio.IncompleteReadError, ConnectionError):
                return

        tasks = [asyncio.create_task(copy(guest_reader, host_writer, False)),
                 asyncio.create_task(copy(host_reader, guest_writer, True))]
        try:
            await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
