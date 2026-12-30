using System;

namespace HoboBike.Core
{
    public readonly struct Vec3 : IEquatable<Vec3>
    {
        public float X { get; }
        public float Y { get; }
        public float Z { get; }

        public Vec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static Vec3 Zero => new(0f, 0f, 0f);

        public float SqrMagnitude => X * X + Y * Y + Z * Z;
        public float Magnitude => MathF.Sqrt(SqrMagnitude);

        public float DistanceTo(Vec3 other)
        {
            float dx = X - other.X;
            float dy = Y - other.Y;
            float dz = Z - other.Z;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        public float HorizontalDistanceTo(Vec3 other)
        {
            float dx = X - other.X;
            float dz = Z - other.Z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }

        public Vec3 Normalized()
        {
            float mag = Magnitude;
            return mag > 1e-5f ? new Vec3(X / mag, Y / mag, Z / mag) : Zero;
        }

        public static float Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3 operator *(Vec3 a, float s) => new(a.X * s, a.Y * s, a.Z * s);

        public bool Equals(Vec3 other) =>
            MathF.Abs(X - other.X) < 1e-4f &&
            MathF.Abs(Y - other.Y) < 1e-4f &&
            MathF.Abs(Z - other.Z) < 1e-4f;

        public override bool Equals(object? obj) => obj is Vec3 other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(X, Y, Z);
        public override string ToString() => $"({X:F2}, {Y:F2}, {Z:F2})";
    }

    public enum BikeQualityTier : byte
    {
        Rusty = 0,
        Street = 1,
        Sport = 2,
        Luxury = 3
    }

    public enum BikeModelArchetype : byte
    {
        Normal = 0,
        Luxury = 1
    }

    public enum BikeLockKind : byte
    {
        ChainDial = 0,
        HeavyULock = 1
    }

    public enum BikeLegalStatus : byte
    {
        StreetLocked = 0,
        StolenIllegal = 1,
        LaunderedOwned = 2
    }

    public sealed class BikeStats
    {
        public BikeQualityTier Quality { get; set; }
        public BikeModelArchetype ModelArchetype { get; set; }
        public BikeLockKind LockKind { get; set; }
        public int LockStars { get; set; }
        public float TopSpeedMultiplier { get; set; }
        public float AccelerationAndClimb { get; set; }
        public float StaminaEfficiency { get; set; }
        public float MaxDurability { get; set; }
        public int AppraisedValue { get; set; }
        public uint DefaultPaintRgba { get; set; }

        public string TierDisplayName => BikeLocale.TierName(Quality);

        public string LockDisplayName => BikeLocale.LockName(LockKind, LockStars);

        public string LockStarsString => new string('★', Math.Clamp(LockStars, 1, 4));

        public string AppearanceSummary => BikeLocale.AppearanceSummary(Quality);

        public string EstimatedValueBand => BikeLocale.EstimatedValueBand(Quality);

        public BikeStats Clone() => new()
        {
            Quality = Quality,
            ModelArchetype = ModelArchetype,
            LockKind = LockKind,
            LockStars = LockStars,
            TopSpeedMultiplier = TopSpeedMultiplier,
            AccelerationAndClimb = AccelerationAndClimb,
            StaminaEfficiency = StaminaEfficiency,
            MaxDurability = MaxDurability,
            AppraisedValue = AppraisedValue,
            DefaultPaintRgba = DefaultPaintRgba
        };
    }

    public sealed class WorldBikeState
    {
        public uint NetId { get; set; }
        public string SpawnSpotKey { get; set; } = string.Empty;
        public BikeStats Stats { get; set; } = new();
        public float Durability { get; set; }
        public BikeLegalStatus LegalStatus { get; set; } = BikeLegalStatus.StreetLocked;

        public string OwnerPlayerId { get; set; } = string.Empty;
        public string OwnerDisplayName { get; set; } = string.Empty;
        public bool AllowTeammates { get; set; }

        public string LastRiderPlayerId { get; set; } = string.Empty;
        public string CurrentRiderPlayerId { get; set; } = string.Empty;

        public string ActiveLockpickerPlayerId { get; set; } = string.Empty;
        public string ActiveLockpickerName { get; set; } = string.Empty;
        public int LockSeed { get; set; }

        public Vec3 Position { get; set; }
        public float YawDegrees { get; set; }
        public float RollDegrees { get; set; }
        public float SpeedMps { get; set; }
        public float SteerAngleDegrees { get; set; }

        public uint PaintRgba { get; set; }
        public byte SkinIndex { get; set; }
        public bool IsLaunderedPaint { get; set; }
        public float LastTouchedGameTime { get; set; }

        public string CustomName { get; set; } = string.Empty;
        public bool IsStoredWithAnton { get; set; }
        public float LaunderedAtGameTime { get; set; }
        public float SpawnedAtGameTime { get; set; }

        public float PoliceImpoundProgress { get; set; }
        public int InspectingCopNetId { get; set; } = -1;

        public bool IsBeingRidden => !string.IsNullOrEmpty(CurrentRiderPlayerId);
        public bool IsBeingLockpicked => !string.IsNullOrEmpty(ActiveLockpickerPlayerId);
        public bool IsIllegal => LegalStatus == BikeLegalStatus.StolenIllegal;
        public bool IsLaundered => LegalStatus == BikeLegalStatus.LaunderedOwned && !string.IsNullOrEmpty(OwnerPlayerId);
        public float DurabilityRatio => Stats.MaxDurability > 0.01f ? Math.Clamp(Durability / Stats.MaxDurability, 0f, 1f) : 0f;

        public string GetDisplayName()
        {
            if (!string.IsNullOrWhiteSpace(CustomName))
                return CustomName.Trim();
            return BikeLocale.DefaultBikeDisplayName(Stats?.Quality, NetId);
        }

        public static string SanitizeCustomName(string? rawName, int maxLength = 16)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                return string.Empty;

            string trimmed = rawName.Trim();
            if (trimmed.Length == 0)
                return string.Empty;

            int cap = Math.Max(1, maxLength);
            Span<char> buf = trimmed.Length <= 64 ? stackalloc char[trimmed.Length] : new char[trimmed.Length];
            int len = 0;
            for (int i = 0; i < trimmed.Length && len < cap; i++)
            {
                char c = trimmed[i];
                if (c == '\r' || c == '\n' || c == '\t' || char.IsControl(c))
                    continue;
                buf[len++] = c;
            }
            return new string(buf.Slice(0, len)).Trim();
        }
    }

