"""Run the real HostSession and two real GuestSessions in separate processes."""

import asyncio
from contextlib import AsyncExitStack
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from typing import NamedTuple
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "relay30"))
from transport_probe import Fixture


class View(NamedTuple):
    mode: str
    revision: int
    slot: int
    position: float
    run: int
    timeline: int
    playing: bool
    current: int
    finished: bool
    default_control: bool
    entries: list
    admissions: int
    table_version: int


EMPTY_GUID = "00000000-0000-0000-0000-000000000000"


class ShortView(NamedTuple):
    mode: str
    selection: int
    round: int
    timeline: int
    work: str
    behavior: str
    status: str
    leader: str
    request: str
    playing: bool
    admissions: int


class Peer:
    def __init__(self, process):
        self.process = process

    @classmethod
    async def start(cls, stack, binary, env, label, *args):
        process = await asyncio.create_subprocess_exec(
            binary, *args, env={**env, "TWINPLAY_LOG_DIR": str(Path(env["TWINPLAY_LOG_DIR"], label))},
            stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE)
        peer = cls(process)
        stack.push_async_callback(peer.close)
        return peer, await peer.line()

    async def close(self):
        if self.process.returncode is None:
            self.process.stdin.close()
            try:
                await asyncio.wait_for(self.process.wait(), 5)
            except asyncio.TimeoutError:
                self.process.kill()
                await self.process.wait()

    async def line(self):
        result = await asyncio.wait_for(self.process.stdout.readline(), 10)
        if not result:
            raise AssertionError("room peer closed its output")
        return result.decode("ascii").rstrip("\r\n")

    async def send(self, request):
        self.process.stdin.write((request + "\n").encode("ascii"))
        await self.process.stdin.drain()
        return await self.line()

    async def expect(self, request, expected):
        actual = await self.send(request)
        assert actual == expected, (request, actual, expected)

    async def view(self):
        line = await self.send("view")
        if line == "waiting":
            return None
        mode, revision, slot, position, run, timeline, playing, entry, finished, default, entries, joins, version = line.split(" ")
        return View(mode, int(revision), int(slot), float(position), int(run), int(timeline), playing == "True",
                    int(entry), finished == "True", default == "True",
                    list(map(int, entries.split(","))) if entries else [], int(joins), int(version))

    async def wait(self, request, predicate):
        deadline = asyncio.get_running_loop().time() + 8
        while True:
            result = await request()
            if result is not None and predicate(result):
                return result
            assert asyncio.get_running_loop().time() < deadline, result
            await asyncio.sleep(0.025)

    async def wait_view(self, predicate):
        return await self.wait(self.view, predicate)

    async def wait_line(self, request, expected):
        return await self.wait(lambda: self.send(request), lambda result: result == expected)

    async def short_view(self):
        line = await self.send("short-view")
        if line == "waiting":
            return None
        mode, selection, round_id, timeline, work, behavior, status, leader, request, playing, joins = line.split()
        return ShortView(mode, int(selection), int(round_id), int(timeline), work, behavior, status, leader,
                         request, playing == "True", int(joins))

    async def wait_short(self, predicate):
        return await self.wait(self.short_view, predicate)

    async def publish(self, view, locator, expected="Applied", request=EMPTY_GUID):
        await self.expect(f"short-publish {view.selection} {locator} {request}", expected)

    async def end_short(self, view):
        await self.expect(f"short-end {view.selection} {view.round} {view.timeline}", "ok")


