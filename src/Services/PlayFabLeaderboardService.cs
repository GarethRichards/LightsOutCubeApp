using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PlayFab;
using PlayFab.ClientModels;
using PlayFab.ProgressionModels;
using Data = PlayFab.DataModels;

namespace LightsOutCube.Services
{
    public sealed record CloudConsentResult(bool Accepted, string DisplayName);

    public sealed record PlayFabLeaderboardEntry(int Position, string DisplayName, int LevelsSolved, long DurationMilliseconds, SpeedRunCloudData Details);

    /// <summary>
    /// Uploads puzzle bests and speed runs to the PlayFab title shared with the MAUI app.
    /// The title id, statistic names and stored object format must stay in sync with that app.
    /// </summary>
    public sealed class PlayFabLeaderboardService
    {
        private const string SpeedRunStatistic = "SpeedRunBest";
        private const string SpeedRunLeaderboard = "SpeedRunOverall";
        private const string SpeedRunObject = "SpeedRunBest";
        private const string SpeedRunObjectA = "SpeedRunBestA";
        private const string SpeedRunObjectB = "SpeedRunBestB";

        public static PlayFabLeaderboardService Instance { get; } = new();

        public const int MaxDisplayNameLength = 25;
        private const string ConsentKey = "LightsOutCube.PlayFab.Consent";
        private const string DisplayNameKey = "LightsOutCube.PlayFab.DisplayName";
        private const string CustomIdKey = "LightsOutCube.PlayFab.CustomId";
        private readonly SemaphoreSlim _consentLock = new(1, 1);
        private readonly SemaphoreSlim _loginLock = new(1, 1);
        private readonly SemaphoreSlim _profileWriteLock = new(1, 1);

        // Set by the UI; shows the upload prompt and returns the player's decision and chosen name.
        public Func<string, Task<CloudConsentResult>> ConsentRequester { get; set; }

        public static bool IsValidDisplayName(string name) =>
            name != null && name.Trim().Length is >= 3 and <= MaxDisplayNameLength;

        public bool HasConsent => CloudSettings.Get(ConsentKey, string.Empty) == "granted";

        public bool ConsentDecided => !string.IsNullOrEmpty(CloudSettings.Get(ConsentKey, string.Empty));

        public void ResetConsent() => CloudSettings.Remove(ConsentKey);

        public const string TitleIdPlaceholder = "YOUR_TITLE_ID";
        public static string TitleId { get; set; } = "1B3A6F";

        private DateTime? _entityTokenExpiration;
        private PlayFabClientInstanceAPI _client;
        private PlayFabProgressionInstanceAPI _progression;
        private PlayFabDataInstanceAPI _data;

        private PlayFabClientInstanceAPI Client => _client ??= new PlayFabClientInstanceAPI(
            new PlayFabApiSettings { TitleId = TitleId });

        public bool IsConfigured => !string.IsNullOrWhiteSpace(TitleId) && TitleId != TitleIdPlaceholder;
        public bool IsLoggedIn { get; private set; }
        public string StatusMessage { get; private set; } = "Cloud leaderboard not configured";

        public string DisplayName => CloudSettings.Get(DisplayNameKey, string.Empty);

        // Records a choice made in the UI (e.g. the speed-run celebration) without showing the consent prompt.
        public async Task<bool> RecordConsentAsync(CloudConsentResult choice)
        {
            await _consentLock.WaitAsync();
            try
            {
                return ApplyConsentChoice(choice);
            }
            finally
            {
                _consentLock.Release();
            }
        }

        public async Task<bool> SetCloudSharingEnabledAsync(bool enabled)
        {
            await _consentLock.WaitAsync();
            try
            {
                if (!enabled)
                {
                    CloudSettings.Set(ConsentKey, "declined");
                    IsLoggedIn = false;
                    _entityTokenExpiration = null;
                    _client = null;
                    _progression = null;
                    _data = null;
                    StatusMessage = "Cloud uploads disabled";
                    Debug.WriteLine("[PlayFab] Player disabled cloud score sharing");
                    return false;
                }

                if (HasConsent)
                    return true;

                CloudSettings.Remove(ConsentKey);
                return await RequestConsentWhileLockedAsync();
            }
            finally
            {
                _consentLock.Release();
            }
        }

        private async Task<bool> EnsureConsentAsync(bool prompt)
        {
            if (HasConsent)
                return true;
            if (!prompt || ConsentRequester == null)
                return false;

            await _consentLock.WaitAsync();
            try
            {
                if (HasConsent)
                    return true;
                if (ConsentDecided)
                    return false;

                return await RequestConsentWhileLockedAsync();
            }
            finally
            {
                _consentLock.Release();
            }
        }