    public sealed class BikeTuningConfig
    {
        public float BaseWalkSpeedMps { get; set; } = 5.0f;
        public float GlobalSpeedScale { get; set; } = 1.0f;
        public float SprintBoostMultiplier { get; set; } = 1.35f;
        public float BaseRunStaminaPerSec { get; set; } = 8.5f;
        public float CruiseStaminaFraction { get; set; } = 0.20f;
        public float SprintStaminaMultiplier { get; set; } = 1.20f;
        public float FineValueRatio { get; set; } = 0.60f;
        public float ShortfallCrownsPer15SecExtraPrison { get; set; } = 25f;
        public float MaxExtraPrisonSeconds { get; set; } = 90f;
        public float ParkedImpoundDurationSec { get; set; } = 5.0f;
        public float ImpoundNearbyArrestRadius { get; set; } = 14.0f;
        public float PoliceRideDetectRadius { get; set; } = 22.0f;
        public float PoliceParkedDetectRadius { get; set; } = 16.0f;
        public float PoliceHalfFovDeg { get; set; } = 75.0f;
        public float PoliceCatchRadius { get; set; } = 2.4f;
        public float PoliceEscapeOutOfSightSec { get; set; } = 12.0f;
        public float AbandonedBikeTimeoutHours { get; set; } = 6.0f;
        public float FenceSellValueRatio { get; set; } = 0.42f;
        public float TradeInMaxDiscountFraction { get; set; } = 0.30f;

        public int MinActiveStreetBikes { get; set; } = 8;
        public int MaxActiveStreetBikes { get; set; } = 12;
        public int TargetMaxWildBikes
        {
            get => MaxActiveStreetBikes;
            set => MaxActiveStreetBikes = value;
        }
        public float RespawnCooldownMinHours { get; set; } = 12.0f;
        public float RespawnCooldownMaxHours { get; set; } = 24.0f;

        // Multi-bike fleet, Anton custody & wild bike rotation tuning
        public int MaxOwnedLaunderedBikes { get; set; } = 4;
        public int MaxAntonStoredBikes { get; set; } = 3;
        public float LaunderedStreetUnusedStealHours { get; set; } = 48.0f;
        public float WildBikeRotationHours { get; set; } = 12.0f;
        public float WildBikeDespawnMinPlayerDist { get; set; } = 35.0f;

        public int GetLaunderRequiredReputation(BikeQualityTier tier) => tier switch
        {
            BikeQualityTier.Rusty => 15,
            BikeQualityTier.Street => 25,
            BikeQualityTier.Sport => 40,
            BikeQualityTier.Luxury => 55,
            _ => 30
        };

        public float GetLaunderFeeRatio(BikeQualityTier tier) => tier switch
        {
            BikeQualityTier.Rusty => 0.45f,
            BikeQualityTier.Street => 0.50f,
            BikeQualityTier.Sport => 0.55f,
            BikeQualityTier.Luxury => 0.60f,
            _ => 0.50f
        };
    }
}
