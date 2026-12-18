using System;
using System.Collections.Generic;
using System.Threading;

namespace TwinPlay
{
    internal sealed class RoomOutbox
    {
        private readonly object gate = new object();
        private readonly Queue<byte[]> controls = new Queue<byte[]>();
        private readonly Queue<byte[][]> images = new Queue<byte[][]>();
        private readonly Queue<byte[]> chatRequests = new Queue<byte[]>();
        private byte[] latestPlaybackHealth;
        private double playbackHealthQueuedAt;
        private RoomChatHistory chatHistory;
        private int chatCursor;
        private byte[][] frame;
        private int nextChunk;
        private double chunkAfter;
        private bool completed;

        public bool IsCompleted { get { lock (gate) return completed; } }

        public bool QueueControl(byte[] packet)
        {
            lock (gate)
            {
                if (completed)
                    return true;
                if (controls.Count == 32)
                    return false;
                controls.Enqueue(packet);
                Monitor.Pulse(gate);
                return true;
            }
        }

        public bool QueuePlaybackHealth(byte[] packet)
        {
            lock (gate)
            {
                if (completed)
                    return false;
                latestPlaybackHealth = packet;
                playbackHealthQueuedAt = PlaybackState.Now;
                Monitor.Pulse(gate);
                return true;
            }
        }

        public bool QueueImages(byte[][][] batch)
        {
            lock (gate)
            {
                if (completed || images.Count + batch.Length > 2)
                    return false;
                foreach (var item in batch)
                    images.Enqueue(item);
                Monitor.Pulse(gate);
                return true;
            }
        }

        public bool QueueChatRequest(byte[] packet)
        {
            lock (gate)
            {
                if (completed || chatRequests.Count >= 2)
                    return false;
                chatRequests.Enqueue(packet);
                Monitor.Pulse(gate);
                return true;
            }
        }

        public void StartChat(RoomChatHistory history, int cursor)
        {
            lock (gate)
            {
                chatHistory = history;
                chatCursor = cursor;
                Monitor.Pulse(gate);
            }
        }

        public void WakeChat()
        {
            lock (gate)
                Monitor.Pulse(gate);
        }

        public void ClearImages()
        {
            lock (gate)
            {
                images.Clear();
                if (nextChunk == 0)
                    frame = null;
            }
        }

        public byte[] Take()
        {
            lock (gate)
            {
                while (true)
                {
                    if (controls.Count > 0)
                        return controls.Dequeue();
                    if (completed)
                        return null;
                    if (latestPlaybackHealth != null)
                    {
                        var update = latestPlaybackHealth;
                        latestPlaybackHealth = null;
                        if (PlaybackState.Now - playbackHealthQueuedAt <= PlaybackHealthSnapshot.ReportSeconds)
                            return update;
                    }
                    if (chatRequests.Count > 0)
                        return chatRequests.Dequeue();
                    var chat = chatHistory == null ? null : chatHistory.At(chatCursor);
                    if (chat != null)
                    {
                        chatCursor++;
                        return chat;
                    }
                    if (frame == null)
                    {
                        if (images.Count == 0)
                        {
                            Monitor.Wait(gate);
                            continue;
                        }
                        frame = images.Dequeue();
                        nextChunk = 0;
                    }
                    var now = PlaybackState.Now;
                    if (now < chunkAfter)
                    {
                        Monitor.Wait(gate, Math.Max(1, (int)Math.Ceiling((chunkAfter - now) * 1000)));
                        continue;
                    }
                    var packet = frame[nextChunk++];
                    if (nextChunk == frame.Length)
                        frame = null;
                    chunkAfter = now + 0.005;
                    return packet;
                }
            }
        }

        public void Complete()
        {
            lock (gate)
            {
                completed = true;
                latestPlaybackHealth = null;
                frame = null;
                images.Clear();
                chatRequests.Clear();
                chatHistory = null;
                Monitor.Pulse(gate);
            }
        }
    }
}
