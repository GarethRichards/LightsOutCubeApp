using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LightsOutCube.Model;
using PlayFab;
using PlayFab.ClientModels;
using PlayFab.ProgressionModels;
using Data = PlayFab.DataModels;

namespace LightsOutCube.Services
{
    public sealed record CloudConsentResult(bool Accepted, string DisplayName);

    public sealed record PlayFabLeaderboardEntry(int Position, string DisplayName, int LevelsSolved, long DurationMilliseconds, string EntityId, string EntityType, string Metadata);

    /// <summary>
    /// Uploads puzzle bests and speed runs to the PlayFab title shared with the MAUI app.
    /// The title id, statistic names and stored object formats must stay in sync with that app.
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
        private readonly object _sessionSync = new();
        private readonly SemaphoreSlim _retryLock = new(1, 1);

        private PlayFabLeaderboardService()
        {
            NetworkChange.NetworkAvailabilityChanged += async (_, e) =>
            {
                try
                {
                    if (!e.IsAvailable || !HasConsent) return;
                    await EnsureLoggedInAsync(false);
                    if (IsLoggedIn && HasConsent) await RetryLocalBestsAsync();
                }
                catch (Exception ex) { Debug.WriteLine($"[PlayFab] Reconnect failed: {ex}"); }
            };
        }

        // Set by the UI; shows the upload prompt and returns the player's decision and chosen name.
        public Func<string, Task<CloudConsentResult>> ConsentRequester { get; set; }
        public Action<Exception> ConsentDeclineSaveFailed { get; set; }

        public static bool IsValidDisplayName(string name) =>
            name != null && name.Trim().Length is >= 3 and <= MaxDisplayNameLength;

        private int _revoked;
        private int _consentGeneration;
        public bool HasConsent => Volatile.Read(ref _revoked) == 0 && CloudSettings.Get(ConsentKey, string.Empty) == "granted";

        public bool ConsentDecided => !string.IsNullOrEmpty(CloudSettings.Get(ConsentKey, string.Empty));

        public void ResetConsent()
        {
            CloudSettings.Remove(ConsentKey);
            Volatile.Write(ref _revoked, 0);
        }

        public const string TitleIdPlaceholder = "YOUR_TITLE_ID";
        public static string TitleId { get; set; } = "1B3A6F";

        private DateTime? _entityTokenExpiration;
        private PlayFabProgressionInstanceAPI _progression;
        private PlayFabDataInstanceAPI _data;


        public bool IsConfigured => !string.IsNullOrWhiteSpace(TitleId) && TitleId != TitleIdPlaceholder;
        public bool OptOutSaveFailed { get; private set; }
        public bool IsLoggedIn { get; private set; }
        public string StatusMessage { get; private set; } = "Cloud leaderboard not configured";

        public string DisplayName => CloudSettings.Get(DisplayNameKey, string.Empty);
        public bool RequiresDisplayNameCorrection => StatusMessage.StartsWith("Display name rejected:", StringComparison.Ordinal);

        // Records a choice made in the UI (e.g. the speed-run celebration) without showing the consent prompt.
        public async Task<bool> RecordConsentAsync(CloudConsentResult choice)
        {
            if (!choice.Accepted) return await SetCloudSharingEnabledAsync(false);
            var generation = Volatile.Read(ref _consentGeneration);
            await _consentLock.WaitAsync();
            try
            {
                if (generation != Volatile.Read(ref _consentGeneration)) return false;
                if (choice.Accepted) Volatile.Write(ref _revoked, 0);
                return ApplyConsentChoice(choice);
            }
            finally
            {
                _consentLock.Release();
            }
        }