async def cinema(binary, env, local):
    async with AsyncExitStack() as stack:
        host, admission = await Peer.start(stack, binary, env, "cinema-host", "host", local, "false", "Free")
        host_id, invitation = admission.split()
        first, first_id = await Peer.start(stack, binary, env, "cinema-first", "first", invitation)
        second, second_id = await Peer.start(stack, binary, env, "cinema-second", "second", invitation)

        await first.wait_view(lambda v: v.mode == "Free" and v.admissions == 1 and v.slot == 5)
        await second.wait_line("member " + first_id, "3 False False Bilibili 2")
        await first.expect("personal 7", "ok")
        await second.wait_line("member " + first_id, "3 False False Bilibili 7")
        await second.wait_line("send before", "True")
        await first.wait_line("chat", "before")
        await host.expect("mode Cinema", "True")
        start = await first.wait_view(lambda v: v.mode == "Cinema")
        assert start.position == 130 and start.slot == 5 and start.current == start.entries[4]
        assert start.entries[2] != start.entries[4]
        await first.expect("source 1", "Local - 0")
        await second.expect("source 5", "Bilibili BV1Kb411W75N 2")
        await host.expect("personal 6", "ok")
        await second.expect("set 2 0 6", "Forbidden")
        await host.expect(f"permission {first_id} true", "ok")
        await host.expect(f"permission {second_id} true", "ok")
        await second.expect("set 2 0 6", "Applied")
        await host.expect(f"permission {second_id} false", "ok")
        await host.expect("playback Play 0", "ok")
        await first.wait_view(lambda v: v.playing)
        await first.expect(f"insert 5 {start.current} 9", "Applied")
        inserted = await second.wait_view(lambda v: v.slot == 6 and v.current == start.current)
        assert inserted.run == start.run and inserted.timeline == start.timeline and inserted.position >= 130
        await first.expect(f"move {start.current} 7 0", "Applied")
        ordered = await second.wait_view(lambda v: v.slot == 7 and v.current == start.current)
        assert ordered.run == start.run and ordered.timeline == start.timeline and ordered.playing
        await first.expect(f"clear {start.current}", "NeedsConfirmation")
        assert (await host.view()).revision == ordered.revision

        # Reorder the still-current entry once more while the initiator is confirming.
        await host.expect(f"move {start.current} 6 0", "Applied")
        moved = await first.wait_view(lambda v: v.slot == 6 and v.current == start.current)
        assert moved.run == start.run and moved.timeline == start.timeline
        await first.expect(f"clear {start.current} {start.run}", "Applied")
        advanced = await second.wait_view(lambda v: v.slot == 9)
        assert advanced.playing and advanced.position < 2 and advanced.entries[5] == 0 and advanced.run == start.run + 1
        await first.expect(f"clear {start.current} {start.run}", "Stale")
        await first.expect(f"clear {advanced.current} {advanced.run}", "Applied")
        ended = await second.wait_view(lambda v: v.finished)
        assert not ended.playing and ended.current == 0 and ended.position == 0 and ended.slot == 9
        await first.expect(f"select {start.entries[2]}", "Applied")
        await first.wait_view(lambda v: v.slot == 3 and not v.finished)
        await first.expect(f"clear {start.entries[2]} {advanced.run}", "Stale")
        await host.expect(f"select {ended.entries[4]}", "Applied")
        active = await first.wait_view(lambda v: v.slot == 5 and not v.finished)
        allocated = await asyncio.gather(first.send(f"set-id 2 {active.entries[1]} local"),
                                         host.send(f"insert-id {len(active.entries) + 1} 0 local"))
        assert all(reply.startswith("Applied:") for reply in allocated), allocated
        first_new, host_new = [int(reply.split(":")[1]) for reply in allocated]
        bindings = await second.wait_view(lambda v: v.entries[1] == first_new and v.entries[-1] == host_new)
        assert first_new != host_new and bindings.current == active.current
        await second.expect("source 2", "Local - 0")
        await second.expect(f"source {len(bindings.entries)}", "Local - 0")
        await host.expect("playback Seek 130", "ok")
        await second.wait_view(lambda v: v.position == 130 and v.run == active.run)
        await host.expect("mode Free", "True")
        free = await second.wait_view(lambda v: v.mode == "Free")
        assert free.position == 130 and free.slot == 5
        await second.wait_line("member " + host_id, "3 True False Bilibili 6")
        await second.wait_line("member " + first_id, "3 True False Bilibili 7")
        await first.wait_line("send after", "True")
        await second.wait_line("chat", "after")
        await host.expect(f"legacy {invitation} 10", "Incompatible")
        await host.expect(f"legacy {invitation} 11", "Incompatible")
        await host.expect(f"legacy {invitation} 12", "Incompatible")
        print("PASS three processes, default-follow, multiple editors, permission enforcement, separate personal lists, and chat", flush=True)
        print("PASS duplicate IDs, current relocation, confirmation, gap skipping, stale IDs, and end-of-list", flush=True)
        print("PASS simultaneous local placements return distinct assigned IDs to each origin", flush=True)
        print("PASS v10, v11 and v12 clients receive the incompatible-version response", flush=True)


