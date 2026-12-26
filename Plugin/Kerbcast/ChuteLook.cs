using System;

namespace Kerbcast
{
    /*
     * A stock parachute's look as one recorded number, and the way its canopy
     * faces, which the game turns into the chute part's own airflow each tick
     * (ModuleParachute.FixedUpdate) and so follows from the craft's recorded
     * motion and turn through the air without being recorded. The game also
     * shakes the canopy a few degrees by its own running clock, which no
     * recorded instant gives back, so a past canopy holds the airflow's line.
     * Stowed, armed included, is -1; the streamer opening runs from 0 to 0.5
     * and the full canopy from 0.5 to 1; a cut chute is
     * PartStateHistory.Broken, its canopy gone.
     */
    internal static class ChuteLook
    {
        public const float Stowed = -1f;
        public const float Streamer = 0.5f;
        public const float Cut = PartStateHistory.Broken;
        /* The game's cap on how far a canopy leans away from the others of its symmetry group, in degrees. */
        public const float MaxSpread = 45f;
        /* Slower than this through the air, in m/s, nothing turns the canopy. */
        public const double StillAirMps = 0.1;

        /* ModuleParachute.deploymentStates, in its order. */
        public const int StateStowed = 0, StateArmed = 1, StateStreamer = 2, StateOpen = 3, StateCut = 4;

        /* The look of a chute in game state `state` with its clip `animTime` of the way through. */
        public static float Of(int state, float animTime)
        {
            float t = float.IsNaN(animTime) ? 0 : Math.Min(1f, Math.Max(0f, animTime));
            switch (state)
            {
                case StateStreamer: return t * Streamer;
                case StateOpen: return Streamer + t * (1 - Streamer);
                case StateCut: return Cut;
                default: return Stowed;
            }
        }

        public static bool CanopyShown(float look) => look >= 0 && look <= 1;
        public static bool CapShown(float look) => look < 0;

        /* How far through its clip a shown canopy is, 0 to 1: the full canopy's clip when true, the streamer's otherwise. */
        public static bool Opening(float look, out float through)
        {
            if (look > Streamer)
            {
                through = Math.Min(1f, (look - Streamer) / (1 - Streamer));
                return true;
            }
            through = Math.Max(0f, look / Streamer);
            return false;
        }

        /* The lean of a chute whose symmetry group splays it `most` degrees once open: a third of it as a streamer, growing to all of it as the canopy opens. */
        public static float Spread(float most, float look)
        {
            if (!CanopyShown(look) || !(most > 0)) return 0;
            if (!Opening(look, out float t)) return most / 3;
            return most / (3 - 2 * t);
        }

        /* The game's full lean for a group of `symmetry` chutes, each set to lean `spreadAngle`. */
        public static float MostSpread(float spreadAngle, int symmetry) =>
            float.IsNaN(spreadAngle) ? 0 : Math.Min(MaxSpread, Math.Max(0f, spreadAngle * symmetry));

        /*
         * The way a point `offset` from the centre of mass of a craft at
         * `position` with `velocity`, turned by `attitude` and turning at
         * `rate`, moves through the air of a body spinning at `spin`: unit
         * length in the craft's own axes. Offset is in the craft's axes, the
         * rest in one frame. False when the point is all but still in the air.
         */
        public static bool TryAirflow(DVec3 position, DVec3 velocity, DVec3 spin, DQuat attitude, DVec3 rate, DVec3 offset, out DVec3 local)
        {
            local = default;
            var q = attitude.Normalized;
            if (!TryFlow(position, velocity, spin, q, rate, offset, out var air)) return false;
            local = q.Conjugate.Rotate(air);
            return true;
        }

        /* TryAirflow in the frame the state is given in. */
        private static bool TryFlow(DVec3 position, DVec3 velocity, DVec3 spin, DQuat attitude, DVec3 rate, DVec3 offset, out DVec3 air)
        {
            var turned = attitude.Rotate(offset);
            air = velocity - DVec3.Cross(spin, position + turned) + DVec3.Cross(rate, turned);
            double speed = air.Magnitude;
            if (!(speed > StillAirMps) || double.IsInfinity(speed)) return false;
            air = air * (1 / speed);
            return true;
        }

        /* ModuleParachute.rotationSpeedDPS: how fast the game turns a canopy toward its airflow. */
        public const double TurnDegPerS = 90;
        /* The game's physics tick, at which the turn is stepped. */
        public const double TurnStepS = 0.02;
        /* Long enough for the turn to swing a canopy all the way round, so where it started no longer shows. */
        public const double SettleS = 180 / TurnDegPerS;

        /*
         * The way the canopy at `offset` on craft `pid` faces at `ut`, in the
         * craft's own axes: the game turns it toward the airflow at no more
         * than TurnDegPerS, so it is stepped from the airflow SettleS before
         * `ut` through the recorded motion, a tick at a time. Read from the
         * history alone, so an instant shows the same however it is reached.
         * `spin` is the body's. False with no airflow anywhere in that time.
         */
        public static bool TryCanopyFacing(LightHistory ring, uint pid, double ut, DVec3 spin, DVec3 offset, out DVec3 local)
        {
            local = default;
            if (ring == null || !ring.TryMotionAt(pid, ut, out var now)) return false;
            double most = TurnDegPerS * Math.PI / 180 * TurnStepS;
            int steps = (int)Math.Ceiling(SettleS / TurnStepS);
            bool have = false;
            var facing = default(DVec3);
            for (int k = steps; k >= 0; k--)
            {
                if (!ring.TryMotionAt(pid, ut - k * TurnStepS, out var s)) continue;
                if (!TryFlow(s.Position, s.Velocity, spin, s.Attitude.Normalized, s.AngularVelocity, offset, out var air)) continue;
                facing = have ? TurnToward(facing, air, most) : air;
                have = true;
            }
            if (!have) return false;
            local = now.Attitude.Normalized.Conjugate.Rotate(facing);
            return true;
        }

        /* Unit `from` turned toward unit `to` by at most `most` radians, as Quaternion.RotateTowards turns a rotation. */
        public static DVec3 TurnToward(DVec3 from, DVec3 to, double most)
        {
            double angle = Math.Acos(Math.Max(-1, Math.Min(1, DVec3.Dot(from, to))));
            if (angle <= most) return to;
            var axis = DVec3.Cross(from, to);
            if (axis.Magnitude < 1e-9)
            {
                /* Straight back: any way round is as short. */
                axis = DVec3.Cross(from, Math.Abs(from.X) < 0.9 ? new DVec3(1, 0, 0) : new DVec3(0, 1, 0));
            }
            return DQuat.FromRotationVector(axis.Normalized * most).Rotate(from).Normalized;
        }
    }
}