        public async Task<bool> SetCloudSharingEnabledAsync(bool enabled)
        {
            if (!enabled) RevokeInMemory();
            await _consentLock.WaitAsync();
            try
            {
                if (!enabled)
                {
                    try
                    {
                        CloudSettings.Set(ConsentKey, "declined");
                        OptOutSaveFailed = false;
                    }
                    catch
                    {
                        OptOutSaveFailed = true;
                        throw;
                    }
                    Debug.WriteLine("[PlayFab] Player disabled cloud score sharing");
                    return false;
                }

                OptOutSaveFailed = false;
                Volatile.Write(ref _revoked, 0);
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

        private void RevokeInMemory()
        {
            lock (_sessionSync)
            {
                Volatile.Write(ref _revoked, 1);
                Interlocked.Increment(ref _consentGeneration);
                IsLoggedIn = false;
                _entityTokenExpiration = null;
                _progression = null;
                _data = null;
                StatusMessage = "Cloud uploads disabled";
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
            if (ConsentRequester == null || Volatile.Read(ref _revoked) != 0)
                return false;

            var suggested = CloudSettings.Get(DisplayNameKey, string.Empty);
            Debug.WriteLine("[PlayFab] Asking the player for upload consent");
            var generation = Volatile.Read(ref _consentGeneration);
            var choice = await ConsentRequester(suggested);
            if (generation != Volatile.Read(ref _consentGeneration)) return false;
            return ApplyConsentChoice(choice);
        }

        private bool ApplyConsentChoice(CloudConsentResult choice)
        {
            if (choice is { Accepted: true } && IsValidDisplayName(choice.DisplayName))
            {
                if (!string.Equals(DisplayName, choice.DisplayName.Trim(), StringComparison.Ordinal)) IsLoggedIn = false;
                CloudSettings.Set(DisplayNameKey, choice.DisplayName.Trim());
                CloudSettings.Set(ConsentKey, "granted");
                StatusMessage = "Cloud score sharing enabled";
                Debug.WriteLine("[PlayFab] Player consented to cloud uploads");
                return true;
            }

            RevokeInMemory();
            try
            {
                CloudSettings.Set(ConsentKey, "declined");
                OptOutSaveFailed = false;
            }
            catch (Exception ex)
            {
                OptOutSaveFailed = true;
                ConsentDeclineSaveFailed?.Invoke(ex);
                throw;
            }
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

            var generation = Volatile.Read(ref _consentGeneration);
            var loggedInNow = false;
            await _loginLock.WaitAsync();
            try
            {
                if (!ConsentIsCurrent(generation)) return;
                if (IsLoggedIn && (!_entityTokenExpiration.HasValue ||
                    _entityTokenExpiration.Value > DateTime.UtcNow.AddMinutes(1)))
                    return;

                await LoginAsync(generation);
                loggedInNow = IsLoggedIn && ConsentIsCurrent(generation);
            }
            finally
            {
                _loginLock.Release();
            }
            if (loggedInNow) _ = RetryLocalBestsAsync();
        }

        private bool ConsentIsCurrent(int generation) => generation == Volatile.Read(ref _consentGeneration) && HasConsent;

        private void RequireConsent(int generation)
        {
            if (!ConsentIsCurrent(generation)) throw new OperationCanceledException("Cloud sharing was disabled.");
        }

        private Task<T> StartIfConsent<T>(int generation, Func<Task<T>> start)
        {
            lock (_sessionSync)
            {
                RequireConsent(generation);
                return start();
            }
        }

        private async Task RetryLocalBestsAsync()
        {
            if (!await _retryLock.WaitAsync(0)) return;
            try
            {
                foreach (var record in ScoreStore.LoadAll())
                {
                    if (!HasConsent || !IsLoggedIn) break;
                    await SubmitPuzzleBestAsync(record.PuzzleId, record.Duration, false);
                }
            }
            catch (Exception ex) { Debug.WriteLine($"[PlayFab] Local best retry failed: {ex}"); }
            finally { _retryLock.Release(); }
        }

        private async Task LoginAsync(int generation)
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
                var loginClient = new PlayFabClientInstanceAPI(new PlayFabApiSettings { TitleId = TitleId });
                var result = await StartIfConsent(generation, () => loginClient.LoginWithCustomIDAsync(
                    new LoginWithCustomIDRequest
                    {
                        CustomId = customId,
                        CreateAccount = true,
                        InfoRequestParameters = new GetPlayerCombinedInfoRequestParams
                        {
                            GetUserAccountInfo = true
                        }
                    }));

                if (TrySetError(result, out var errorMessage))
                    throw new PlayFabException(errorMessage);

                RequireConsent(generation);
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
                var client = new PlayFabClientInstanceAPI(settings, context);
                var progression = new PlayFabProgressionInstanceAPI(settings, context);
                var data = new PlayFabDataInstanceAPI(settings, context);

                var chosenName = CloudSettings.Get(DisplayNameKey, string.Empty);
                if (IsValidDisplayName(chosenName) &&
                    login.InfoResultPayload?.AccountInfo?.TitleInfo?.DisplayName != chosenName)
                {
                    RequireConsent(generation);
                    var nameResult = await StartIfConsent(generation, () => client.UpdateUserTitleDisplayNameAsync(
                        new UpdateUserTitleDisplayNameRequest { DisplayName = chosenName }));
                    RequireConsent(generation);
                    if (TrySetError(nameResult, out var nameError))
                        throw new PlayFabException($"Display name rejected: {nameError}");
                }
                lock (_sessionSync)
                {
                    RequireConsent(generation);
                    _progression = progression;
                    _data = data;
                    _entityTokenExpiration = login.EntityToken.TokenExpiration?.ToUniversalTime();
                    IsLoggedIn = true;
                    StatusMessage = "Connected";
                }
                Debug.WriteLine("[PlayFab] Login successful");
            }
            catch (Exception exception)
            {
                IsLoggedIn = false;
                if (ConsentIsCurrent(generation))
                    StatusMessage = exception is PlayFabException && exception.Message.StartsWith("Display name rejected:", StringComparison.Ordinal)
                        ? exception.Message : "Offline or PlayFab unavailable";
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
                var generation = Volatile.Read(ref _consentGeneration);
                RequireConsent(generation);
                var data = _data;
                var progression = _progression;
                var context = data.authenticationContext;
                var entity = new Data.EntityKey { Id = context.EntityId, Type = context.EntityType };
                var existingObjects = await StartIfConsent(generation, () => data.GetObjectsAsync(new Data.GetObjectsRequest { Entity = entity, EscapeObject = true }));
                if (TrySetError(existingObjects, out var objectError))
                    throw new PlayFabException(objectError);

                RequireConsent(generation);
                var best = await GetBestSpeedRunStatisticAsync(progression, generation);
                RequireConsent(generation);
                if (IsExistingSpeedRunBetterOrEqual(best, run))
                {
                    Debug.WriteLine("[PlayFab] Speed-run upload skipped: cloud score is already better or equal");
                    StatusMessage = "Your cloud best is already as good or better";
                    return;
                }

                run = run with { RunId = "R_" + Guid.NewGuid().ToString("N") };
                await SaveSpeedRunAsync(data, progression, entity, existingObjects.Result.ProfileVersion, run, generation);
                RequireConsent(generation);

                StatusMessage = "Speed run uploaded";
                Debug.WriteLine($"[PlayFab] Speed-run upload succeeded: levels={run.LevelsSolved}, time={run.TotalTimeMs} ms");
            }
            catch (Exception exception)
            {
                if (HasConsent) StatusMessage = "Could not upload speed run";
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

        private async Task<EntityStatisticValue> GetBestSpeedRunStatisticAsync(PlayFabProgressionInstanceAPI progression, int generation)
        {
            var current = await StartIfConsent(generation, () => progression.GetStatisticsAsync(new GetStatisticsRequest { StatisticNames = [SpeedRunStatistic] }));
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

        private async Task SaveSpeedRunAsync(PlayFabDataInstanceAPI data, PlayFabProgressionInstanceAPI progression, Data.EntityKey entity, int? profileVersion, SpeedRunCloudData run, int generation)
        {
            var objectResult = await StartIfConsent(generation, () => data.SetObjectsAsync(new Data.SetObjectsRequest
            {
                Entity = entity,
                ExpectedProfileVersion = profileVersion,
                Objects = [new Data.SetObject
                {
                    ObjectName = run.RunId,
                    EscapedDataObject = SpeedRunCloudCodec.Encode(run)
                }]
            }));
            if (TrySetError(objectResult, out var errorMessage))
                throw new PlayFabException(errorMessage);

            RequireConsent(generation);
            Debug.WriteLine($"[PlayFab] Uploading speed-run score: levels={run.LevelsSolved}, time={run.TotalTimeMs} ms");
            var result = await StartIfConsent(generation, () => progression.UpdateStatisticsAsync(new UpdateStatisticsRequest
            {
                Statistics = [new PlayFab.ProgressionModels.StatisticUpdate
                {
                    Name = SpeedRunStatistic,
                    Scores = [run.LevelsSolved.ToString(CultureInfo.InvariantCulture), run.TotalTimeMs.ToString(CultureInfo.InvariantCulture)],
                    Metadata = run.RunId
                }]
            }));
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

                var generation = Volatile.Read(ref _consentGeneration);
                RequireConsent(generation);
                var progression = _progression;
                var result = await StartIfConsent(generation, () => progression.UpdateStatisticsAsync(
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
                    }));

                if (TrySetError(result, out var errorMessage))
                    throw new PlayFabException(errorMessage);

                RequireConsent(generation);
                StatusMessage = "High score uploaded";
                Debug.WriteLine($"[PlayFab] High score uploaded successfully: statistic={statisticName}, duration={milliseconds} ms");
            }
            catch (Exception exception)
            {
                if (HasConsent) StatusMessage = "Could not update cloud leaderboard";
                Debug.WriteLine($"[PlayFab] Statistic update failed: {exception}");
            }
            finally
            {
                _profileWriteLock.Release();
            }
        }

        public async Task<IReadOnlyList<PlayFabLeaderboardEntry>> GetSpeedRunLeaderboardAsync(int count = 50, bool promptForConsent = false)
        {
            var entries = await GetLeaderboardAsync(SpeedRunLeaderboard, count, promptForConsent);
            if (IsLoggedIn && HasConsent) _ = RetryLocalBestsAsync();
            return entries;
        }

        private async Task<IReadOnlyList<PlayFabLeaderboardEntry>> GetLeaderboardAsync(string leaderboardName, int count, bool promptForConsent)
        {
            await EnsureLoggedInAsync(promptForConsent);
            if (!IsLoggedIn)
            {
                Debug.WriteLine($"[PlayFab] Leaderboard load skipped: leaderboard={leaderboardName}, login failed or unavailable");
                return [];
            }

            var generation = Volatile.Read(ref _consentGeneration);
            try
            {
                Debug.WriteLine($"[PlayFab] Loading leaderboard: leaderboard={leaderboardName}");
                var progression = _progression;
                var result = await StartIfConsent(generation, () => progression.GetLeaderboardAsync(
                    new GetEntityLeaderboardRequest
                    {
                        LeaderboardName = leaderboardName,
                        StartingPosition = 1,
                        PageSize = (uint)Math.Clamp(count, 1, 100)
                    }));
                RequireConsent(generation);

                if (TrySetError(result, out var errorMessage))
                    throw new PlayFabException(errorMessage);

                var entries = new List<PlayFabLeaderboardEntry>();
                foreach (var entry in result.Result?.Rankings ?? [])
                {
                    if (entry == null)
                    {
                        Debug.WriteLine($"[PlayFab] Null row in leaderboard {leaderboardName}; skipping row.");
                        continue;
                    }
                    if (entry.Scores == null || entry.Scores.Count != 2 ||
                        !int.TryParse(entry.Scores[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var levels) || levels <= 0 ||
                        !long.TryParse(entry.Scores[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds) ||
                        milliseconds <= 0 || milliseconds > TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond)
                    {
                        Debug.WriteLine($"[PlayFab] Invalid score in leaderboard {leaderboardName} at rank {entry.Rank}; skipping row.");
                        continue;
                    }

                    entries.Add(new PlayFabLeaderboardEntry(entry.Rank,
                        string.IsNullOrWhiteSpace(entry.DisplayName) ? "Anonymous" : entry.DisplayName,
                        levels, milliseconds, entry.Entity?.Id, entry.Entity?.Type, entry.Metadata));
                }

                StatusMessage = entries.Count == 0 ? "No cloud leaderboard scores yet" : "Connected";
                Debug.WriteLine($"[PlayFab] Leaderboard loaded successfully: leaderboard={leaderboardName}, entries={entries.Count}");
                return entries;
            }
            catch (Exception exception)
            {
                if (HasConsent) StatusMessage = "Could not load cloud leaderboard";
                Debug.WriteLine($"[PlayFab] Leaderboard load failed: {exception}");
                return [];
            }
        }

        public async Task<SpeedRunCloudData> GetLeaderboardEntryDetailsAsync(PlayFabLeaderboardEntry entry)
        {
            var generation = Volatile.Read(ref _consentGeneration);
            var entity = string.IsNullOrWhiteSpace(entry.EntityId) ? null : new Data.EntityKey { Id = entry.EntityId, Type = entry.EntityType };
            var metadata = entry.Metadata;
            var rank = entry.Position;
            var levels = entry.LevelsSolved;
            var milliseconds = entry.DurationMilliseconds;
            try
            {
                RequireConsent(generation);
                if (!IsLoggedIn) return null;
                if (entity == null || string.IsNullOrWhiteSpace(metadata))
                    throw new PlayFabException("Missing player entity or run identifier.");

                var data = _data;
                var objects = await StartIfConsent(generation, () => data.GetObjectsAsync(new Data.GetObjectsRequest { Entity = entity, EscapeObject = true }));
                if (TrySetError(objects, out var objectError))
                    throw new PlayFabException(objectError);

                RequireConsent(generation);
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
            if (metadata.StartsWith("R_", StringComparison.Ordinal))
                return metadata;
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
