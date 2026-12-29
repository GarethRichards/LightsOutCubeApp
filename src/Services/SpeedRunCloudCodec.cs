using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightsOutCube.Services
{
    internal sealed record CompactSpeedRunObject([property: JsonPropertyName("d")] string Data);

    [JsonSerializable(typeof(CompactSpeedRunObject))]
    internal partial class CompactSpeedRunJsonContext : JsonSerializerContext
    {
    }

    internal static class SpeedRunCloudCodec
    {
        private const int MaxObjectBytes = 1000;
        private const int MaxLevels = 10000;

        public static string Encode(SpeedRunCloudData run)
        {
            using var buffer = new MemoryStream();
            using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write((byte)1);
                writer.Write(run.RunId);
                writer.Write7BitEncodedInt(run.LevelsSolved);
                writer.Write7BitEncodedInt64(run.TotalTimeMs);
                foreach (var level in run.Levels)
                {
                    writer.Write7BitEncodedInt(level.PuzzleId);
                    writer.Write7BitEncodedInt64(level.TimeMs);
                    writer.Write(level.Perfect);
                }
            }

            var json = JsonSerializer.Serialize(new CompactSpeedRunObject(Convert.ToBase64String(buffer.ToArray())),
                CompactSpeedRunJsonContext.Default.CompactSpeedRunObject);
            if (Encoding.UTF8.GetByteCount(json) > MaxObjectBytes)
                throw new InvalidOperationException("Speed-run details exceed PlayFab's 1000-byte object limit.");
            return json;
        }

        public static SpeedRunCloudData Decode(string json)
        {
            var compact = JsonSerializer.Deserialize(json, CompactSpeedRunJsonContext.Default.CompactSpeedRunObject)
                ?? throw new InvalidDataException("Missing compact speed-run object.");
            using var buffer = new MemoryStream(Convert.FromBase64String(compact.Data));
            using var reader = new BinaryReader(buffer, Encoding.UTF8);
            if (reader.ReadByte() != 1)
                throw new InvalidDataException("Unsupported speed-run object version.");
            var runId = reader.ReadString();
            var count = reader.Read7BitEncodedInt();
            var totalTimeMs = reader.Read7BitEncodedInt64();
            if (count <= 0 || count > MaxLevels || totalTimeMs <= 0)
                throw new InvalidDataException("Invalid compact speed-run header.");
            var levels = new List<SpeedRunCloudLevel>(count);
            for (var index = 0; index < count; index++)
                levels.Add(new SpeedRunCloudLevel(reader.Read7BitEncodedInt(), reader.Read7BitEncodedInt64(), reader.ReadBoolean()));
            if (buffer.Position != buffer.Length)
                throw new InvalidDataException("Unexpected trailing speed-run data.");
            return new SpeedRunCloudData(runId, count, totalTimeMs, levels);
        }
    }
}
