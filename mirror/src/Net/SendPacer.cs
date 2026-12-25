// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using FlyingWormConsole3.LiteNetLib;

namespace X2Coop.Net
{
    /// <summary>
    /// Flow control for one peer's ReliableOrdered messages. LiteNetLib puts 64 packets on the
    /// wire whatever the link can take, then resends them on a timer that ignores queueing: on a
    /// 2 Mbit/s VPN a 187 KB save cost 2 MB. Messages wait here and are handed over only while
    /// fewer than <see cref="_window"/> bytes are unacknowledged. The window shrinks when a
    /// message takes much longer than the round trip and grows back otherwise.
    /// Main thread only, like NetTransport.
    /// </summary>
    internal sealed class SendPacer
    {
        // LiteNetLib never has more than 64 packets of 1 KB out per channel, so a larger window
        // would only hide a queue inside it.
        internal const int MinWindow = 24 * 1024, StartWindow = 32 * 1024, MaxWindow = 64 * 1024;

        private sealed class Item
        {
            public byte Channel;
            public byte[] Data;
            public int Offset, Length;
            public long SentMs;
        }

        private readonly Queue<Item>[] _lanes;
        private readonly int[] _laneInFlight; // messages, not bytes
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _window = StartWindow;
        private bool _slowed;       // the window was cut once: grow slowly from here on
        private long _lastCutMs;
        private int _inFlight;
        private int _minRttMs = -1;

        internal SendPacer(int channels)
        {
            _lanes = new Queue<Item>[channels];
            _laneInFlight = new int[channels];
            for (int i = 0; i < channels; i++) { _lanes[i] = new Queue<Item>(); }
        }

        /// <summary>Bytes accepted but not yet handed to LiteNetLib.</summary>
        internal int QueuedBytes { get; private set; }
        internal int Window { get { return _window; } }
        internal bool RttKnown { get { return _minRttMs >= 0; } }
        internal long AgeMs { get { return _clock.ElapsedMilliseconds; } }

        /// <summary>True once the peer has acknowledged everything sent on this channel.</summary>
        internal bool Clear(byte channel)
        {
            return _lanes[channel].Count == 0 && _laneInFlight[channel] == 0;
        }

        internal void NoteRtt(int ms)
        {
            if (_minRttMs < 0 || ms < _minRttMs) { _minRttMs = ms; }
        }

        /// <summary>The array is kept until it is sent: callers must not reuse it.</summary>
        internal void Offer(NetPeer peer, byte channel, byte[] data, int offset, int length)
        {
            _lanes[channel].Enqueue(new Item { Channel = channel, Data = data, Offset = offset, Length = length });
            QueuedBytes += length;
            Pump(peer);
        }

        /// <summary>Lower channels first, so a save transfer cannot hold up control messages.</summary>
        internal void Pump(NetPeer peer)
        {
            for (int ch = 0; ch < _lanes.Length; ch++)
            {
                while (_lanes[ch].Count > 0 && (_inFlight < _window || _laneInFlight[ch] == 0))
                {
                    Item it = _lanes[ch].Dequeue();
                    QueuedBytes -= it.Length;
                    it.SentMs = _clock.ElapsedMilliseconds;
                    peer.SendWithDeliveryEvent(it.Data, it.Offset, it.Length, it.Channel,
                        DeliveryMethod.ReliableOrdered, it);
                    it.Data = null;
                    _inFlight += it.Length;
                    _laneInFlight[ch]++;
                }
            }
        }

        internal void Delivered(NetPeer peer, object token)
        {
            Item it = token as Item;
            if (it == null) { return; }
            _inFlight -= it.Length;
            _laneInFlight[it.Channel]--;
            long now = _clock.ElapsedMilliseconds, took = now - it.SentMs;
            // One lost packet costs about two round trips; only a queue on the link costs more.
            if (took > 3 * Math.Max(0, _minRttMs) + 250)
            {
                if (now - _lastCutMs > took) // once per round trip
                {
                    _lastCutMs = now;
                    _slowed = true;
                    _window = Math.Max(MinWindow, _window * 3 / 4);
                }
            }
            else
            {
                _window = Math.Min(MaxWindow, _window + (_slowed ? it.Length / 4 : it.Length));
            }
            Pump(peer);
        }

        /// <summary>Forget what has not been sent yet (the session is ending).</summary>
        internal void DropQueued()
        {
            foreach (Queue<Item> q in _lanes) { q.Clear(); }
            QueuedBytes = 0;
        }
    }
}
