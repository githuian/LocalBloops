using System.Text.Json.Serialization;

namespace Telementor.Garage61
{
    // The parts of Garage 61's API answers the app uses (https://garage61.net/api/openapi/v1.json).

    public sealed class G61List<T>
    {
        public T[]? Items { get; set; }
    }

    public sealed class G61Account
    {
        public string Id { get; set; } = "";
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string[]? ApiPermissions { get; set; }
        public G61Team[]? Teams { get; set; }

        [JsonIgnore]
        public string Name => $"{FirstName} {LastName}".Trim();
    }

    public sealed class G61Team
    {
        public string Name { get; set; } = "";
        public string Slug { get; set; } = "";
    }

    public sealed class G61Track
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        /// <summary>The layout.</summary>
        public string? Variant { get; set; }
        public string? Platform { get; set; }
        /// <summary>iRacing's TrackID.</summary>
        [JsonPropertyName("platform_id")] public string? PlatformId { get; set; }

        [JsonIgnore]
        public string FullName => string.IsNullOrEmpty(Variant) ? Name : $"{Name} ({Variant})";
    }

    public sealed class G61Car
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string? Platform { get; set; }
        /// <summary>iRacing's CarID.</summary>
        [JsonPropertyName("platform_id")] public string? PlatformId { get; set; }
    }

    public sealed class G61Driver
    {
        public string Id { get; set; } = "";
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
    }

    public sealed class G61Lap
    {
        public string Id { get; set; } = "";
        public G61Driver? Driver { get; set; }
        public G61Track? Track { get; set; }
        public G61Car? Car { get; set; }
        /// <summary>Seconds.</summary>
        public double LapTime { get; set; }
        public bool Clean { get; set; }
        public bool Joker { get; set; }
        public bool Discontinuity { get; set; }
        public bool Missing { get; set; }
        public bool Incomplete { get; set; }
        public bool Offtrack { get; set; }
        public bool Pitlane { get; set; }
        public bool PitIn { get; set; }
        public bool PitOut { get; set; }
        public bool CanViewTelemetry { get; set; }
        /// <summary>Garage 61 has the lap's iRacing ghost file.</summary>
        public bool GhostAvailable { get; set; }
        /// <summary>Taken to be iRacing's own number for the compound; Garage 61 doesn't say.</summary>
        public int? TireCompound { get; set; }

        [JsonIgnore]
        public string DriverName
        {
            get
            {
                string name = $"{Driver?.FirstName} {Driver?.LastName}".Trim();
                return name.Length > 0 ? name : "Unknown driver";
            }
        }

        /// <summary>A clean lap from line to line whose telemetry we may read.</summary>
        [JsonIgnore]
        public bool IsUsable => Id.Length > 0 && LapTime > 0 && Clean && CanViewTelemetry
            && !(Joker || Discontinuity || Missing || Incomplete || Offtrack || Pitlane || PitIn || PitOut);
    }
}
