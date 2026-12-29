using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using LightsOutCube.Model;
using LightsOutCube.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LightsOutCube.Tests
{
    [TestClass]
    public class CloudRegressionTests
    {
        [TestMethod]
        public void LegacySpeedRun_IsNotReadAsEmptyContainer()
        {
            const string json = "{\"LastPuzzleSolved\":3,\"SolvedCount\":3,\"TotalElapsedMs\":2500}";
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var reader = new DataContractJsonSerializer(typeof(ScoreStats));
            Assert.ThrowsException<SerializationException>(() => reader.ReadObject(stream));

            stream.Position = 0;
            var legacy = (SpeedRunSummary)new DataContractJsonSerializer(typeof(SpeedRunSummary)).ReadObject(stream);
            Assert.AreEqual(3, legacy.SolvedCount);
            Assert.AreEqual(2500L, legacy.TotalElapsedMs);
        }

        [TestMethod]
        public void Container_WithSpeedRuns_StillDeserializes()
        {
            const string json = "{\"SpeedRuns\":[{\"SolvedCount\":2,\"TotalElapsedMs\":1000}]}";
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var stats = (ScoreStats)new DataContractJsonSerializer(typeof(ScoreStats)).ReadObject(stream);
            Assert.AreEqual(1, stats.SpeedRuns.Count);
            Assert.AreEqual(2, stats.SpeedRuns[0].SolvedCount);
        }

        [TestMethod]
        public void SelectingSpeedRunWhileActive_DoesNotSelectSentinel()
        {
            var vm = new CubeViewModel();
            vm.SelectedPuzzle = 0;
            Assert.IsTrue(vm.IsSpeedRunMode);
            var puzzle = vm.SelectedPuzzle;
            vm.SelectedPuzzle = 0;
            Assert.IsTrue(vm.IsSpeedRunMode);
            Assert.AreEqual(puzzle, vm.SelectedPuzzle);
            Assert.AreNotEqual(0, vm.SelectedPuzzle);
            vm.StopSpeedRunCommand.Execute(null);
        }
    }
}