async def layouts(binary, env, local):
    async with AsyncExitStack() as stack:
        host, admission = await Peer.start(stack, binary, env, "layout-host", "host", local, "false", "Free")
        _, invitation = admission.split()
        editor, editor_id = await Peer.start(stack, binary, env, "layout-editor", "first", invitation)
        follower, _ = await Peer.start(stack, binary, env, "layout-follower", "second", invitation)
        await host.expect("personal 6", "ok")
        await host.expect("mode Cinema", "True")
        base = await editor.wait_view(lambda v: v.mode == "Cinema")
        assert base.slot == 5 and base.position == 130 and not base.playing
        assert base.entries == [0, 0, 0, 0, base.current]
        await follower.wait_view(lambda v: v.mode == "Cinema")
        await follower.expect("source 5", "Bilibili BV1Kb411W75N 6")
        await follower.expect(f"layout {base.table_version} - {base.current}", "Forbidden")
        await host.expect(f"permission {editor_id} true", "ok")
        await editor.expect(f"layout {base.table_version} - {base.current} {base.current}", "Stale")
        await editor.expect(f"layout {base.table_version} - 0 0", "NeedsConfirmation")

        # Both actors submit an atomic edit against the very same table.
        outcomes = await asyncio.gather(
            host.send(f"layout-id {base.table_version} - 0 {base.current} local bangumi 0 0"),
            editor.send(f"layout-id {base.table_version} - 0 {base.current} local web:2 0 0"))
        assert sorted(reply.split(":")[0] for reply in outcomes) == ["Applied", "Stale"], outcomes
        moved = await follower.wait_view(lambda v: v.table_version == base.table_version + 1)
        assigned = int(next(reply.split(":")[1] for reply in outcomes if reply.startswith("Applied:")))
        assert moved.entries == [0, base.current, assigned, assigned + 1, 0, 0]
        assert moved.current == base.current and moved.slot == 2 and moved.position == 130
        assert moved.run == base.run and moved.timeline == base.timeline and not moved.playing
        await follower.expect("source 3", "Local - 0")

        await editor.expect(f"layout {moved.table_version} {base.run} 0 0 0 {assigned + 1} 0 0", "Applied")
        advanced = await follower.wait_view(lambda v: v.slot == 4)
        assert advanced.entries == [0, 0, 0, assigned + 1, 0, 0]
        assert advanced.current == assigned + 1 and advanced.position == 0 and not advanced.playing
        assert advanced.run == base.run + 1 and advanced.timeline == base.timeline + 1

        await host.expect("mode ShortVideo", "True")
        await editor.wait_view(lambda v: v.mode == "ShortVideo")
        await host.expect("mode Cinema", "True")
        restored = await editor.wait_view(lambda v: v.mode == "Cinema" and v.run > advanced.run)
        assert restored.entries == advanced.entries and restored.current == advanced.current
        assert restored.table_version == advanced.table_version + 1 and restored.position == 0 and not restored.playing
        await editor.expect(f"layout {advanced.table_version} - {assigned + 1}", "Stale")
        await host.expect("mode Free", "True")
        await editor.wait_view(lambda v: v.mode == "Free")
        await host.expect("personal 8", "ok")
        await host.expect("mode ShortVideo", "True")
        await editor.wait_view(lambda v: v.mode == "ShortVideo")
        await host.expect("mode Cinema", "True")
        reseeded = await editor.wait_view(lambda v: v.mode == "Cinema")
        assert reseeded.table_version == restored.table_version + 1
        assert reseeded.entries[:4] == [0, 0, 0, 0] and reseeded.entries[4] > assigned + 1
        await editor.expect("source 5", "Bilibili BV1Kb411W75N 8")
        await editor.expect(f"layout {restored.table_version} - 0", "Stale")

        # Exercise a maximum-payload layout with season-aware Bangumi entries using the real wire path.
        large = " ".join(["bangumi"] * 4096)
        await editor.expect(f"layout {reseeded.table_version} - {large}", "Applied")
        full = await follower.wait_view(lambda v: len(v.entries) == 4096)
        assert len(set(full.entries)) == 4096
        await follower.expect("source 4096", "Bangumi - 7")
        print("PASS atomic batch edit collision, authorization, stable clock, local placeholders and confirmation", flush=True)
        print("PASS short restore and short-to-cinema reseed from the current host personal table", flush=True)
        print("PASS 4096-entry Bangumi layout over the wire", flush=True)


