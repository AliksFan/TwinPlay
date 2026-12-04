"use strict";

const bridge = window.chrome.webview;
const peers = new Map();
const label = "twinplay-room";
const protocol = "twinplay-room-v1";
const chunkSize = 12288;
const bufferLow = 65536;
const bufferHigh = 131072;
const iceServers = [
    { urls: "stun:stun.cloudflare.com:3478" },
    { urls: "stun:stun.l.google.com:19302" }
];

function notify(id, kind, value, extra) {
    bridge.postMessage({ Id: id, Kind: kind, Value: value, ...extra });
}

function close(peer, reason) {
    if (!peers.delete(peer.id)) return;
    peer.connection.close();
    notify(peer.id, "closed", reason);
}

async function selectedPair(connection) {
    const report = await connection.getStats();
    let pair;
    report.forEach(stat => {
        if (stat.type === "transport" && stat.selectedCandidatePairId) {
            pair = report.get(stat.selectedCandidatePairId);
        }
    });
    if (!pair) {
        report.forEach(stat => {
            if (stat.type === "candidate-pair" && stat.nominated && stat.state === "succeeded") pair = stat;
        });
    }
    if (!pair) throw new Error("No selected pair");
    function candidate(stat) {
        return { Address: stat.address, Port: stat.port, Type: stat.candidateType, Protocol: stat.protocol };
    }
    return { Local: candidate(report.get(pair.localCandidateId)), Remote: candidate(report.get(pair.remoteCandidateId)) };
}

function bind(peer, channel) {
    if (peer.channel || channel.label !== label || channel.protocol !== protocol ||
        !channel.ordered || channel.maxRetransmits !== null || channel.maxPacketLifeTime !== null) {
        channel.close();
        close(peer, "unexpected-channel");
        return;
    }
    peer.channel = channel;
    channel.binaryType = "arraybuffer";
    channel.bufferedAmountLowThreshold = bufferLow;
    channel.onopen = async () => {
        try {
            const pair = await selectedPair(peer.connection);
            if (peers.has(peer.id)) notify(peer.id, "open", null, pair);
        } catch {
            close(peer, "missing-candidate-pair");
        }
    };
    channel.onclose = () => close(peer, "remote-close");
    channel.onerror = () => close(peer, "sctp-error");
    channel.onmessage = event => {
        if (!(event.data instanceof ArrayBuffer) || event.data.byteLength < 2 || event.data.byteLength > chunkSize + 1) {
            close(peer, "invalid-data");
            return;
        }
        const data = new Uint8Array(event.data);
        if (data[0] === 0) {
            notify(peer.id, "data", btoa(String.fromCharCode(...data.subarray(1))));
        } else if (data.length === 5 && data[0] === 1) {
            data[0] = 2;
            if (channel.readyState === "open") channel.send(data);
        } else if (data.length === 5 && data[0] === 2) {
            notify(peer.id, "drained", null, { Sequence: new DataView(data.buffer).getInt32(1, true) });
        } else {
            close(peer, "invalid-data");
        }
    };
    channel.onbufferedamountlow = () => {
        if (peer.waitingForBuffer !== null) {
            notify(peer.id, "sent", null, { Sequence: peer.waitingForBuffer });
            peer.waitingForBuffer = null;
        }
    };
}

function newPeer(id) {
    const connection = new RTCPeerConnection({ iceServers, iceTransportPolicy: "all", bundlePolicy: "max-bundle" });
    const peer = { id, connection, channel: null, waitingForBuffer: null };
    peers.set(id, peer);
    connection.onconnectionstatechange = () => {
        if (connection.connectionState === "failed") close(peer, "ice-or-dtls-failed");
    };
    return peer;
}

async function shareDescription(peer, description) {
    const pc = peer.connection;
    await pc.setLocalDescription(description);
    const gathering = new Promise(resolve => {
        if (pc.iceGatheringState === "complete") {
            resolve();
            return;
        }
        const timer = setTimeout(finish, 2100);
        function finish() {
            clearTimeout(timer);
            pc.removeEventListener("icegatheringstatechange", check);
            resolve();
        }
        function check() {
            if (pc.iceGatheringState === "complete") finish();
        }
        pc.addEventListener("icegatheringstatechange", check);
    });
    await gathering;
    if (peers.has(peer.id)) notify(peer.id, "description", pc.localDescription.sdp);
}

async function handle(message) {
    const { id, kind, value, sequence } = message;
    let peer = peers.get(id);
    try {
        if (kind === "create" || kind === "offer") {
            if (peer) return;
            peer = newPeer(id);
            if (kind === "create") {
                bind(peer, peer.connection.createDataChannel(label, { protocol, ordered: true }));
                await shareDescription(peer, await peer.connection.createOffer());
            } else {
                peer.connection.ondatachannel = event => bind(peer, event.channel);
                await peer.connection.setRemoteDescription({ type: "offer", sdp: value });
                await shareDescription(peer, await peer.connection.createAnswer());
            }
        } else if (peer && kind === "answer") {
            await peer.connection.setRemoteDescription({ type: "answer", sdp: value });
        } else if (peer && kind === "send") {
            const chunk = atob(value);
            const bytes = new Uint8Array(chunk.length + 1);
            bytes.set(Uint8Array.from(chunk, character => character.charCodeAt(0)), 1);
            peer.channel.send(bytes);
            if (peer.channel.bufferedAmount > bufferHigh) peer.waitingForBuffer = sequence;
            else notify(id, "sent", null, { Sequence: sequence });
        } else if (peer && kind === "drain") {
            const bytes = new DataView(new ArrayBuffer(5));
            bytes.setUint8(0, 1);
            bytes.setInt32(1, sequence, true);
            peer.channel.send(bytes.buffer);
        } else if (peer && kind === "close") {
            close(peer, "local-close");
        }
    } catch (error) {
        const reason = kind + "-" + (error instanceof DOMException ? error.name : "error");
        if (peer) close(peer, reason);
        else notify(id, "closed", reason);
    }
}

bridge.addEventListener("message", event => handle(event.data));
notify(null, "ready");
