using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace LightsOutCube.Services
{
    // These shapes are stored in PlayFab and shared with the MAUI app; do not rename members.
    public sealed record SpeedRunCloudLevel(int PuzzleId, long TimeMs, bool Perfect);

    public sealed record SpeedRunCloudData(string RunId, int LevelsSolved, long TotalTimeMs, List<SpeedRunCloudLevel> Levels);

    public sealed record SpeedRunCloudObject(List<SpeedRunCloudData> Runs);

    [JsonSerializable(typeof(SpeedRunCloudObject))]
    internal partial class SpeedRunCloudJsonContext : JsonSerializerContext
    {
    }
}
