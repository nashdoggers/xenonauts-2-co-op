using System;
using System.Collections.Generic;
using X2Coop.Net;

namespace X2Coop.AirWatch
{
    /// <summary>
    /// The guest's picture of the host's air combat: glides every aircraft from where it is drawn
    /// to where the newest frame puts it. No Unity types, so the unit tests can run it.
    /// </summary>
    public sealed class AirPicture
    {
        /// <summary>The panel's units: below the banner and the lines under it, with a line of its own on top.</summary>
        internal const float Top = 180f, Head = 26f, Full = 520f;

        /// <summary>How large the square is on a screen of this size, so that all of it can be seen.</summary>
        internal static float Side(float width, float height)
        {
            return Math.Max(160f, Math.Min(Full, Math.Min(width - 20f, height - Top - Head - 10f)));
        }

        public sealed class Plane
        {
            public int Id;
            public string Name;
            public bool Alien, Known;      // Known: a frame has placed it
            public int HitPoints, MaxHitPoints;
            public AirUnitState State;
            public float X, Z, Heading;    // map units, degrees clockwise from north
            internal float FromX, FromZ, FromHeading, ToX, ToZ, ToHeading;
        }

        public readonly List<Plane> Planes = new List<Plane>();
        public AirShotFrame[] Shots = new AirShotFrame[0];
        public int Speed;
        public int Frames { get; private set; }

        private int _number = int.MinValue;
        private float _at, _gap = 0.1f;

        public void SetRoster(AirUnitInfo[] units)
        {
            Planes.RemoveAll(p => Array.FindIndex(units, u => u.Id == p.Id) < 0);
            foreach (AirUnitInfo u in units)
            {
                Plane p = Find(u.Id);
                if (p == null) { Planes.Add(p = new Plane { Id = u.Id, HitPoints = u.HitPoints }); }
                p.Name = u.Name;
                p.Alien = u.Alien;
                p.MaxHitPoints = u.HitPoints;
            }
        }

        public Plane Find(int id) { return Planes.Find(p => p.Id == id); }

        /// <summary>False when the frame is not newer than the last one.</summary>
        public bool Add(AirCombatFrameMsg f, float now)
        {
            if (f.Number <= _number) { return false; }
            Step(now);
            if (Frames > 0) { _gap += (Math.Max(0.03f, Math.Min(0.5f, now - _at)) - _gap) * 0.2f; }
            _number = f.Number;
            _at = now;
            Frames++;
            Speed = f.Speed;
            Shots = f.Shots;
            foreach (AirUnitFrame u in f.Units)
            {
                Plane p = Find(u.Id);
                if (p == null) { continue; } // the roster is still on its way
                p.ToX = u.X / AirCombatFrameMsg.Scale;
                p.ToZ = u.Z / AirCombatFrameMsg.Scale;
                p.ToHeading = u.Heading * 360f / 256f;
                if (!p.Known) { p.X = p.ToX; p.Z = p.ToZ; p.Heading = p.ToHeading; }
                p.Known = true;
                p.FromX = p.X;
                p.FromZ = p.Z;
                p.FromHeading = p.Heading;
                p.HitPoints = u.HitPoints;
                p.State = u.State;
            }
            foreach (Plane p in Planes)
            {
                // Gone from the host's battle: it was removed after being shot down or leaving.
                if (p.Known && p.State == AirUnitState.Flying && Array.FindIndex(f.Units, u => u.Id == p.Id) < 0)
                {
                    p.State = AirUnitState.Destroyed;
                }
            }
            return true;
        }

        /// <summary>Move everything to where it should be drawn at this moment.</summary>
        public void Step(float now)
        {
            float t = Math.Max(0f, Math.Min(1f, (now - _at) / _gap));
            foreach (Plane p in Planes)
            {
                if (!p.Known) { continue; }
                p.X = p.FromX + (p.ToX - p.FromX) * t;
                p.Z = p.FromZ + (p.ToZ - p.FromZ) * t;
                float turn = (p.ToHeading - p.FromHeading) % 360f;
                if (turn > 180f) { turn -= 360f; } else if (turn < -180f) { turn += 360f; }
                p.Heading = (p.FromHeading + turn * t + 360f) % 360f;
            }
        }

        /// <summary>Square that holds every aircraft still in the fight. False when there is none.</summary>
        public bool Bounds(out float x, out float z, out float half)
        {
            float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
            foreach (Plane p in Planes)
            {
                if (!p.Known || p.State != AirUnitState.Flying) { continue; }
                x0 = Math.Min(x0, p.X); x1 = Math.Max(x1, p.X);
                z0 = Math.Min(z0, p.Z); z1 = Math.Max(z1, p.Z);
            }
            x = z = half = 0f;
            if (x0 > x1) { return false; }
            x = (x0 + x1) * 0.5f;
            z = (z0 + z1) * 0.5f;
            half = Math.Max(20f, Math.Max(x1 - x0, z1 - z0) * 0.5f * 1.25f);
            return true;
        }
    }
}
