using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Motely.Mcp;

/// <summary>
/// One shape for every tool: short human text plus structured JSON. Errors set isError and
/// include structured { ok:false, error } so bots can branch without parsing text.
/// </summary>
internal static class ToolResults
{
    public static CallToolResult Ok(string text, object structured) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        StructuredContent = JsonSerializer.SerializeToElement(structured),
        IsError = false,
    };

    public static CallToolResult Error(string text)
    {
        string message = text.StartsWith("Error: ", StringComparison.Ordinal)
            ? text["Error: ".Length..]
            : text;
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text }],
            StructuredContent = JsonSerializer.SerializeToElement(new { ok = false, error = message }),
            IsError = true,
        };
    }
}
