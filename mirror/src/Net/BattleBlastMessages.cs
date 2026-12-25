// Chungus integration: Nash Doggers. Not part of the upstream mod.
namespace X2Coop.Net
{
    public enum BattleBlastKind : byte
    {
        Throw = 1,    // Name (the game's name for its projectile) flies from From to To in an arc of Size degrees
        Blast = 2,    // an explosion of force Size at From; Name = the game's name for its sound
        Effect = 3,   // a picture and a sound at From; Name = the path of the sound
        Text = 4,     // Name rises above the thing with the host's number Size: damage, healing, stun, a miss
    }

    /// <summary>One thing to show. It never hurts, burns or removes anything: the deltas say what became of the battle.</summary>
    public struct BattleBlast
    {
        public BattleBlastKind Kind;
        public byte Screen;    // which part of the game the paths belong to + 1, 0 = none
        public int Size;
        public int FromX, FromY, FromZ, ToX, ToY, ToZ; // thousandths; To only for Throw
        public string Name, Prefab; // Prefab: the path of the picture inside the game's own files, or empty
    }

    /// <summary>H->G: things thrown and things that blow up in the battle the guest is watching (Battle/BattleBlasts.cs).</summary>
    public sealed class BattleBlastsMsg : NetMessage
    {
        internal const int MaxBlasts = 32;
        internal const int MaxNameBytes = 256;

        public BattleBlast[] Blasts = new BattleBlast[0];

        public override MsgType Type => MsgType.BattleBlasts;

        /// <summary>A path inside the game's own files. The game also uses ^ in its file names.</summary>
        internal static bool SafePath(string path)
        {
            return path != null && path.Length <= MaxNameBytes && ShowPopupMsg.SafePath(path.Replace('^', '_'));
        }

        internal override bool WriteBody(MsgWriter w)
        {
            if (Blasts == null || Blasts.Length > MaxBlasts) { return false; }
            w.Put(Blasts.Length);
            foreach (BattleBlast b in Blasts)
            {
                if (b.Kind < BattleBlastKind.Throw || b.Kind > BattleBlastKind.Text) { return false; }
                w.Put((byte)b.Kind);
                w.Put(b.Screen);
                w.Put(b.Size);
                w.Put(b.FromX);
                w.Put(b.FromY);
                w.Put(b.FromZ);
                if (!w.PutString(b.Name ?? string.Empty, MaxNameBytes) || !w.PutString(b.Prefab ?? string.Empty, MaxNameBytes)) { return false; }
                if (b.Kind != BattleBlastKind.Throw) { continue; }
                w.Put(b.ToX);
                w.Put(b.ToY);
                w.Put(b.ToZ);
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            int n = r.GetInt();
            if (r.Failed || n < 0 || n > MaxBlasts) { r.Fail(); return; }
            Blasts = new BattleBlast[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                var b = new BattleBlast { Kind = (BattleBlastKind)r.GetByte(), Screen = r.GetByte(), Size = r.GetInt(), FromX = r.GetInt(), FromY = r.GetInt(), FromZ = r.GetInt() };
                if (b.Kind < BattleBlastKind.Throw || b.Kind > BattleBlastKind.Text) { r.Fail(); return; }
                b.Name = r.GetString(MaxNameBytes);
                b.Prefab = r.GetString(MaxNameBytes);
                if (b.Kind == BattleBlastKind.Throw)
                {
                    b.ToX = r.GetInt();
                    b.ToY = r.GetInt();
                    b.ToZ = r.GetInt();
                }
                Blasts[i] = b;
            }
        }

        internal static BattleBlastsMsg Sample(System.Guid id)
        {
            return new BattleBlastsMsg
            {
                SessionId = id,
                Blasts = new[]
                {
                    new BattleBlast { Kind = BattleBlastKind.Throw, Size = 45, Name = "default^grenade_frag", Prefab = string.Empty,
                        FromX = 4500, FromY = 1200, FromZ = 2500, ToX = -100, ToY = 900, ToZ = 12500 },
                    new BattleBlast { Kind = BattleBlastKind.Blast, Screen = 4, Size = 500, Name = "explode^grenade_frag",
                        Prefab = "sfx/weapon/explode/grenade_frag.prefab", FromX = -100, FromY = 900, FromZ = 12500 },
                    new BattleBlast { Kind = BattleBlastKind.Effect, Screen = 4, Name = "sfx/teleport/teleport.ogg", Prefab = "sfx/teleport/teleport.prefab" },
                    new BattleBlast { Kind = BattleBlastKind.Text, Size = 1188, Name = "<color=red>12</color>", Prefab = string.Empty },
                },
            };
        }
    }
}