async def reconnect(binary, env, local):
    async with AsyncExitStack() as stack:
        host, admission = await Peer.start(stack, binary, env, "resume-host", "host", local, "true", "Cinema")
        _, invitation = admission.split()
        first, first_id = await Peer.start(stack, binary, env, "resume-first", "first", invitation)
        await first.wait_view(lambda v: v.admissions == 1 and v.default_control)
        second, second_id = await Peer.start(stack, binary, env, "resume-second", "second", invitation)
        await second.wait_line("member " + first_id, "3 True False Missing 0")
        await second.wait_line("member " + second_id, "3 True False Missing 0")
        current = (await first.view()).current
        await first.wait_line("send before", "True")
        await second.wait_line("chat", "before")
        await host.expect("drop 0", "ok")
        await second.wait_line("member " + first_id, "3 True True Missing 0")
        await host.expect(f"permission {first_id} false", "ok")
        await host.expect("send during", "True")
        await second.wait_line("chat", "during")
        resumed = await first.wait_view(lambda v: v.admissions == 2)
        assert resumed.mode == "Cinema" and resumed.current == current and resumed.position == 130
        await first.wait_line("member " + first_id, "3 False False Missing 0")
        await first.wait_line("chat", "during")
        await first.expect("set 2 0 6", "Forbidden")
        await second.expect("set 2 0 6", "Applied")
        print("PASS default-on, offline revocation, resumed identity, current cinema snapshot, and chat replay", flush=True)


