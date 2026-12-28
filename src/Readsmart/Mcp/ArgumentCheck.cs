using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Readsmart.Mcp;

/// <summary>
/// Refuses arguments a tool doesn't have. Dropping one silently is worse than an error: with
/// "older_than" ignored, a filter would select, and then change, far more than was asked.
/// </summary>
public static class ArgumentCheck
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Wrap(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, ct) =>
        {
            if (context.MatchedPrimitive is McpServerTool { ProtocolTool: var tool } && context.Params?.Arguments is { } arguments)
            {
                foreach (var (name, value) in arguments)
                {
                    if (Unknown(tool.InputSchema, name, value) is { } problem) return Error($"{problem} Nothing was done.");
                }
            }

            try
            {
                return await next(context, ct);
            }
            catch (Exception e) when (e is JsonException or ArgumentException)
            {
                return Error("An argument has the wrong type or a required one is missing. Check the call against the tool's schema. Nothing was done.");
            }
        };

    private static string? Unknown(JsonElement schema, string name, JsonElement value)
    {
        if (!schema.TryGetProperty("properties", out var properties)) return null;
        if (!properties.TryGetProperty(name, out var property))
        {
            return $"There is no argument \"{name}\". Use: {string.Join(", ", properties.EnumerateObject().Select(p => p.Name))}.";
        }

        return value.ValueKind != JsonValueKind.Object ? null
            : value.EnumerateObject().Select(inner => Unknown(property, inner.Name, inner.Value)).FirstOrDefault(p => p is not null);
    }

    private static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}
