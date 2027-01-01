using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(DataGuardCommand))]
    [JsonSerializable(typeof(DataGuardResponse))]
    internal partial class DataGuardPipeJsonContext : JsonSerializerContext
    {
    }

    /// <summary>
    /// Length-prefixed JSON IPC framing and strict request validation for Data Guard.
    /// </summary>
    public static class DataGuardPipeProtocol
    {
        public const int MaxMessageBytes = 65536;
        public const int MaxAllowedExecutables = 256;
        public const int MaxBlockedEventsPerResponse = 32;
        public const int MaxBlockedEvents = DataGuardBlockedEventBuffer.DefaultCapacity;
        public const string HelperFlag = "--data-guard-helper";
        public const string EventPipeSuffix = ".events";

        public static string GeneratePipeName()
        {
            byte[] entropy = RandomNumberGenerator.GetBytes(16);
            return "IslandOS.DataGuard." + Convert.ToHexString(entropy);
        }

        public static string GetEventPipeName(string commandPipeName)
        {
            if (string.IsNullOrWhiteSpace(commandPipeName))
            {
                throw new ArgumentException("Command pipe name must not be null or empty.", nameof(commandPipeName));
            }

            return commandPipeName + EventPipeSuffix;
        }

        public static Task WriteMessageAsync<T>(Stream stream, T message, CancellationToken ct = default)
        {
            return WriteMessageAsync(stream, message, GetRequiredPipeTypeInfo<T>(), ct);
        }

        public static async Task WriteMessageAsync<T>(
            Stream stream,
            T message,
            JsonTypeInfo<T> jsonTypeInfo,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(jsonTypeInfo);
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, jsonTypeInfo);
            if (payload.Length <= 0 || payload.Length > MaxMessageBytes)
            {
                throw new InvalidDataException(
                    $"Message payload size {payload.Length} bytes exceeds allowed bounds (1..{MaxMessageBytes}).");
            }

            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);

            await stream.WriteAsync(header.AsMemory(0, header.Length), ct).ConfigureAwait(false);
            await stream.WriteAsync(payload.AsMemory(0, payload.Length), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public static Task<T> ReadMessageAsync<T>(Stream stream, CancellationToken ct = default)
        {
            return ReadMessageAsync(stream, GetRequiredPipeTypeInfo<T>(), ct);
        }

        public static async Task<T> ReadMessageAsync<T>(
            Stream stream,
            JsonTypeInfo<T> jsonTypeInfo,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(jsonTypeInfo);

            byte[] header = new byte[4];
            await ReadExactAsync(stream, header, ct).ConfigureAwait(false);

            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length <= 0 || length > MaxMessageBytes)
            {
                throw new InvalidDataException(
                    $"Message length {length} bytes is outside allowed bounds (1..{MaxMessageBytes}).");
            }

            byte[] payload = new byte[length];
            await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);

            T result;
            try
            {
                result = JsonSerializer.Deserialize(payload, jsonTypeInfo);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Message payload contained invalid JSON.", ex);
            }

            if (result == null)
            {
                throw new InvalidDataException("Message payload deserialized to null.");
            }

            return result;
        }

        private static JsonTypeInfo<T> GetRequiredPipeTypeInfo<T>()
        {
            if (DataGuardPipeJsonContext.Default.GetTypeInfo(typeof(T)) is JsonTypeInfo<T> typeInfo)
            {
                return typeInfo;
            }

            throw new NotSupportedException(
                $"Type '{typeof(T).FullName}' is not registered in {nameof(DataGuardPipeJsonContext)}.");
        }

        public static DataGuardValidationResult ValidateRequest(DataGuardCommand request)
        {
            if (request == null)
            {
                return DataGuardValidationResult.Invalid("Request must not be null.");
            }

            if (string.Equals(request.Command, "status", StringComparison.Ordinal) ||
                string.Equals(request.Command, "stop", StringComparison.Ordinal) ||
                string.Equals(request.Command, "events", StringComparison.Ordinal) ||
                string.Equals(request.Command, "blocked", StringComparison.Ordinal))
            {
                return DataGuardValidationResult.Valid();
            }

            if (!string.Equals(request.Command, "sync", StringComparison.Ordinal))
            {
                return DataGuardValidationResult.Invalid("Command must be \"sync\", \"status\", \"events\", \"blocked\", or \"stop\".");
            }

            if (request.AllowedExecutablePaths == null)
            {
                return DataGuardValidationResult.Invalid("AllowedExecutablePaths must not be null for sync commands.");
            }

            if (request.AllowedExecutablePaths.Count > MaxAllowedExecutables)
            {
                return DataGuardValidationResult.Invalid(
                    $"AllowedExecutablePaths exceeds maximum of {MaxAllowedExecutables} entries.");
            }

            for (int i = 0; i < request.AllowedExecutablePaths.Count; i++)
            {
                string path = request.AllowedExecutablePaths[i];
                if (!DataGuardAppResolver.IsValidWindowsExecutablePath(path, out string pathError))
                {
                    return DataGuardValidationResult.Invalid($"Invalid executable path at index {i}: {pathError}");
                }
            }

            return DataGuardValidationResult.Valid();
        }

        public static void TrimBlockedEventsToFitMessageLimit(DataGuardResponse response)
        {
            if (response?.BlockedEvents == null || response.BlockedEvents.Count == 0)
            {
                return;
            }

            if (response.BlockedEvents.Count > MaxBlockedEvents)
            {
                response.BlockedEvents.RemoveRange(MaxBlockedEvents, response.BlockedEvents.Count - MaxBlockedEvents);
            }

            while (response.BlockedEvents.Count > 0)
            {
                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(
                    response,
                    DataGuardPipeJsonContext.Default.DataGuardResponse);
                if (payload.Length <= MaxMessageBytes)
                {
                    return;
                }

                response.BlockedEvents.RemoveAt(response.BlockedEvents.Count - 1);
            }
        }

        private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int bytesRead = await stream
                    .ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct)
                    .ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream while reading Data Guard pipe message.");
                }

                offset += bytesRead;
            }
        }
    }
}