async def shorts(binary, env, local):
    async with AsyncExitStack() as stack:
        host, admission = await Peer.start(stack, binary, env, "short-host", "host", local, "true", "Cinema")
        host_id, invitation = admission.split()
        first, first_id = await Peer.start(stack, binary, env, "short-first", "first", invitation)
        await first.wait_view(lambda v: v.admissions == 1)
        second, second_id = await Peer.start(stack, binary, env, "short-second", "second", invitation)
        await second.wait_line("member " + host_id, "3 True False Missing 0")
        await host.expect(f"permission {second_id} false", "ok")
        await first.wait_line("send shorts", "True")
        await second.wait_line("chat", "shorts")

        long_before = await host.view()
        assert long_before.position == 130 and long_before.slot == 5
        await host.expect("playback Play 0", "ok")
        long_playing = await host.view()
        await host.expect("mode ShortVideo", "True")
        start = await first.wait_short(lambda v: v.mode == "ShortVideo")
        assert start.work == "-" and not start.playing and start.behavior == "Loop"
        await second.wait_short(lambda v: v.mode == "ShortVideo")
        await second.publish(start, "dy:7530154470030101795", "Forbidden")
        await first.publish(start, "bv:2")
        bili = await second.wait_short(lambda v: v.work.endswith("/?p=2"))
        assert bili.leader == first_id and bili.playing

        # Both clients report one ending on independent connections. Each stale end is followed
        # by an acknowledged stale command on that same stream as an ordering barrier.
        await asyncio.gather(first.end_short(bili), second.end_short(bili))
        replay = await first.wait_short(lambda v: v.round > bili.round)
        await first.publish(start, "bv:5", "Stale")
        await host.expect(f"permission {second_id} true", "ok")
        await second.publish(start, "bv:5", "Stale")
        await second.wait_short(lambda v: v.round == replay.round)
        after_duplicate = await host.short_view()
        assert after_duplicate == replay._replace(admissions=0)
        assert replay.round == bili.round + 1 and replay.timeline == bili.timeline + 1
        assert replay.selection == bili.selection and replay.work == bili.work and replay.playing

        await second.publish(replay, "dy:7530154470030101795")
        douyin = await first.wait_short(lambda v: v.work.endswith("/7530154470030101795"))
        assert douyin.leader == second_id and douyin.selection > replay.selection
        await first.end_short(replay)
        await first.publish(replay, "bv:5", "Stale")
        assert (await host.short_view()).round == douyin.round

        await host.expect("short-behavior AutoAdvance", "True")
        await asyncio.gather(first.end_short(douyin), second.end_short(douyin))
        pending = await second.wait_short(lambda v: v.status == "AwaitingWork")
        assert pending.request != EMPTY_GUID and pending.leader == second_id and not pending.playing
        assert pending.selection == douyin.selection and pending.round == douyin.round
        await first.publish(pending, "ep:29096", "Forbidden", pending.request)
        assert (await host.short_view()).request == pending.request
        # Manual takeover invalidates the earlier auto request, even while that member is fetching.
        await first.publish(pending, "ep:29096")
        bangumi = await second.wait_short(lambda v: v.work.endswith("/ep29096"))
        assert bangumi.request == EMPTY_GUID and bangumi.leader == first_id and bangumi.playing
        await second.publish(pending, "dy:7530154470030101796", "Stale", pending.request)
        await host.end_short(bangumi)
        pending = await first.wait_short(lambda v: v.status == "AwaitingWork" and v.selection == bangumi.selection)
        await first.publish(pending, "bv:3", request=pending.request)
        again = await second.wait_short(lambda v: v.work.endswith("/?p=3"))
        assert again.leader == first_id and again.status == "Idle" and again.playing
        await first.publish(pending, "bv:4", "Stale", pending.request)

        # Disconnect a pending assigned member and resume that same identity on the latest work.
        await second.end_short(again)
        pending = await first.wait_short(lambda v: v.status == "AwaitingWork" and v.selection == again.selection)
        await host.expect("drop 0", "ok")
        unavailable = await second.wait_short(lambda v: v.status == "LeaderUnavailable")
        assert unavailable.request == EMPTY_GUID and unavailable.work == again.work
        resumed = await first.wait_short(lambda v: v.admissions == 2)
        assert resumed.work == again.work and resumed.selection == again.selection and resumed.status == "LeaderUnavailable"
        await first.publish(pending, "bv:4", "Stale", pending.request)
        await second.publish(resumed, "dy:7530154470030101796")
        another = await first.wait_short(lambda v: v.work.endswith("/7530154470030101796"))
        await first.end_short(another)
        pending = await second.wait_short(lambda v: v.status == "AwaitingWork" and v.selection == another.selection)
        await host.expect(f"permission {second_id} false", "ok")
        unavailable = await second.wait_short(lambda v: v.status == "LeaderUnavailable")
        assert unavailable.request == EMPTY_GUID
        await second.publish(pending, "bv:4", "Forbidden", pending.request)

        await first.publish(unavailable, "bv:4")
        latest = await second.wait_short(lambda v: v.work.endswith("/?p=4"))
        await second.end_short(latest)
        pending = await first.wait_short(lambda v: v.status == "AwaitingWork" and v.selection == latest.selection)
        await first.expect(f"short-fail {pending.selection} {pending.request}", "Applied")
        failed = await second.wait_short(lambda v: v.status == "FeedUnavailable")
        assert not failed.playing and failed.request == EMPTY_GUID
        await host.expect("short-behavior Loop", "True")
        recovered = await second.wait_short(lambda v: v.behavior == "Loop" and v.playing)
        assert recovered.work == latest.work and recovered.round == latest.round + 1

        await asyncio.sleep(1.0)
        await host.expect("mode Cinema", "True")
        restored = await host.view()
        assert restored.mode == "Cinema" and restored.playing and restored.slot == 5 and restored.current == long_before.current
        assert long_playing.position <= restored.position < long_playing.position + 0.5
        await first.wait_view(lambda v: v.mode == "Cinema" and v.admissions == 2)
        await host.expect("send returned", "True")
        await first.wait_line("chat", "returned")
        await second.wait_line("chat", "returned")
        await host.expect("mode ShortVideo", "True")
        fresh = await first.wait_short(lambda v: v.mode == "ShortVideo" and v.work == "-")
        assert fresh.selection > recovered.selection
        await first.publish(recovered, "bv:4", "Stale")
        print("PASS Bilibili P, Bangumi ep and Douyin ID converge across three processes; stale and unauthorized publications fail", flush=True)
        print("PASS duplicate and delayed endings, one loop per round, latest leader, auto result, and manual takeover", flush=True)
        print("PASS pending leader disconnect/rejoin, revocation, feed failure, and independent long-video clock", flush=True)