        private async Task<bool> RequestConsentWhileLockedAsync()
        {
            if (ConsentRequester == null)
                return false;

            var suggested = CloudSettings.Get(DisplayNameKey, string.Empty);
            Debug.WriteLine("[PlayFab] Asking the player for upload consent");
            var choice = await ConsentRequester(suggested);
            return ApplyConsentChoice(choice);
        }

        private bool ApplyConsentChoice(CloudConsentResult choice)
        {
            if (choice is { Accepted: true } && IsValidDisplayName(choice.DisplayName))
            {
                CloudSettings.Set(DisplayNameKey, choice.DisplayName.Trim());
                CloudSettings.Set(ConsentKey, "granted");
                StatusMessage = "Cloud score sharing enabled";
                Debug.WriteLine("[PlayFab] Player consented to cloud uploads");
                return true;
            }

            CloudSettings.Set(ConsentKey, "declined");
            StatusMessage = "Cloud uploads declined";
            Debug.WriteLine("[PlayFab] Player declined cloud uploads");
            return false;
        }

        private static bool TrySetError<T>(PlayFabResult<T> result, out string message)
            where T : PlayFab.Internal.PlayFabResultCommon
        {
            if (result.Error == null)
            {
                message = string.Empty;
                return false;
            }

            message = $"{result.Error.ErrorMessage} (PlayFab error: {result.Error.Error} ({(int)result.Error.Error}), HTTP: {result.Error.HttpCode}, request ID: {result.Error.RequestId})";
            return true;
        }

        public async Task EnsureLoggedInAsync(bool promptForConsent = true)
        {
            if (!IsConfigured)
            {
                StatusMessage = "Cloud leaderboard not configured";
                return;
            }

            if (!await EnsureConsentAsync(promptForConsent))
            {
                StatusMessage = ConsentDecided
                    ? "Cloud uploads are off. Click Refresh to change this"
                    : "Click Refresh to set up the cloud leaderboard";
                return;
            }

            await _loginLock.WaitAsync();
            try
            {
                if (IsLoggedIn && (!_entityTokenExpiration.HasValue ||
                    _entityTokenExpiration.Value > DateTime.UtcNow.AddMinutes(1)))
                    return;

                await LoginAsync();
            }
            finally
            {
                _loginLock.Release();
            }
        }

        private async Task LoginAsync()
        {
            try
            {
                PlayFabSettings.staticSettings.TitleId = TitleId;
                var customId = CloudSettings.GetSecret(CustomIdKey);
                if (string.IsNullOrWhiteSpace(customId))
                {
                    customId = Guid.NewGuid().ToString("N");
                    CloudSettings.SetSecret(CustomIdKey, customId);
                }

                Debug.WriteLine("[PlayFab] Logging in with custom ID");
                var result = await Client.LoginWithCustomIDAsync(
                    new LoginWithCustomIDRequest
                    {
                        CustomId = customId,
                        CreateAccount = true,
                        InfoRequestParameters = new GetPlayerCombinedInfoRequestParams
                        {
                            GetUserAccountInfo = true
                        }
                    });

                if (TrySetError(result, out var errorMessage))
                    throw new PlayFabException(errorMessage);

                var login = result.Result;
                if (login?.EntityToken?.Entity == null || string.IsNullOrWhiteSpace(login.EntityToken.EntityToken))
                    throw new PlayFabException("Login did not return a player entity token.");

                var context = login.AuthenticationContext ?? new PlayFabAuthenticationContext();
                context.ClientSessionTicket = login.SessionTicket;
                context.PlayFabId = login.PlayFabId;
                context.EntityToken = login.EntityToken.EntityToken;
                context.EntityId = login.EntityToken.Entity.Id;
                context.EntityType = login.EntityToken.Entity.Type;
                var settings = new PlayFabApiSettings { TitleId = TitleId };
                _client = new PlayFabClientInstanceAPI(settings, context);
                _progression = new PlayFabProgressionInstanceAPI(settings, context);
                _data = new PlayFabDataInstanceAPI(settings, context);
                _entityTokenExpiration = login.EntityToken.TokenExpiration?.ToUniversalTime();

                IsLoggedIn = true;
                StatusMessage = "Connected";
                Debug.WriteLine("[PlayFab] Login successful");

                var chosenName = CloudSettings.Get(DisplayNameKey, string.Empty);
                if (IsValidDisplayName(chosenName) &&
                    login.InfoResultPayload?.AccountInfo?.TitleInfo?.DisplayName != chosenName)
                {
                    var nameResult = await _client.UpdateUserTitleDisplayNameAsync(
                        new UpdateUserTitleDisplayNameRequest { DisplayName = chosenName });
                    Debug.WriteLine(nameResult.Error == null
                        ? $"[PlayFab] Display name set: {chosenName}"
                        : $"[PlayFab] Display name update failed: {nameResult.Error.ErrorMessage}");
                }
            }
            catch (Exception exception)
            {
                IsLoggedIn = false;
                StatusMessage = "Offline or PlayFab unavailable";
                Debug.WriteLine($"[PlayFab] Login failed: {exception}");
            }
        }

