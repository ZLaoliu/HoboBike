using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace HoboBike.Core
{
    public sealed class BikeWorldSaveData
    {
        public int FormatVersion { get; set; } = 1;
        public string WorldKey { get; set; } = string.Empty;
        public bool FreeRoamBikesUnlocked { get; set; }
        public uint NextBikeNetId { get; set; } = 1000;
        public Dictionary<string, float> SpotRespawnReadyGameTime { get; set; } = new(StringComparer.Ordinal);
        public List<WorldBikeState> Bikes { get; set; } = new();
    }

    /// <summary>
    /// Zero-reflection, IL2CPP-safe line-structured JSON/key-value world save serializer.
    /// Persists host-authoritative bike states, ownership, paint, durability, and spawn spot cooldowns
    /// into BepInEx/config/HoboBike/saves/&lt;worldKey&gt;.json without touching vanilla .sav files.
    /// </summary>
    public static class BikeSaveSerializer
    {
        public static string SanitizeFileKey(string rawKey)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
                return "world_default";

            var sb = new StringBuilder(rawKey.Length);
            for (int i = 0; i < rawKey.Length; i++)
            {
                char c = rawKey[i];
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            string cleaned = sb.ToString().Trim('_');
            return cleaned.Length > 0 ? cleaned : "world_default";
        }

        public static string Serialize(BikeWorldSaveData data)
        {
            var sb = new StringBuilder(Math.Max(2048, data.Bikes.Count * 360 + 512));
            var inv = CultureInfo.InvariantCulture;

            sb.AppendLine("{");
            sb.AppendLine($"  \"formatVersion\": {data.FormatVersion},");
            sb.AppendLine($"  \"worldKey\": \"{Escape(data.WorldKey)}\",");
            sb.AppendLine($"  \"freeRoamBikesUnlocked\": {(data.FreeRoamBikesUnlocked ? "true" : "false")},");
            sb.AppendLine($"  \"nextBikeNetId\": {data.NextBikeNetId},");

            sb.AppendLine("  \"spotCooldowns\": [");
            int cdIdx = 0;
            foreach (var kv in data.SpotRespawnReadyGameTime)
            {
                string comma = ++cdIdx < data.SpotRespawnReadyGameTime.Count ? "," : "";
                sb.AppendLine($"    {{\"spot\":\"{Escape(kv.Key)}\",\"readyAt\":{kv.Value.ToString("R", inv)}}}{comma}");
            }
            sb.AppendLine("  ],");

            sb.AppendLine("  \"bikes\": [");
            for (int i = 0; i < data.Bikes.Count; i++)
            {
                var b = data.Bikes[i];
                string comma = i + 1 < data.Bikes.Count ? "," : "";
                sb.Append("    {");
                sb.Append($"\"netId\":{b.NetId},");
                sb.Append($"\"spot\":\"{Escape(b.SpawnSpotKey)}\",");
                sb.Append($"\"quality\":{(int)b.Stats.Quality},");
                sb.Append($"\"model\":{(int)b.Stats.ModelArchetype},");
                sb.Append($"\"lockKind\":{(int)b.Stats.LockKind},");
                sb.Append($"\"lockStars\":{b.Stats.LockStars},");
                sb.Append($"\"topSpeed\":{b.Stats.TopSpeedMultiplier.ToString("R", inv)},");
                sb.Append($"\"accel\":{b.Stats.AccelerationAndClimb.ToString("R", inv)},");
                sb.Append($"\"staminaEff\":{b.Stats.StaminaEfficiency.ToString("R", inv)},");
                sb.Append($"\"maxDur\":{b.Stats.MaxDurability.ToString("R", inv)},");
                sb.Append($"\"value\":{b.Stats.AppraisedValue},");
                sb.Append($"\"defPaint\":{b.Stats.DefaultPaintRgba},");
                sb.Append($"\"dur\":{b.Durability.ToString("R", inv)},");
                sb.Append($"\"legal\":{(int)b.LegalStatus},");
                sb.Append($"\"ownerId\":\"{Escape(b.OwnerPlayerId)}\",");
                sb.Append($"\"ownerName\":\"{Escape(b.OwnerDisplayName)}\",");
                sb.Append($"\"allowTeam\":{(b.AllowTeammates ? "true" : "false")},");
                sb.Append($"\"lastRider\":\"{Escape(b.LastRiderPlayerId)}\",");
                sb.Append($"\"lockSeed\":{b.LockSeed},");
                sb.Append($"\"px\":{b.Position.X.ToString("R", inv)},");
                sb.Append($"\"py\":{b.Position.Y.ToString("R", inv)},");
                sb.Append($"\"pz\":{b.Position.Z.ToString("R", inv)},");
                sb.Append($"\"yaw\":{b.YawDegrees.ToString("R", inv)},");
                sb.Append($"\"paint\":{b.PaintRgba},");
                sb.Append($"\"skin\":{b.SkinIndex},");
                sb.Append($"\"launderPaint\":{(b.IsLaunderedPaint ? "true" : "false")},");
                sb.Append($"\"touched\":{b.LastTouchedGameTime.ToString("R", inv)},");
                sb.Append($"\"customName\":\"{Escape(b.CustomName)}\",");
                sb.Append($"\"storedAnton\":{(b.IsStoredWithAnton ? "true" : "false")},");
                sb.Append($"\"launderedAt\":{b.LaunderedAtGameTime.ToString("R", inv)},");
                sb.Append($"\"spawnedAt\":{b.SpawnedAtGameTime.ToString("R", inv)}");
                sb.AppendLine($"}}{comma}");
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            return sb.ToString();
        }

        public static bool TryDeserialize(string json, out BikeWorldSaveData data)
        {
            data = new BikeWorldSaveData();
            if (string.IsNullOrWhiteSpace(json))
                return false;

            try
            {
                var lines = json.Split('\n');
                bool inCooldowns = false;
                bool inBikes = false;

                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0) continue;

                    if (line.StartsWith("\"spotCooldowns\"", StringComparison.Ordinal))
                    {
                        inCooldowns = true;
                        inBikes = false;
                        continue;
                    }
                    if (line.StartsWith("\"bikes\"", StringComparison.Ordinal))
                    {
                        inCooldowns = false;
                        inBikes = true;
                        continue;
                    }
                    if (line.StartsWith("]", StringComparison.Ordinal))
                    {
                        inCooldowns = false;
                        inBikes = false;
                        continue;
                    }

                    if (!inCooldowns && !inBikes)
                    {
                        if (TryReadScalar(line, "formatVersion", out string fv) && int.TryParse(fv, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                            data.FormatVersion = v;
                        else if (TryReadQuotedString(line, "worldKey", out string wk))
                            data.WorldKey = wk;
                        else if (TryReadScalar(line, "freeRoamBikesUnlocked", out string u))
                            data.FreeRoamBikesUnlocked = string.Equals(u, "true", StringComparison.OrdinalIgnoreCase);
                        else if (TryReadScalar(line, "nextBikeNetId", out string nid) && uint.TryParse(nid, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint nextId))
                            data.NextBikeNetId = Math.Max(1000u, nextId);
                    }
                    else if (inCooldowns && line.StartsWith("{", StringComparison.Ordinal))
                    {
                        var map = ParseFlatObject(line);
                        if (map.TryGetValue("spot", out string? spot) && !string.IsNullOrEmpty(spot) &&
                            map.TryGetValue("readyAt", out string? rStr) && float.TryParse(rStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float ready))
                        {
                            data.SpotRespawnReadyGameTime[spot] = ready;
                        }
                    }
                    else if (inBikes && line.StartsWith("{", StringComparison.Ordinal))
                    {
                        var map = ParseFlatObject(line);
                        if (TryBuildBike(map, out var bike))
                            data.Bikes.Add(bike);
                    }
                }

                return true;
            }
            catch
            {
                data = new BikeWorldSaveData();
                return false;
            }
        }

        public static bool SaveToFile(string path, BikeWorldSaveData data)
        {
            try
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string tmp = path + ".tmp";
                File.WriteAllText(tmp, Serialize(data), Encoding.UTF8);
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(tmp, path);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool LoadFromFile(string path, out BikeWorldSaveData data)
        {
            data = new BikeWorldSaveData();
            try
            {
                if (!File.Exists(path))
                    return false;
                string content = File.ReadAllText(path, Encoding.UTF8);
                return TryDeserialize(content, out data);
            }
            catch
            {
                data = new BikeWorldSaveData();
                return false;
            }
        }

        private static bool TryBuildBike(Dictionary<string, string> m, out WorldBikeState bike)
        {
            bike = new WorldBikeState();
            if (!TryGetUInt(m, "netId", out uint netId) || netId == 0)
                return false;

            bike.NetId = netId;
            bike.SpawnSpotKey = m.TryGetValue("spot", out var sp) ? sp : string.Empty;
            bike.Stats = new BikeStats
            {
                Quality = (BikeQualityTier)GetInt(m, "quality", 0),
                ModelArchetype = (BikeModelArchetype)GetInt(m, "model", 0),
                LockKind = (BikeLockKind)GetInt(m, "lockKind", 0),
                LockStars = Math.Clamp(GetInt(m, "lockStars", 1), 1, 4),
                TopSpeedMultiplier = GetFloat(m, "topSpeed", 1.7f),
                AccelerationAndClimb = GetFloat(m, "accel", 1.0f),
                StaminaEfficiency = GetFloat(m, "staminaEff", 0.85f),
                MaxDurability = GetFloat(m, "maxDur", 100f),
                AppraisedValue = GetInt(m, "value", 115),
                DefaultPaintRgba = GetUInt(m, "defPaint", 0x5E5B55FFu)
            };
            bike.Durability = GetFloat(m, "dur", bike.Stats.MaxDurability);
            bike.LegalStatus = (BikeLegalStatus)GetInt(m, "legal", 0);
            bike.OwnerPlayerId = m.TryGetValue("ownerId", out var oid) ? oid : string.Empty;
            bike.OwnerDisplayName = m.TryGetValue("ownerName", out var oname) ? oname : string.Empty;
            bike.AllowTeammates = GetBool(m, "allowTeam", false);
            bike.LastRiderPlayerId = m.TryGetValue("lastRider", out var lr) ? lr : string.Empty;
            bike.LockSeed = GetInt(m, "lockSeed", (int)netId);
            bike.Position = new Vec3(GetFloat(m, "px", 0f), GetFloat(m, "py", 0f), GetFloat(m, "pz", 0f));
            bike.YawDegrees = GetFloat(m, "yaw", 0f);
            bike.PaintRgba = GetUInt(m, "paint", bike.Stats.DefaultPaintRgba);
            bike.IsLaunderedPaint = GetBool(m, "launderPaint", false);
            bike.SkinIndex = (byte)Math.Clamp(GetInt(m, "skin", bike.IsLaunderedPaint ? 3 : (int)(netId % 3)), 0, 3);
            bike.LastTouchedGameTime = GetFloat(m, "touched", 0f);
            bike.CustomName = m.TryGetValue("customName", out var cn) ? cn : string.Empty;
            bike.IsStoredWithAnton = GetBool(m, "storedAnton", false);
            bike.LaunderedAtGameTime = m.ContainsKey("launderedAt")
                ? GetFloat(m, "launderedAt", 0f)
                : (bike.IsLaundered ? bike.LastTouchedGameTime : 0f);
            bike.SpawnedAtGameTime = m.ContainsKey("spawnedAt")
                ? GetFloat(m, "spawnedAt", 0f)
                : (bike.LegalStatus == BikeLegalStatus.StreetLocked ? bike.LastTouchedGameTime : 0f);
            return true;
        }

        private static Dictionary<string, string> ParseFlatObject(string line)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            int i = line.IndexOf('{');
            if (i < 0) return dict;
            i++;

            int n = line.Length;
            while (i < n)
            {
                while (i < n && (line[i] == ' ' || line[i] == ',' || line[i] == '\r')) i++;
                if (i >= n || line[i] == '}') break;

                if (line[i] != '"') { i++; continue; }
                string key = ReadJsonString(line, ref i);
                while (i < n && (line[i] == ' ' || line[i] == ':')) i++;
                if (i >= n) break;

                string val;
                if (line[i] == '"')
                {
                    val = ReadJsonString(line, ref i);
                }
                else
                {
                    int start = i;
                    while (i < n && line[i] != ',' && line[i] != '}' && line[i] != '\r') i++;
                    val = line.Substring(start, i - start).Trim();
                }

                dict[key] = val;
            }
            return dict;
        }

        private static string ReadJsonString(string s, ref int index)
        {
            // assumes s[index] == '"'
            index++;
            var sb = new StringBuilder();
            while (index < s.Length)
            {
                char c = s[index++];
                if (c == '\\' && index < s.Length)
                {
                    char esc = s[index++];
                    sb.Append(esc switch
                    {
                        '"' => '"',
                        '\\' => '\\',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => esc
                    });
                }
                else if (c == '"')
                {
                    break;
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static bool TryReadScalar(string line, string key, out string val)
        {
            val = string.Empty;
            string prefix = $"\"{key}\"";
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
            int colon = line.IndexOf(':', prefix.Length);
            if (colon < 0) return false;
            val = line.Substring(colon + 1).Trim().TrimEnd(',');
            return true;
        }

        private static bool TryReadQuotedString(string line, string key, out string val)
        {
            val = string.Empty;
            string prefix = $"\"{key}\"";
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
            int colon = line.IndexOf(':', prefix.Length);
            if (colon < 0) return false;
            int q = line.IndexOf('"', colon + 1);
            if (q < 0) return false;
            val = ReadJsonString(line, ref q);
            return true;
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "").Replace("\t", "\\t");
        }

        private static int GetInt(Dictionary<string, string> m, string k, int def) =>
            m.TryGetValue(k, out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : def;

        private static uint GetUInt(Dictionary<string, string> m, string k, uint def) =>
            m.TryGetValue(k, out var s) && uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint v) ? v : def;

        private static bool TryGetUInt(Dictionary<string, string> m, string k, out uint v)
        {
            v = 0;
            return m.TryGetValue(k, out var s) && uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
        }

        private static float GetFloat(Dictionary<string, string> m, string k, float def) =>
            m.TryGetValue(k, out var s) && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : def;

        private static bool GetBool(Dictionary<string, string> m, string k, bool def) =>
            m.TryGetValue(k, out var s) ? string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) : def;
    }
}
