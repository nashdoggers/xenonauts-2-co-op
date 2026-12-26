using System;

namespace X2Coop.Net
{
    /// <summary>
    /// Wire-message types for protocol v1 (spec section 6). Every message on the
    /// wire is: [MsgType:1][sessionId:16][payload] — the envelope lives in
    /// <see cref="MsgCodec"/>; this file is payload data only.
    ///
    /// MsgType values are EXPLICIT: never reorder or renumber. Additions pick
    /// the next free value so shipped builds never see shifted meanings.
    /// Values 20-21 are the T5.5 hash-verification pair (plan T5.5:
    /// HashReq{seq}, HashResp{seq, hash, count}); they are part of protocol v1
    /// here even though no sender exists until T5.5 lands.
    /// </summary>
    public enum MsgType : byte
    {
        // -- handshake -------------------------------------------------------
        Hello = 1,          // G->H  versions + player + pack stamps
        HelloAck = 2,       // H->G  accept / reject+reason
        // -- save transfer ---------------------------------------------------
        SaveOffer = 3,      // H->G  campaignId + baselineSeq + byteCount + sha256
        SaveChunk = 4,      // H->G  offset + <=64 KiB
        GuestReady = 5,     // G->H  "SaveAck": save loaded, ready for deltas
        // -- live replication --------------------------------------------------
        StateDelta = 6,     // H->G  seq + entity/component ops
        // -- recovery / session state ------------------------------------------
        ResyncReq = 7,      // G->H  reason -> host answers with new SaveOffer
        SessionNotice = 8,  // both  GuestJoined/GuestLeft/HostEnded/...
        // -- keepalive ---------------------------------------------------------
        Ping = 9,           // both  tick echo (2 s keepalive; 30 s = timeout)
        Pong = 10,          // both  reply echoing Ping.Ticks
        // -- live replication (latest-state lane) ------------------------------
        PosDelta = 11,      // H->G  T5.2: positions/clocks at ~2 Hz, Sequenced on ChannelPos
        // -- T5.5 desync verification -----------------------------------------
        HashReq = 20,       // H->G  compute world hash at seq
        HashResp = 21,      // G->H  seq + sha256 + hashed-item count
        // -- guest research orders (off unless the host enables them) ---------
        ResearchView = 30,    // H->G  epoch + revision + active key + project keys and names
        ResearchOrder = 31,   // G->H  42-byte order, checked by ResearchHost
        ResearchReceipt = 32, // H->G  34-byte answer
        // -- getting back in after a crash or drop ------------------------------
        SeatClaim = 100,      // G->H  random per-run token, sent just before Hello
        // -- popups and the end of the campaign (PopupMessages.cs, Mirror/PopupLink.cs) --
        CampaignEnd = 101,    // H->G  won or lost, and why
        ShowPopup = 102,      // H->G  the host's game opened this popup
        // -- drift check (DriftWatch) --------------------------------------------
        DriftCheck = 110,     // H->G  per-component hashes of a few entities at seq
        DriftReport = 111,    // G->H  which of them differ
        DriftStatus = 112,    // H->G  counters for the guest's panel
        // -- problem reports, so the guest never has to send log files (Reports/) --
        ReportLines = 113,    // G->H  warnings, errors and state lines, without names and addresses
        ReportReceipt = 114,  // H->G  that batch is written; 115 and 116 are free
        // -- guest workshop orders (off unless the host allows them), Orders/EngineeringWire.cs --
        EngineeringView = 40,    // H->G  bases, queues and projects
        EngineeringOrder = 41,   // G->H  one order, checked by EngineeringLink
        EngineeringReceipt = 42, // H->G  answer
        BuildView = 60,       // H->G  bases, buildings and people the guest may ask for (Orders/BuildMessages.cs)
        BuildOrder = 61,      // G->H  build or hire
        BuildReceipt = 62,    // H->G  answer
        BuildCellsReq = 63,   // G->H  where does this building fit?
        BuildCells = 64,      // H->G  cells the game allows

