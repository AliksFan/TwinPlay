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

        public bool QueueImages(byte[][][] batch)
        {
            lock (gate)
            {
                if (completed || images.Count + batch.Length > 2 * AlignmentRequest.Count + 2)
                    return false;
                foreach (var item in batch)
                    images.Enqueue(item);
                Monitor.Pulse(gate);
                return true;
            }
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
                frame = null;
                images.Clear();
                Monitor.Pulse(gate);
            }
        }
    }
}
