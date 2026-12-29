using System.Collections.Generic;
using System.Runtime.Serialization;

namespace LightsOutCube.Model
{
    /// <summary>
    /// Container for aggregated score statistics persisted to disk.
    /// Holds a list of completed speed run summaries (oldest -> newest).
    /// </summary>
    [DataContract]
    public class ScoreStats
    {
        [DataMember(IsRequired = true)]
        public List<SpeedRunSummary> SpeedRuns { get; set; } = new List<SpeedRunSummary>();

        // DataContractJsonSerializer skips initializers, so restore the list if the file lacked it.
        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            SpeedRuns ??= new List<SpeedRunSummary>();
        }
    }
}
