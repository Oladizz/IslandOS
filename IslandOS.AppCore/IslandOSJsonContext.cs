using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace IslandOS.UI
{
    /// <summary>
    /// Source-generated System.Text.Json metadata for persisted IslandOS UI models.
    /// Eliminates reflection-based serialization so PublishTrimmed builds have zero
    /// reflection fallback and zero unresolved JSON trim warnings.
    /// </summary>
    [JsonSerializable(typeof(PersistedSettings))]
    [JsonSerializable(typeof(PersistedHotkeySettings))]
    [JsonSerializable(typeof(HotkeyBinding))]
    [JsonSerializable(typeof(List<MediaHistoryItem>))]
    [JsonSerializable(typeof(MediaHistoryItem))]
    [JsonSerializable(typeof(List<PersistedTaskItem>))]
    [JsonSerializable(typeof(PersistedTaskItem))]
    [JsonSerializable(typeof(List<PersistedClipboardItem>))]
    [JsonSerializable(typeof(PersistedClipboardItem))]
    [JsonSerializable(typeof(List<PersistedCalendarEvent>))]
    [JsonSerializable(typeof(PersistedCalendarEvent))]
    [JsonSerializable(typeof(List<string>))]
    [JsonSerializable(typeof(PersistedWifiSessionState))]
    [JsonSerializable(typeof(WifiSessionRecord))]
    [JsonSerializable(typeof(WifiSessionAppUsage))]
    [JsonSerializable(typeof(DataGuardSettings))]
    [JsonSerializable(typeof(DataGuardSavedApp))]
    [JsonSerializable(typeof(Dictionary<string, bool>))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    public partial class IslandOSJsonContext : JsonSerializerContext
    {
        public static JsonTypeInfo<T> GetRequiredTypeInfo<T>(JsonSerializerContext context = null)
        {
            JsonSerializerContext effectiveContext = context ?? Default;
            if (effectiveContext.GetTypeInfo(typeof(T)) is JsonTypeInfo<T> typeInfo)
            {
                return typeInfo;
            }

            throw new NotSupportedException(
                $"Type '{typeof(T).FullName}' is not registered in '{effectiveContext.GetType().FullName}'. " +
                "Register it with [JsonSerializable] instead of relying on reflection-based JSON serialization.");
        }
    }
}
