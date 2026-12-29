using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace LightsOutCube.Services
{
    /// <summary>
    /// Small per-user key/value store for cloud settings (consent, display name, PlayFab custom id).
    /// The custom id is protected with DPAPI so it is only readable by the current Windows user.
    /// </summary>
    internal static class CloudSettings
    {
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LightsOutCube", "cloud.json");
        private static readonly Lock Sync = new();

        public static string Get(string key, string defaultValue)
        {
            lock (Sync)
            {
                return Load().TryGetValue(key, out var value) ? value : defaultValue;
            }
        }

        public static void Set(string key, string value)
        {
            lock (Sync)
            {
                var values = Load(strict: true);
                values[key] = value;
                Save(values);
            }
        }

        public static void Remove(string key)
        {
            lock (Sync)
            {
                var values = Load(strict: true);
                if (values.Remove(key))
                    Save(values);
            }
        }

        public static string GetSecret(string key)
        {
            var stored = Get(key, string.Empty);
            if (string.IsNullOrEmpty(stored))
                return null;

            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return null;
            }
        }

        public static void SetSecret(string key, string value)
        {
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
            Set(key, Convert.ToBase64String(bytes));
        }

        private static Dictionary<string, string> Load(bool strict = false)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath));
                    if (values != null)
                        return values;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                if (strict) throw;
                // Unreadable settings are treated as empty for reads.
            }

            return [];
        }

        private static void Save(Dictionary<string, string> values)
        {
            var directory = Path.GetDirectoryName(FilePath);
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, $"cloud.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, values);
                    stream.Flush(true);
                }
                File.Move(temp, FilePath, true);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
        }
    }
}