        public async Task SubmitPuzzleBestAsync(int puzzleId, TimeSpan duration, bool promptForConsent = true)
        {
            await SubmitStatisticAsync($"Puzzle_{puzzleId}_BestMs", duration, promptForConsent);
        }

        public async Task SubmitSpeedRunBestAsync(SpeedRunCloudData run)
        {
            if (!IsValidSpeedRun(run))
            {
                StatusMessage = "Could not upload incomplete speed run";
                Debug.WriteLine("[PlayFab] Speed-run upload skipped: incomplete or invalid run details");
                return;
            }

            await _profileWriteLock.WaitAsync();
            try
            {
                // Never prompt here: speed runs offer the choice on the celebration screen instead of interrupting play.
                await EnsureLoggedInAsync(false);
                if (!IsLoggedIn)
                {
                    Debug.WriteLine("[PlayFab] Speed-run upload skipped: login failed or unavailable");
                    return;
                }

                Debug.WriteLine($"[PlayFab] Checking speed-run best: levels={run.LevelsSolved}, time={run.TotalTimeMs} ms");
                var context = _data.authenticationContext;
                var entity = new Data.EntityKey { Id = context.EntityId, Type = context.EntityType };
                var existingObjects = await _data.GetObjectsAsync(new Data.GetObjectsRequest { Entity = entity, EscapeObject = true });
                if (TrySetError(existingObjects, out var objectError))
                    throw new PlayFabException(objectError);

                var best = await GetBestSpeedRunStatisticAsync();
                if (IsExistingSpeedRunBetterOrEqual(best, run))
                {
                    Debug.WriteLine("[PlayFab] Speed-run upload skipped: cloud score is already better or equal");
                    StatusMessage = "Your cloud best is already as good or better";
                    return;
                }

                var useSlotB = best?.Metadata?.StartsWith("A_", StringComparison.Ordinal) == true;
                run = run with { RunId = (useSlotB ? "B_" : "A_") + run.RunId };
                await SaveSpeedRunAsync(entity, existingObjects.Result.ProfileVersion, run, useSlotB);

                StatusMessage = "Speed run uploaded";
                Debug.WriteLine($"[PlayFab] Speed-run upload succeeded: levels={run.LevelsSolved}, time={run.TotalTimeMs} ms");
            }
            catch (Exception exception)
            {
                StatusMessage = "Could not upload speed run";
                Debug.WriteLine($"[PlayFab] Speed-run upload failed: {exception}");
            }
            finally
            {
                _profileWriteLock.Release();
            }
        }

        private static bool IsValidSpeedRun(SpeedRunCloudData run) =>
            run.LevelsSolved > 0 && run.TotalTimeMs > 0 && run.Levels != null &&
            run.Levels.Count == run.LevelsSolved &&
            !run.Levels.Any(level => level == null || level.PuzzleId <= 0 || level.TimeMs < 0);