        // -- guest aircraft orders (AircraftMessages.cs, off unless the host allows them) --
        AircraftView = 55,    // H->G  aircraft, squadrons and targets
        AircraftOrder = 56,   // G->H  launch, redirect or return
        AircraftReceipt = 57, // H->G  answer
        // -- shared pause and speed (Orders/TimeRules.cs) ----------------------
        TimeRequest = 45,     // G->H  pause, go on, or a speed
        TimeReceipt = 46,     // H->G  the answer to one request
        TimeState = 47,       // H->G  speed, who paused, what the guest may do
        // -- pings and chat (Social/), never part of the world ----------------
        MapPing = 50,         // both  a map position to look at
        ChatLine = 51,        // both  one line of text, never logged
        ClockNotice = 52,     // H->G  clock paused or started, and by whom
        // -- the host's ground battle on the guest's screen (Battle/BattleWatch.cs; 65-74 are theirs) --
        BattleCues = 65,      // H->G  walking, shots and sounds to show (BattleCueMessages.cs)
        BattleBlasts = 68,    // H->G  things thrown and explosions to show (BattleBlastMessages.cs)
        BattleGoals = 66,     // H->G  the mission goals and notices on the host's screen (BattleGoalsMessages.cs)
        BattleTalk = 67,      // H->G  a conversation on the host's screen (BattleTalkMessages.cs)
        // -- guest soldier orders in battle (off unless the host enables them; 75-84 are theirs) --
        BattleSquad = 75,     // H->G  who commands whom, what they can do, what they can see
        BattleOrder = 76,     // G->H  one order, checked by BattleOrders
        BattleResult = 77,    // H->G  what became of it
        BattleReady = 78,     // G->H  ready to end the turn
        BattlePing = 79,      // both  a tile of the battle to look at (Social/SocialMessages.cs)
        HostPlace = 80,       // H->G  the screen the host is on or loading (HostPlaceMessage.cs)
        RenameOrder = 81,     // G->H  a new name for a soldier (Orders/RenameMessage.cs)
        // -- the host's air combat (AirCombatMessages.cs) ----------------------
        AirCombatStatus = 90, // H->G  phase + outcome + roster
        AirCombatFrame = 91,  // H->G  positions, while the host lets the guest watch
    }

    /// <summary>Why HelloAck refuses a join (HelloRejectReason.None = accepted).</summary>
    public enum HelloRejectReason : byte
    {
        None = 0,
        VersionMismatch = 1,   // protocolVer or modVer differs
        PackMismatch = 2,      // activePackStamps differ
        NotOnStrategy = 3,     // host is not on the Strategy screen
        SessionFull = 4,       // a guest is already attached (S1 = 1 guest)
    }

    /// <summary>GuestReady outcome (spec "SaveAck/GuestReady").</summary>
    public enum GuestReadyStatus : byte
    {
        Ready = 1,             // save loaded, world initialized, ready for deltas
        LoadFailed = 2,        // SaveGameSystem.LoadGame rejected the file
        WorldInitFailed = 3,   // loaded but world did not come up (bad state)
    }

    /// <summary>Why a guest asks for a full resync.</summary>
    public enum ResyncReason : byte
    {
        MissedDelta = 1,       // seq gap observed (reorder/loss beyond repair)
        HashMismatch = 2,      // T5.5 HashResp did not match host hash
        SaveLoadFailed = 3,    // guest failed to load a previous SaveOffer stream
        HostRequested = 4,     // the guest's game asks by itself (host is back, firewall, resyncMinutes timer)
        ManualRequest = 5,     // T3.6: the player pressed Reload map, and nothing else: the host then forgets failed copies
    }

    /// <summary>SessionNotice kinds (spec section 6).</summary>
    public enum SessionNoticeKind : byte
    {
        GuestJoined = 1,
        GuestLeft = 2,
        HostEnded = 3,
        HostLeftStrategy = 4,
        HostReturned = 5,
        Resynced = 6,
        GuestMirrorLost = 7,   // T3.6 G->H: guest's mirror world disposed mid-session (detached)
    }

