using System.Text.Json;
using System.Text.Json.Serialization;
using GachaOps.Core.Models;

namespace GachaOps.Core.Services;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = false, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RunRecord))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(ToolUpdatePersistentState))]
[JsonSerializable(typeof(ScheduledRequest))]
[JsonSerializable(typeof(CrashLogStore.CrashLogRecord))]
internal sealed partial class GachaOpsJsonContext : JsonSerializerContext
{
    internal static GachaOpsJsonContext Indented { get; } = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    });

    // The pipe and crash journal used the case-sensitive serializer defaults.
    internal static GachaOpsJsonContext CaseSensitive { get; } = new(new JsonSerializerOptions());
}