        private async Task<EntityStatisticValue> GetBestSpeedRunStatisticAsync()
        {
            var current = await _progression.GetStatisticsAsync(new GetStatisticsRequest { StatisticNames = [SpeedRunStatistic] });
            if (TrySetError(current, out var errorMessage))
                throw new PlayFabException(errorMessage);

            if (current.Result.Statistics == null || !current.Result.Statistics.TryGetValue(SpeedRunStatistic, out var best))
                return null;

            if (best.Scores == null || best.Scores.Count != 2 ||
                !int.TryParse(best.Scores[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ||
                !long.TryParse(best.Scores[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                throw new PlayFabException("Invalid existing speed-run statistic.");

            return best;
        }

        private static bool IsExistingSpeedRunBetterOrEqual(EntityStatisticValue best, SpeedRunCloudData run)
        {
            if (best == null)
                return false;

            var bestLevels = int.Parse(best.Scores[0], NumberStyles.Integer, CultureInfo.InvariantCulture);
            var bestTime = long.Parse(best.Scores[1], NumberStyles.Integer, CultureInfo.InvariantCulture);
            return bestLevels > run.LevelsSolved || (bestLevels == run.LevelsSolved && bestTime <= run.TotalTimeMs);
        }

        private async Task SaveSpeedRunAsync(Data.EntityKey entity, int? profileVersion, SpeedRunCloudData run, bool useSlotB)
        {
            var objectResult = await _data.SetObjectsAsync(new Data.SetObjectsRequest
            {
                Entity = entity,
                ExpectedProfileVersion = profileVersion,
                Objects = [new Data.SetObject
                {
                    ObjectName = useSlotB ? SpeedRunObjectB : SpeedRunObjectA,
                    EscapedDataObject = SpeedRunCloudCodec.Encode(run)
                }]
            });
            if (TrySetError(objectResult, out var errorMessage))
                throw new PlayFabException(errorMessage);

            Debug.WriteLine($"[PlayFab] Uploading speed-run score: levels={run.LevelsSolved}, time={run.TotalTimeMs} ms");
            var result = await _progression.UpdateStatisticsAsync(new UpdateStatisticsRequest
            {
                Statistics = [new PlayFab.ProgressionModels.StatisticUpdate
                {
                    Name = SpeedRunStatistic,
                    Scores = [run.LevelsSolved.ToString(CultureInfo.InvariantCulture), run.TotalTimeMs.ToString(CultureInfo.InvariantCulture)],
                    Metadata = run.RunId
                }]
            });
            if (TrySetError(result, out errorMessage))
                throw new PlayFabException(errorMessage);
            if (!UpdatedSpeedRunMatches(result.Result.Statistics, run))
                throw new PlayFabException("Speed-run update was accepted but the returned score or run identifier does not match; the run may not have been selected as the best.");
        }

        private static bool UpdatedSpeedRunMatches(
            Dictionary<string, EntityStatisticValue> statistics, SpeedRunCloudData run)
        {
            return statistics != null && statistics.TryGetValue(SpeedRunStatistic, out var updated) &&
                updated.Metadata == run.RunId && updated.Scores != null && updated.Scores.Count == 2 &&
                updated.Scores[0] == run.LevelsSolved.ToString(CultureInfo.InvariantCulture) &&
                updated.Scores[1] == run.TotalTimeMs.ToString(CultureInfo.InvariantCulture);
        }

        private async Task SubmitStatisticAsync(string statisticName, TimeSpan duration, bool promptForConsent)
        {
            var milliseconds = duration.Ticks / TimeSpan.TicksPerMillisecond;
            if (milliseconds <= 0)
            {
                Debug.WriteLine($"[PlayFab] High score upload skipped: invalid duration for statistic={statisticName}");
                return;
            }

            Debug.WriteLine($"[PlayFab] Uploading high score: statistic={statisticName}, duration={milliseconds} ms");

            await _profileWriteLock.WaitAsync();
            try
            {
                await EnsureLoggedInAsync(promptForConsent);
                if (!IsLoggedIn)
                {
                    Debug.WriteLine("[PlayFab] High score upload skipped: login failed or unavailable");
                    return;
                }

                var result = await _progression.UpdateStatisticsAsync(
                    new UpdateStatisticsRequest
                    {
                        Statistics =
                        [
                            new PlayFab.ProgressionModels.StatisticUpdate
                            {
                                Name = statisticName,
                                Scores = [milliseconds.ToString(CultureInfo.InvariantCulture)]
                            }
                        ]
                    });

                if (TrySetError(result, out var errorMessage))
                    throw new PlayFabException(errorMessage);

                StatusMessage = "High score uploaded";
                Debug.WriteLine($"[PlayFab] High score uploaded successfully: statistic={statisticName}, duration={milliseconds} ms");
            }
            catch (Exception exception)
            {
                StatusMessage = "Could not update cloud leaderboard";
                Debug.WriteLine($"[PlayFab] Statistic update failed: {exception}");
            }
            finally
            {
                _profileWriteLock.Release();
            }
        }

        public Task<IReadOnlyList<PlayFabLeaderboardEntry>> GetSpeedRunLeaderboardAsync(int count = 50, bool promptForConsent = false) =>
            GetLeaderboardAsync(SpeedRunLeaderboard, count, promptForConsent);

        private async Task<IReadOnlyList<PlayFabLeaderboardEntry>> GetLeaderboardAsync(string leaderboardName, int count, bool promptForConsent)
        {
            await EnsureLoggedInAsync(promptForConsent);
            if (!IsLoggedIn)
            {
                Debug.WriteLine($"[PlayFab] Leaderboard load skipped: leaderboard={leaderboardName}, login failed or unavailable");
                return [];
            }

            try
            {
                Debug.WriteLine($"[PlayFab] Loading leaderboard: leaderboard={leaderboardName}");
                var result = await _progression.GetLeaderboardAsync(
                    new GetEntityLeaderboardRequest
                    {
                        LeaderboardName = leaderboardName,
                        StartingPosition = 1,
                        PageSize = (uint)Math.Clamp(count, 1, 100)
                    });

                if (TrySetError(result, out var errorMessage))
                    throw new PlayFabException(errorMessage);

                var entries = new List<PlayFabLeaderboardEntry>();
                foreach (var entry in result.Result.Rankings)
                {
                    if (entry.Scores == null || entry.Scores.Count != 2 ||
                        !int.TryParse(entry.Scores[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var levels) || levels <= 0 ||
                        !long.TryParse(entry.Scores[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds) ||
                        milliseconds <= 0 || milliseconds > TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond)
                        throw new PlayFabException($"Invalid score in leaderboard {leaderboardName} at rank {entry.Rank}.");

                    var entity = entry.Entity == null
                        ? null
                        : new Data.EntityKey { Id = entry.Entity.Id, Type = entry.Entity.Type };
                    var details = await GetLeaderboardEntryDetailsAsync(entity, entry.Metadata, entry.Rank, levels, milliseconds);
                    entries.Add(new PlayFabLeaderboardEntry(entry.Rank,
                        string.IsNullOrWhiteSpace(entry.DisplayName) ? "Anonymous" : entry.DisplayName,
                        levels, milliseconds, details));
                }

                StatusMessage = entries.Count == 0 ? "No cloud leaderboard scores yet" : "Connected";
                Debug.WriteLine($"[PlayFab] Leaderboard loaded successfully: leaderboard={leaderboardName}, entries={entries.Count}");
                return entries;
            }
            catch (Exception exception)
            {
                StatusMessage = "Could not load cloud leaderboard";
                Debug.WriteLine($"[PlayFab] Leaderboard load failed: {exception}");
                return [];
            }
        }

        private async Task<SpeedRunCloudData> GetLeaderboardEntryDetailsAsync(
            Data.EntityKey entity, string metadata, int rank, int levels, long milliseconds)
        {
            try
            {
                if (entity == null || string.IsNullOrWhiteSpace(metadata))
                    throw new PlayFabException("Missing player entity or run identifier.");

                var objects = await _data.GetObjectsAsync(new Data.GetObjectsRequest { Entity = entity, EscapeObject = true });
                if (TrySetError(objects, out var objectError))
                    throw new PlayFabException(objectError);

                var objectName = GetSpeedRunObjectName(metadata);
                if (objects.Result.Objects == null || !objects.Result.Objects.TryGetValue(objectName, out var stored))
                    throw new PlayFabException("Speed-run details not found.");

                SpeedRunCloudData details;
                if (objectName == SpeedRunObject)
                {
                    var storedRuns = JsonSerializer.Deserialize(stored.EscapedDataObject, SpeedRunCloudJsonContext.Default.SpeedRunCloudObject);
                    details = storedRuns?.Runs?.FirstOrDefault(run => run != null && run.RunId == metadata);
                }
                else
                {
                    details = SpeedRunCloudCodec.Decode(stored.EscapedDataObject);
                }

                if (!IsMatchingSpeedRunDetails(details, metadata, levels, milliseconds))
                    throw new PlayFabException("Speed-run details do not match the leaderboard score.");

                return details;
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"[PlayFab] Speed-run details unavailable at rank {rank}: {exception}");
                return null;
            }
        }

        private static string GetSpeedRunObjectName(string metadata)
        {
            if (metadata.StartsWith("A_", StringComparison.Ordinal))
                return SpeedRunObjectA;
            if (metadata.StartsWith("B_", StringComparison.Ordinal))
                return SpeedRunObjectB;
            return SpeedRunObject;
        }

        private static bool IsMatchingSpeedRunDetails(
            SpeedRunCloudData details, string metadata, int levels, long milliseconds)
        {
            return details != null && details.RunId == metadata && details.LevelsSolved == levels &&
                details.TotalTimeMs == milliseconds && details.Levels != null && details.Levels.Count == levels &&
                details.Levels.All(level => level != null && level.PuzzleId > 0 && level.TimeMs >= 0 &&
                    level.TimeMs <= TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond);
        }

        private sealed class PlayFabException(string message) : Exception(message);
    }
}