    /// <summary>StateDelta operation kinds (the T5.2 coalescer emits these).</summary>
    public enum DeltaOpKind : byte
    {
        /// <summary>Component value write; Payload = serialized component.</summary>
        SetComponent = 1,
        /// <summary>New entity; Payload = serialized component bag (T5.x format).</summary>
        CreateEntity = 2,
        /// <summary>Entity removed; ComponentType/Payload unused.</summary>
        DeleteEntity = 3,
        /// <summary>Component removed from a live entity (rare); Payload unused.</summary>
        RemoveComponent = 4,
        /// <summary>Which steps of a long TimelineComponent are still active; Payload = Replication/TimelineFlags.</summary>
        TimelineFlags = 5,
    }

    /// <summary>
    /// Bounds applied by the codec. Every length-prefixed field validates
    /// against these BEFORE allocating - a malformed packet can never force a
    /// huge allocation or a read past the buffer.
    /// </summary>
    internal static class WireLimits
    {
        public const int SessionIdBytes = 16;        // Guid.ToByteArray size
        public const int Sha256Bytes = 32;
        public const int CommitHashCount = 4;        // artitas, assets, common, x2core (Commits.GetEnumerator order)

        public const int MaxModVersionBytes = 64;
        public const int MaxGameVersionBytes = 128;
        public const int MaxCommitHashBytes = 128;   // git hashes are ~40 chars
        public const int MaxPlayerNameBytes = 64;
        public const int MaxPackUidBytes = 128;
        public const int MaxPackVersionBytes = 64;
        public const int MaxPackStamps = 64;
        public const int MaxResyncDetailBytes = 256;
        public const int MaxHelloAckDetailBytes = 256; // human-readable reject text
        public const int MaxComponentTypeBytes = 1024;  // generic FullNames (MutationDelayedItemComponent`2<...>) comfortably exceed 256
        public const int MaxCampaignNameBytes = 128; // SaveOffer.campaignName (T3.2 review: CampaignId can be Guid.Empty)

        public const int MaxResearchProjects = 512;
        public const int MaxResearchNameBytes = 256;
        public const int ResearchOrderBytes = 42;    // GuestResearch.Wire.RequestBytes
        public const int ResearchReceiptBytes = 34;  // GuestResearch.Wire.ReceiptBytes
        public const int MaxDriftInts = 15000;       // one check or report; under one 64 KiB message
        public const int MaxDeltaOps = 4096;         // sanity cap; the frame budget keeps real batches far smaller
        public const int MaxOpPayloadBytes = 1024 * 1024; // the campaign timeline alone is over 32 KiB; the transport fragments
        public const int MaxChunkBytes = Protocol.MaxPayloadSize; // 64 KiB
    }

    /// <summary>One active-pack stamp carried by Hello (uid + version).</summary>
    public struct PackStamp
    {
        public string Uid;
        public string Version;
    }

    /// <summary>One entity/component operation inside a StateDelta batch.</summary>
    public struct DeltaOp
    {
        public int EntityId;             // Artitas Entity.ID is int32
        public DeltaOpKind Kind;
        public string ComponentType;     // full type name; empty for DeleteEntity
        public byte[] Payload;           // serialized component data; empty allowed
    }

    /// <summary>
    /// Base for all wire messages. SessionId is the ENVELOPE field: codec
    /// writes it on encode, fills it on decode. Guid.Empty is the pre-session
    /// sentinel (Hello, and HelloAck rejects); a live session carries a real id.
    /// </summary>
    public abstract class NetMessage
    {
        /// <summary>Envelope session id. Empty until a session is assigned.</summary>
        public Guid SessionId;

        public abstract MsgType Type { get; }

        /// <summary>Write payload. Return false on a bound violation (caller bug - encode fails).</summary>
        internal abstract bool WriteBody(MsgWriter w);

        /// <summary>Read payload. Fields are already bounds-checked by <see cref="MsgReader"/>.</summary>
        internal abstract void ReadBody(MsgReader r);

        /// <summary>Encode-size hint so big messages (SaveChunk) skip resize churn.</summary>
        internal virtual int SizeHint => 128;
    }