async def start_short(binary, env, local):
    async with AsyncExitStack() as stack:
        host, admission = await Peer.start(stack, binary, env, "short-start-host", "host", local, "false", "ShortVideo")
        host_id, invitation = admission.split()
        guest, _ = await Peer.start(stack, binary, env, "short-start-guest", "guest", invitation)
        empty = await guest.wait_short(lambda v: v.mode == "ShortVideo")
        assert empty.selection > 0 and empty.work == "-" and not empty.playing
        await host.publish(empty, "bv:1")
        playing = await guest.wait_short(lambda v: v.leader == host_id and v.playing)
        await host.expect("mode Free", "True")
        state = await guest.wait_view(lambda v: v.mode == "Free")
        assert state.slot == 5 and state.position == 130 and not state.playing
        await host.expect(f"playback SetRate 2 {playing.round}", "ok")
        await host.expect("rate", "1")
        print("PASS direct short-room creation and original long-video position on exit", flush=True)


async def reservations(binary, env, local):
    async with AsyncExitStack() as stack:
        host, admission = await Peer.start(stack, binary, env, "reserve-host", "host", local, "false", "ShortVideo")
        host_id, invitation = admission.split()
        leader, leader_id = await Peer.start(stack, binary, env, "reserve-leader", "leader", invitation)
        follower, _ = await Peer.start(stack, binary, env, "reserve-follower", "follower", invitation)
        legacy, _ = await Peer.start(stack, binary, env, "reserve-legacy", "legacy13", invitation)
        initial = await follower.wait_short(lambda v: v.mode == "ShortVideo")
        await leader.wait_line("reservations", f"{initial.selection} ")
        await host.expect(f"permission {leader_id} true", "ok")
        first, second, unauthorized, replacement = (str(uuid4()) for _ in range(4))

        def snapshot(selection, *entries):
            return f"{selection} " + ",".join(sorted(entries))

        async def reserve(peer, view, token, work):
            await peer.expect(f"reserve {view.selection} {token} {work}", "True")

        async def use(peer, view, token, expected, request=EMPTY_GUID):
            await peer.expect(f"use-reservation {view.selection} {token} {request}", expected)

        await reserve(host, initial, first, "bv:2")
        await reserve(leader, initial, second, "dy:7712737964660477224")
        both = snapshot(initial.selection, f"{host_id}={first}", f"{leader_id}={second}")
        await follower.wait_line("reservations", both)
        await reserve(follower, initial, unauthorized, "bv:3")
        await use(follower, initial, unauthorized, "Forbidden")
        await use(leader, initial, first, "Unavailable")
        await follower.expect("reservations", both)
        await legacy.expect("reservations", "waiting")

        await use(host, initial, first, "Applied")
        bili = await legacy.wait_short(lambda view: view.work.endswith("/?p=2"))
        await follower.wait_line("reservations", snapshot(bili.selection, f"{leader_id}={second}"))
        await use(leader, initial, second, "Stale")
        await use(leader, bili, second, "Applied")
        douyin = await follower.wait_short(lambda view: "7712737964660477224" in view.work)
        await follower.wait_line("reservations", snapshot(douyin.selection))
        await host.expect("short-behavior AutoAdvance", "True")
        await reserve(leader, douyin, replacement, "bv:3")
        await follower.wait_line("reservations", snapshot(douyin.selection, f"{leader_id}={replacement}"))
        await follower.end_short(douyin)
        pending = await leader.wait_short(lambda view: view.status == "AwaitingWork")
        await use(host, pending, replacement, "Forbidden", pending.request)
        await use(leader, pending, replacement, "Applied", pending.request)
        next_bili = await follower.wait_short(lambda view: view.work.endswith("/?p=3"))
        assert next_bili.leader == leader_id

        await reserve(leader, next_bili, replacement, "bv:4")
        await follower.wait_line("reservations", snapshot(next_bili.selection, f"{leader_id}={replacement}"))
        await host.expect(f"permission {leader_id} false", "ok")
        await follower.wait_line("reservations", snapshot(next_bili.selection))
        await host.expect(f"permission {leader_id} true", "ok")
        await use(leader, next_bili, replacement, "Unavailable")
        await reserve(leader, next_bili, replacement, "bv:4")
        await reserve(host, next_bili, first, "bv:4")
        await follower.wait_line("reservations", snapshot(next_bili.selection, f"{leader_id}={replacement}", f"{host_id}={first}"))
        await host.expect("drop 0", "ok")
        await follower.wait_line("reservations", snapshot(next_bili.selection, f"{host_id}={first}"))
        await leader.wait_short(lambda view: view.admissions == 2)
        await leader.wait_line("reservations", snapshot(next_bili.selection, f"{host_id}={first}"))
        await use(leader, next_bili, replacement, "Unavailable")
        await reserve(leader, next_bili, replacement, "bv:4")
        await follower.wait_line("reservations", snapshot(next_bili.selection, f"{leader_id}={replacement}", f"{host_id}={first}"))
        await use(host, next_bili, first, "Applied")
        duplicate = await follower.wait_short(lambda view: view.work.endswith("/?p=4"))
        await follower.wait_line("reservations", snapshot(duplicate.selection))
        await reserve(host, duplicate, first, "bv:5")
        await follower.wait_line("reservations", snapshot(duplicate.selection, f"{host_id}={first}"))
        await reserve(host, duplicate, second, "-")
        await follower.expect("reservations", snapshot(duplicate.selection, f"{host_id}={first}"))
        await reserve(host, duplicate, first, "-")
        await follower.wait_line("reservations", snapshot(duplicate.selection))
        await host.expect("mode Free", "True")
        await follower.wait_line("reservations", snapshot(0))
        print("PASS negotiated v13 reservation snapshots, follower permissions, manual/automatic use, stale rounds, revocation, reconnect and duplicate work cleanup", flush=True)


