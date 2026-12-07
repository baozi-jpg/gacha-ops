using System.Text.Json;
using GachaOps.Core.Models;

namespace GachaOps.Core.Services;

internal static class HistoryJsonLine
{
    // Records with no excerpt use this shape in the JSONL writer.
    // Anything else uses the regular serializer, including legacy field order and casing.
    public static RunRecord? TryRead(ReadOnlySpan<byte> line)
    {
        var reader = new Utf8JsonReader(line);
        if (!ReadToken(ref reader, JsonTokenType.StartObject)
            || !ReadProperty(ref reader, "Id"u8, JsonTokenType.String) || !reader.TryGetGuid(out var id)
            || !ReadProperty(ref reader, "ToolId"u8, JsonTokenType.String))
        {
            return null;
        }

        var tool = reader.ValueTextEquals("Maa"u8) ? ToolId.Maa
            : reader.ValueTextEquals("BetterGi"u8) ? ToolId.BetterGi
            : reader.ValueTextEquals("MaaEnd"u8) ? ToolId.MaaEnd
            : (ToolId?)null;
        if (tool is null || !ReadProperty(ref reader, "ToolName"u8, JsonTokenType.String)) return null;
        var toolName = reader;

        if (!ReadProperty(ref reader, "StartedAt"u8, JsonTokenType.String) || !reader.TryGetDateTimeOffset(out var startedAt)
            || !ReadProperty(ref reader, "EndedAt"u8, JsonTokenType.String) || !reader.TryGetDateTimeOffset(out var endedAt)
            || !ReadProperty(ref reader, "State"u8, JsonTokenType.String) || !TryReadState(ref reader, out var state)
            || !ReadProperty(ref reader, "Message"u8, JsonTokenType.String))
        {
            return null;
        }
        var message = reader;

        if (!ReadOptionalInt(ref reader, "ExitCode"u8, out var exitCode)
            || !ReadProperty(ref reader, "LogExcerpt"u8, JsonTokenType.StartArray)
            || !ReadToken(ref reader, JsonTokenType.EndArray)
            || !ReadOptionalGuid(ref reader, "WorkflowRunId"u8, out var workflowRunId)
            || !ReadOptionalGuid(ref reader, "ParentWorkflowRunId"u8, out var parentWorkflowRunId)
            || !ReadOptionalGuid(ref reader, "TaskExecutionId"u8, out var taskExecutionId)
            || !ReadOptionalInt(ref reader, "Channel"u8, out var channel)
            || !ReadProperty(ref reader, "Duration"u8, JsonTokenType.String)
            || !ReadToken(ref reader, JsonTokenType.EndObject) || reader.Read())
        {
            return null;
        }

        try
        {
            return new RunRecord(id)
            {
                ToolId = tool.Value,
                ToolName = toolName.GetString()!,
                StartedAt = startedAt,
                EndedAt = endedAt,
                State = state,
                Message = message.GetString()!,
                ExitCode = exitCode,
                WorkflowRunId = workflowRunId,
                ParentWorkflowRunId = parentWorkflowRunId,
                TaskExecutionId = taskExecutionId,
                Channel = channel
            };
        }
        catch (InvalidOperationException)
        {
            // Defer malformed string handling to JsonSerializer.
            return null;
        }
    }

    private static bool TryReadState(ref Utf8JsonReader reader, out RunState state)
    {
        state = RunState.Succeeded;
        if (reader.ValueTextEquals("Succeeded"u8)) return true;
        try
        {
            var name = reader.GetString();
            return Enum.TryParse(name, out state) && Enum.GetName(state) == name;
        }
        catch (InvalidOperationException) { return false; }
    }

    private static bool ReadOptionalInt(ref Utf8JsonReader reader, scoped ReadOnlySpan<byte> name, out int? value)
    {
        value = null;
        if (!ReadPropertyValue(ref reader, name)) return false;
        if (reader.TokenType == JsonTokenType.Null) return true;
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var number)) return false;
        value = number;
        return true;
    }

    private static bool ReadOptionalGuid(ref Utf8JsonReader reader, scoped ReadOnlySpan<byte> name, out Guid? value)
    {
        value = null;
        if (!ReadPropertyValue(ref reader, name)) return false;
        if (reader.TokenType == JsonTokenType.Null) return true;
        if (reader.TokenType != JsonTokenType.String || !reader.TryGetGuid(out var guid)) return false;
        value = guid;
        return true;
    }

    private static bool ReadProperty(ref Utf8JsonReader reader, scoped ReadOnlySpan<byte> name, JsonTokenType type) =>
        ReadPropertyValue(ref reader, name) && reader.TokenType == type;

    private static bool ReadPropertyValue(ref Utf8JsonReader reader, scoped ReadOnlySpan<byte> name) =>
        ReadToken(ref reader, JsonTokenType.PropertyName) && reader.ValueTextEquals(name) && reader.Read();

    private static bool ReadToken(ref Utf8JsonReader reader, JsonTokenType type) =>
        reader.Read() && reader.TokenType == type;
}