    /// <summary>
    /// G->H join request. sessionId is Empty (pre-session). CommitHashes are the
    /// game's four repo hashes in Commits.GetEnumerator order (artitas, assets,
    /// common, x2core) - together with GameVersion they are the "gameVer+commits"
    /// parity check. CampaignId is null for a fresh lobby join.
    /// </summary>
    public sealed class HelloMsg : NetMessage
    {
        public int ProtocolVersion;
        public string ModVersion = string.Empty;
        public string GameVersion = string.Empty;
        public string[] CommitHashes = new string[WireLimits.CommitHashCount];
        public string PlayerName = string.Empty;   // transported, NEVER logged
        public PackStamp[] Packs = new PackStamp[0];
        public Guid? CampaignId;

        public override MsgType Type => MsgType.Hello;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(ProtocolVersion);
            if (!w.PutString(ModVersion, WireLimits.MaxModVersionBytes)) return false;
            if (!w.PutString(GameVersion, WireLimits.MaxGameVersionBytes)) return false;
            for (int i = 0; i < WireLimits.CommitHashCount; i++)
            {
                string h = CommitHashes != null && i < CommitHashes.Length ? CommitHashes[i] : string.Empty;
                if (!w.PutString(h, WireLimits.MaxCommitHashBytes)) return false;
            }
            if (!w.PutString(PlayerName, WireLimits.MaxPlayerNameBytes)) return false;
            if (Packs == null || Packs.Length > WireLimits.MaxPackStamps) return false;
            w.Put((ushort)Packs.Length);
            for (int i = 0; i < Packs.Length; i++)
            {
                if (!w.PutString(Packs[i].Uid ?? string.Empty, WireLimits.MaxPackUidBytes)) return false;
                if (!w.PutString(Packs[i].Version ?? string.Empty, WireLimits.MaxPackVersionBytes)) return false;
            }
            w.Put(CampaignId.HasValue);
            if (CampaignId.HasValue) w.PutGuid(CampaignId.Value);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            ProtocolVersion = r.GetInt();
            ModVersion = r.GetString(WireLimits.MaxModVersionBytes);
            GameVersion = r.GetString(WireLimits.MaxGameVersionBytes);
            CommitHashes = new string[WireLimits.CommitHashCount];
            for (int i = 0; i < WireLimits.CommitHashCount; i++)
            {
                CommitHashes[i] = r.GetString(WireLimits.MaxCommitHashBytes);
            }
            PlayerName = r.GetString(WireLimits.MaxPlayerNameBytes);
            int n = r.GetUShort();
            if (n > WireLimits.MaxPackStamps) { r.Fail(); Packs = new PackStamp[0]; }
            else
            {
                Packs = new PackStamp[n];
                for (int i = 0; i < n; i++)
                {
                    Packs[i].Uid = r.GetString(WireLimits.MaxPackUidBytes);
                    Packs[i].Version = r.GetString(WireLimits.MaxPackVersionBytes);
                }
            }
            bool has = r.GetBool();
            CampaignId = has ? r.GetGuid() : (Guid?)null;
        }
    }

    /// <summary>
    /// H->G join answer. On accept the ENVELOPE SessionId is the assigned
    /// session - the guest adopts it (the only message allowed to carry a
    /// non-empty id while the receiver still expects Empty). On reject the
    /// envelope stays Empty, RejectReason is the machine code and Detail is
    /// the human-readable reason ("mod version 0.0.0 != 0.1.0") the guest UI
    /// shows verbatim - the guest cannot reconstruct it, it does not know the
    /// host's versions.
    /// </summary>
    public sealed class HelloAckMsg : NetMessage
    {
        public bool Accepted;
        public HelloRejectReason RejectReason = HelloRejectReason.None;
        public string Detail = string.Empty;    // reject text; "" on accept

        public override MsgType Type => MsgType.HelloAck;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Accepted);
            w.Put((byte)RejectReason);
            return w.PutString(Detail ?? string.Empty, WireLimits.MaxHelloAckDetailBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Accepted = r.GetBool();
            byte b = r.GetByte();
            if (b >= 1 && b <= 4) { RejectReason = (HelloRejectReason)b; }
            else if (b == 0) { RejectReason = HelloRejectReason.None; }
            else { r.Fail(); return; }
            Detail = r.GetString(WireLimits.MaxHelloAckDetailBytes);
        }
    }

    /// <summary>
    /// H->G "I am about to stream a save". Payload SessionId restates the
    /// envelope id per spec table - receivers may cross-check equality. Rides
    /// the Save channel so it stays ordered ahead of its SaveChunk stream.
    /// </summary>
    public sealed class SaveOfferMsg : NetMessage
    {
        public Guid OfferSessionId;    // payload copy of envelope SessionId (spec parity)
        public Guid CampaignId;
        public long BaselineSeq;
        public long ByteCount;
        public byte[] Sha256 = new byte[WireLimits.Sha256Bytes];
        /// <summary>
        /// T3.2 review fix (wire change, v1 never shipped): the Campaign
        /// archetype carries no GuidComponent, so CampaignId is Guid.Empty
        /// on real saves - an all-zeros id is useless as the T3.3 guest
        /// filename component. The campaign NAME (SaveGameSystem.
        /// GetCampaignName, the save-group directory identity) is the
        /// practical fallback. T3.3 filename rule: CampaignId when non-empty,
        /// else sanitized CampaignName, else OfferSessionId.
        /// </summary>
        public string CampaignName = string.Empty;

        public override MsgType Type => MsgType.SaveOffer;
        internal override int SizeHint => 96;

        internal override bool WriteBody(MsgWriter w)
        {
            w.PutGuid(OfferSessionId);
            w.PutGuid(CampaignId);
            w.Put(BaselineSeq);
            w.Put(ByteCount);
            if (Sha256 == null || Sha256.Length != WireLimits.Sha256Bytes) return false;
            w.Put(Sha256);
            return w.PutString(CampaignName, WireLimits.MaxCampaignNameBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            OfferSessionId = r.GetGuid();
            CampaignId = r.GetGuid();
            BaselineSeq = r.GetLong();
            ByteCount = r.GetLong();
            Sha256 = r.GetBytes(WireLimits.Sha256Bytes);
            CampaignName = r.GetString(WireLimits.MaxCampaignNameBytes);
        }
    }

    /// <summary>
    /// H->G one <=64 KiB save chunk. Offset is the byte position in the
    /// (compressed) save stream; the T3.x sender compresses before chunking -
    /// the codec treats Data as opaque.
    /// </summary>
    public sealed class SaveChunkMsg : NetMessage
    {
        public long Offset;
        public byte[] Data = new byte[0];  // length-prefixed, <= WireLimits.MaxChunkBytes

        public override MsgType Type => MsgType.SaveChunk;
        internal override int SizeHint => (Data != null ? Data.Length : 0) + 32;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Offset);
            if (Data == null || Data.Length > WireLimits.MaxChunkBytes) return false;
            w.PutBytesWithLength(Data);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Offset = r.GetLong();
            Data = r.GetBytesWithLength(WireLimits.MaxChunkBytes);
        }
    }

    /// <summary>G->H "save loaded, world initialized, ready for deltas".</summary>
    public sealed class GuestReadyMsg : NetMessage
    {
        public GuestReadyStatus Status = GuestReadyStatus.Ready;

        public override MsgType Type => MsgType.GuestReady;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put((byte)Status);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            byte b = r.GetByte();
            if (b >= 1 && b <= 3) { Status = (GuestReadyStatus)b; }
            else { r.Fail(); }
        }
    }

    /// <summary>
    /// Shared body codec for <see cref="StateDeltaMsg"/>/<see cref="PosDeltaMsg"/>:
    /// [seq:int64][hostSendTicks:int64][opCount:uint16][ops]. hostSendTicks is
    /// the host's UTC clock at send time (informational - the guest uses it for
    /// staleness/lag metrics, never for ordering; Seq is the ordering authority).
    /// Kind byte 1..5 = <see cref="DeltaOpKind"/>.
    /// </summary>
    internal static class DeltaOpWire
    {
        internal static bool WriteBody(MsgWriter w, long seq, long hostSendTicks, DeltaOp[] ops)
        {
            w.Put(seq);
            w.Put(hostSendTicks);
            if (ops == null || ops.Length > WireLimits.MaxDeltaOps) return false;
            w.Put((ushort)ops.Length);
            for (int i = 0; i < ops.Length; i++)
            {
                w.Put(ops[i].EntityId);
                byte kind = (byte)ops[i].Kind;
                if (kind < 1 || kind > 5) return false;
                w.Put(kind);
                if (!w.PutString(ops[i].ComponentType ?? string.Empty, WireLimits.MaxComponentTypeBytes)) return false;
                byte[] p = ops[i].Payload;
                if (p == null) { p = new byte[0]; }
                if (p.Length > WireLimits.MaxOpPayloadBytes) return false;
                w.PutBytesWithLength(p);
            }
            return true;
        }

        internal static void ReadBody(MsgReader r, out long seq, out long hostSendTicks, out DeltaOp[] ops)
        {
            seq = r.GetLong();
            hostSendTicks = r.GetLong();
            int n = r.GetUShort();
            if (n > WireLimits.MaxDeltaOps) { r.Fail(); ops = new DeltaOp[0]; return; }
            ops = new DeltaOp[n];
            for (int i = 0; i < n; i++)
            {
                ops[i].EntityId = r.GetInt();
                byte kind = r.GetByte();
                if (kind < 1 || kind > 5) { r.Fail(); ops = new DeltaOp[0]; return; }
                ops[i].Kind = (DeltaOpKind)kind;
                ops[i].ComponentType = r.GetString(WireLimits.MaxComponentTypeBytes);
                ops[i].Payload = r.GetBytesWithLength(WireLimits.MaxOpPayloadBytes);
            }
        }
    }

    /// <summary>
    /// H->G replication batch on the RELIABLE channel. Seq is the host's
    /// monotonic replication counter (first live delta = SaveOffer.BaselineSeq
    /// + 1) - the guest gap-detects on it, so a seq is burned even when encode
    /// or send fails mid-tick (rewinding would silently diverge instead).
    /// Ops are already tick-coalesced by T5.2; the codec only bounds count/size.
    /// </summary>
    public sealed class StateDeltaMsg : NetMessage
    {
        public long Seq;
        public long HostSendTicks;
        public DeltaOp[] Ops = new DeltaOp[0];

        /// <summary>The next seq belongs to the same host tick; apply them together.</summary>
        public bool More;

        public override MsgType Type => MsgType.StateDelta;
        internal override int SizeHint => 256;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put((byte)(More ? 1 : 0));
            return DeltaOpWire.WriteBody(w, Seq, HostSendTicks, Ops);
        }

        internal override void ReadBody(MsgReader r)
        {
            More = r.GetByte() != 0;
            DeltaOpWire.ReadBody(r, out Seq, out HostSendTicks, out Ops);
        }
    }

    /// <summary>
    /// H->G latest-state batch (T5.2): client-derivable/positional component
    /// snapshots (Position/Velocity/CampaignPlayTime/GeoscapeDateTime) sent at
    /// ~1-2 Hz on <see cref="Protocol.ChannelPos"/> with Sequenced delivery -
    /// a dropped packet is superseded by the next tick, so it never resends
    /// and never stalls the reliable channel. Seq is a SEPARATE counter from
    /// <see cref="StateDeltaMsg.Seq"/> (latest-state seq space); the guest must
    /// NOT gap-flag it against reliable seqs. Ops use the same DeltaOp shape
    /// (SetComponent only in practice).
    /// </summary>
    public sealed class PosDeltaMsg : NetMessage
    {
        public long Seq;
        public long HostSendTicks;
        public DeltaOp[] Ops = new DeltaOp[0];

        public override MsgType Type => MsgType.PosDelta;
        internal override int SizeHint => 256;

        internal override bool WriteBody(MsgWriter w)
        {
            return DeltaOpWire.WriteBody(w, Seq, HostSendTicks, Ops);
        }

        internal override void ReadBody(MsgReader r)
        {
            DeltaOpWire.ReadBody(r, out Seq, out HostSendTicks, out Ops);
        }
    }

    /// <summary>G->H resync request; the host answers with a fresh SaveOffer.</summary>
    public sealed class ResyncReqMsg : NetMessage
    {
        public ResyncReason Reason;
        public string Detail = string.Empty;   // diagnostic only; never shown to peers

        public override MsgType Type => MsgType.ResyncReq;

        internal override bool WriteBody(MsgWriter w)
        {
            byte b = (byte)Reason;
            if (b < 1 || b > 5) return false;
            w.Put(b);
            return w.PutString(Detail ?? string.Empty, WireLimits.MaxResyncDetailBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            byte b = r.GetByte();
            if (b >= 1 && b <= 5) { Reason = (ResyncReason)b; }
            else { r.Fail(); return; }
            Detail = r.GetString(WireLimits.MaxResyncDetailBytes);
        }
    }

    /// <summary>Both directions: session-state notifications.</summary>
    public sealed class SessionNoticeMsg : NetMessage
    {
        public SessionNoticeKind Notice;

        public override MsgType Type => MsgType.SessionNotice;

        internal override bool WriteBody(MsgWriter w)
        {
            byte b = (byte)Notice;
            if (b < 1 || b > 7) return false;
            w.Put(b);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            byte b = r.GetByte();
            if (b >= 1 && b <= 7) { Notice = (SessionNoticeKind)b; }
            else { r.Fail(); }
        }
    }

    /// <summary>2 s keepalive. Ticks = sender UTC ticks; Pong echoes it.</summary>
    public sealed class PingMsg : NetMessage
    {
        public long Ticks;

        public override MsgType Type => MsgType.Ping;

        internal override bool WriteBody(MsgWriter w) { w.Put(Ticks); return true; }
        internal override void ReadBody(MsgReader r) { Ticks = r.GetLong(); }
    }

    /// <summary>Reply to Ping; Ticks is the echoed value (RTT = now - Ticks).</summary>
    public sealed class PongMsg : NetMessage
    {
        public long Ticks;

        public override MsgType Type => MsgType.Pong;

        internal override bool WriteBody(MsgWriter w) { w.Put(Ticks); return true; }
        internal override void ReadBody(MsgReader r) { Ticks = r.GetLong(); }
    }

    /// <summary>T5.5 H->G: "compute your world hash exactly at applied seq".</summary>
    public sealed class HashReqMsg : NetMessage
    {
        public long Seq;

        public override MsgType Type => MsgType.HashReq;

        internal override bool WriteBody(MsgWriter w) { w.Put(Seq); return true; }
        internal override void ReadBody(MsgReader r) { Seq = r.GetLong(); }
    }

    /// <summary>
    /// T5.5 G->H: world hash at HashReq.Seq. Count = number of hashed
    /// entity/component items - a cheap divergence-triage signal alongside Hash.
    /// </summary>
    public sealed class HashRespMsg : NetMessage
    {
        public long Seq;
        public byte[] Hash = new byte[WireLimits.Sha256Bytes];
        public int Count;

        public override MsgType Type => MsgType.HashResp;
        internal override int SizeHint => 64;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Seq);
            if (Hash == null || Hash.Length != WireLimits.Sha256Bytes) return false;
            w.Put(Hash);
            w.Put(Count);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Seq = r.GetLong();
            Hash = r.GetBytes(WireLimits.Sha256Bytes);
            Count = r.GetInt();
        }
    }

    /// <summary>H->G: what the guest may choose to research. Keys only mean something within one epoch.</summary>
    public sealed class ResearchViewMsg : NetMessage
    {
        public Guid Epoch;
        public long Revision;
        public long LastSequence;
        public int Active;
        public int[] Keys = new int[0];
        public string[] Names = new string[0];
        public int[] Ids = new int[0];      // the host's entity of each, to find what the guest clicked

        public override MsgType Type => MsgType.ResearchView;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Keys == null || Names == null || Ids == null || Keys.Length != Names.Length || Keys.Length != Ids.Length
                || Keys.Length > WireLimits.MaxResearchProjects) { return false; }
            w.PutGuid(Epoch);
            w.Put(Revision);
            w.Put(LastSequence);
            w.Put(Active);
            w.Put(Keys.Length);
            for (int i = 0; i < Keys.Length; i++)
            {
                w.Put(Keys[i]);
                if (!w.PutString(Names[i] ?? string.Empty, WireLimits.MaxResearchNameBytes)) { return false; }
            }
            foreach (int id in Ids) { w.Put(id); }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Epoch = r.GetGuid();
            Revision = r.GetLong();
            LastSequence = r.GetLong();
            Active = r.GetInt();
            int n = r.GetInt();
            if (r.Failed || n < 0 || n > WireLimits.MaxResearchProjects) { r.Fail(); return; }
            Keys = new int[n];
            Names = new string[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                Keys[i] = r.GetInt();
                Names[i] = r.GetString(WireLimits.MaxResearchNameBytes);
            }
            Ids = new int[n];
            for (int i = 0; i < n && !r.Failed; i++) { Ids[i] = r.GetInt(); }
        }
    }

    /// <summary>G->H: one fixed-size research order.</summary>
    public sealed class ResearchOrderMsg : NetMessage
    {
        public byte[] Data;

        public override MsgType Type => MsgType.ResearchOrder;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Data == null || Data.Length != WireLimits.ResearchOrderBytes) { return false; }
            w.Put(Data);
            return true;
        }

        internal override void ReadBody(MsgReader r) { Data = r.GetBytes(WireLimits.ResearchOrderBytes); }
    }

    /// <summary>H->G: the host's answer to one order.</summary>
    public sealed class ResearchReceiptMsg : NetMessage
    {
        public byte[] Data;

        public override MsgType Type => MsgType.ResearchReceipt;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Data == null || Data.Length != WireLimits.ResearchReceiptBytes) { return false; }
            w.Put(Data);
            return true;
        }

        internal override void ReadBody(MsgReader r) { Data = r.GetBytes(WireLimits.ResearchReceiptBytes); }
    }

    /// <summary>
    /// H->G: hashes the guest compares with its own world once it has applied Seq.
    /// Data is [entity, n, n x (type key, hash)]*; see DriftWatch for n &lt; 0 and hash 0.
    /// From..To is the host-id range Data covers completely; From > To means named entities only.
    /// </summary>
    public sealed class DriftCheckMsg : NetMessage
    {
        public long Seq;
        public int From;
        public int To;
        public int[] Data = new int[0];

        public override MsgType Type => MsgType.DriftCheck;
        internal override int SizeHint => 4096;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Seq);
            w.Put(From);
            w.Put(To);
            return DriftWire.Put(w, Data);
        }

        internal override void ReadBody(MsgReader r)
        {
            Seq = r.GetLong();
            From = r.GetInt();
            To = r.GetInt();
            Data = DriftWire.Get(r);
        }
    }

    /// <summary>G->H: answer to one DriftCheck. Items = values compared, -1 = could not compare at Seq. Data is [entity, type key, kind]*.</summary>
    public sealed class DriftReportMsg : NetMessage
    {
        public long Seq;
        public int Items;
        public int[] Data = new int[0];

        public override MsgType Type => MsgType.DriftReport;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Seq);
            w.Put(Items);
            return DriftWire.Put(w, Data);
        }

        internal override void ReadBody(MsgReader r)
        {
            Seq = r.GetLong();
            Items = r.GetInt();
            Data = DriftWire.Get(r);
        }
    }

    /// <summary>H->G: what the host's panel shows about the check.</summary>
    public sealed class DriftStatusMsg : NetMessage
    {
        public int Sweeps;
        public int Fixed;
        public int Open;
        public int Left;

        public override MsgType Type => MsgType.DriftStatus;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Sweeps);
            w.Put(Fixed);
            w.Put(Open);
            w.Put(Left);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Sweeps = r.GetInt();
            Fixed = r.GetInt();
            Open = r.GetInt();
            Left = r.GetInt();
        }
    }

    internal static class DriftWire
    {
        internal static bool Put(MsgWriter w, int[] d)
        {
            if (d == null || d.Length > WireLimits.MaxDriftInts) { return false; }
            w.Put(d.Length);
            foreach (int v in d) { w.Put(v); }
            return true;
        }

        internal static int[] Get(MsgReader r)
        {
            int n = r.GetInt();
            if (r.Failed || n < 0 || n > WireLimits.MaxDriftInts) { r.Fail(); return new int[0]; }
            var d = new int[n];
            for (int i = 0; i < n && !r.Failed; i++) { d[i] = r.GetInt(); }
            return d;
        }
    }
}
