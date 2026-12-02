using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol.Protocol;
using WorkItems;

namespace AiWorkItems;

internal static class ToolResults
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static CallToolResult Run<T>(Func<T> operation)
    {
        try
        {
            return Result(new { success = true, data = operation() }, isError: false);
        }
        catch (WorkItemException ex)
        {
            return Result(new
            {
                success = false,
                error = new { code = ex.Code, message = ex.Message }
            }, isError: true);
        }
    }

    private static CallToolResult Result<T>(T value, bool isError)
    {
        var json = JsonSerializer.SerializeToElement(value, JsonOptions);
        return new CallToolResult
        {
            IsError = isError,
            StructuredContent = json,
            Content = [new TextContentBlock { Text = json.GetRawText() }]
        };
    }
}
