using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Telementor.Telemetry
{
    /// <summary>irsdk_TrkLoc values for PlayerTrackSurface.</summary>
    public static class TrackSurface
    {
        public const int NotInWorld = -1;
        public const int OffTrack = 0;
        public const int InPitStall = 1;
        public const int ApproachingPits = 2;
        public const int OnTrack = 3;
    }

    /// <summary>The subset of telemetry the overlay and lap recorder care about.</summary>
    public struct TelemetryFrame
    {
        public double SessionTime;
        public int Lap;
        public float LapDistPct;
        public float LapDist;
        public float Speed;      // m/s
        public float Throttle;   // 0..1, without the car's own blips when iRacing reports the raw pedal
        public float Brake;      // 0..1
        public int Gear;
        public float Steer;      // rad
        public bool OnPitRoad;
        public int TrackSurface;
        public bool IsOnTrack;
        public int? TireCompound;  // index into the session's DriverTires; null when unknown
        public float? Yaw;         // rad, counterclockwise
        public float? VelocityX;   // m/s, forwards
        public float? VelocityY;   // m/s, to the left
        public double? Lat, Lon;   // degrees; iRacing only has these in .ibt files, not live
    }

    public readonly struct VarAccessor
    {
        public static readonly VarAccessor Missing = new VarAccessor(-1, IrsdkVarType.Float);

        public readonly int Offset;
        public readonly IrsdkVarType Type;

        public VarAccessor(int offset, IrsdkVarType type)
        {
            Offset = offset;
            Type = type;
        }

        public bool Exists => Offset >= 0;

        public double Read(ReadOnlySpan<byte> rec, double fallback)
        {
            if (Offset < 0) return fallback;
            int size = Type switch
            {
                IrsdkVarType.Char or IrsdkVarType.Bool => 1,
                IrsdkVarType.Double => 8,
                _ => 4,
            };
            if (Offset + size > rec.Length) return fallback;
            var s = rec.Slice(Offset, size);
            return Type switch
            {
                IrsdkVarType.Char or IrsdkVarType.Bool => s[0],
                IrsdkVarType.Int or IrsdkVarType.BitField => BinaryPrimitives.ReadInt32LittleEndian(s),
                IrsdkVarType.Float => BinaryPrimitives.ReadSingleLittleEndian(s),
                IrsdkVarType.Double => BinaryPrimitives.ReadDoubleLittleEndian(s),
                _ => fallback,
            };
        }
    }

    /// <summary>Resolves var offsets once per connection/file and decodes records into frames.</summary>
    public sealed class VarLayout
    {
        public VarAccessor SessionTime, Lap, LapDistPct, LapDist, Speed, Throttle, ThrottleRaw, Brake, Gear,
            SteeringWheelAngle, OnPitRoad, PlayerTrackSurface, IsOnTrack, PlayerTireCompound,
            Yaw, VelocityX, VelocityY, Lat, Lon;

        public static VarLayout Build(IEnumerable<IrsdkVarHeader> headers)
        {
            var map = new Dictionary<string, IrsdkVarHeader>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in headers) map[h.Name] = h;

            VarAccessor Get(string name) =>
                map.TryGetValue(name, out var h) ? new VarAccessor(h.Offset, h.Type) : VarAccessor.Missing;

            return new VarLayout
            {
                SessionTime = Get("SessionTime"),
                Lap = Get("Lap"),
                LapDistPct = Get("LapDistPct"),
                LapDist = Get("LapDist"),
                Speed = Get("Speed"),
                Throttle = Get("Throttle"),
                ThrottleRaw = Get("ThrottleRaw"),
                Brake = Get("Brake"),
                Gear = Get("Gear"),
                SteeringWheelAngle = Get("SteeringWheelAngle"),
                OnPitRoad = Get("OnPitRoad"),
                PlayerTrackSurface = Get("PlayerTrackSurface"),
                IsOnTrack = Get("IsOnTrack"),
                PlayerTireCompound = Get("PlayerTireCompound"),
                Yaw = Get("Yaw"),
                VelocityX = Get("VelocityX"),
                VelocityY = Get("VelocityY"),
                Lat = Get("Lat"),
                Lon = Get("Lon"),
            };
        }

        public TelemetryFrame Read(ReadOnlySpan<byte> rec)
        {
            double throttle = Throttle.Read(rec, 0);
            int compound = (int)PlayerTireCompound.Read(rec, -1);
            return new TelemetryFrame
            {
                SessionTime = SessionTime.Read(rec, 0),
                Lap = (int)Lap.Read(rec, 0),
                LapDistPct = (float)LapDistPct.Read(rec, -1),
                LapDist = (float)LapDist.Read(rec, 0),
                Speed = (float)Speed.Read(rec, 0),
                // The lower of the two: a blip is throttle the pedal didn't ask for. Without a raw value, as reported.
                Throttle = (float)Math.Min(throttle, ThrottleRaw.Read(rec, throttle)),
                Brake = (float)Brake.Read(rec, 0),
                Gear = (int)Gear.Read(rec, 0),
                Steer = (float)SteeringWheelAngle.Read(rec, 0),
                OnPitRoad = OnPitRoad.Read(rec, 0) != 0,
                // Missing vars default to "fine" so older files still produce laps.
                TrackSurface = (int)PlayerTrackSurface.Read(rec, TrackSurfaceDefault),
                IsOnTrack = IsOnTrack.Read(rec, 1) != 0,
                TireCompound = compound >= 0 ? compound : null,
                Yaw = Yaw.Exists ? (float)Yaw.Read(rec, 0) : null,
                VelocityX = VelocityX.Exists ? (float)VelocityX.Read(rec, 0) : null,
                VelocityY = VelocityY.Exists ? (float)VelocityY.Read(rec, 0) : null,
                Lat = Lat.Exists ? Lat.Read(rec, 0) : null,
                Lon = Lon.Exists ? Lon.Read(rec, 0) : null,
            };
        }

        private const int TrackSurfaceDefault = Telemetry.TrackSurface.OnTrack;
    }
}