async def run(binary, output, cert, key):
    fixture = Fixture(cert, key)
    await fixture.start()
    try:
        local = output / "simulated-local-source.mp4"
        local.touch()
        env = {**os.environ, "TWINPLAY_RELAY_HOST": "127.0.0.1", "TWINPLAY_RELAY_PORT": str(fixture.port),
               "TWINPLAY_RELAY_CERT_SHA256": fixture.pin, "TWINPLAY_LOG_DIR": str(output / "logs"),
               "TWINPLAY_ROOM_MODES_FIXTURE": str(local)}
        await cinema(binary, env, str(local))
        await layouts(binary, env, str(local))
        await reconnect(binary, env, str(local))
        await shorts(binary, env, str(local))
        await start_short(binary, env, str(local))
        await reservations(binary, env, str(local))
    finally:
        await fixture.stop()


if __name__ == "__main__":
    binary, openssl, output = sys.argv[1:]
    with tempfile.TemporaryDirectory(prefix="TwinPlay-room-modes-") as directory:
        cert, key = Path(directory, "cert.pem"), Path(directory, "key.pem")
        subprocess.run([openssl, "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                        "-subj", "/CN=relay.test", "-addext", "subjectAltName=DNS:relay.test",
                        "-keyout", str(key), "-out", str(cert)], check=True, capture_output=True)
        asyncio.run(run(binary, Path(output), cert, key))
