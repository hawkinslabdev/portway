namespace PortwayApi.Endpoints;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PortwayApi.Classes;
using PortwayApi.Helpers;

public static partial class WebUiEndpointExtensions
{
    private const int MaxNameLength = 100;
    private static readonly object JsonBodyKey = new();
    private static readonly SemaphoreSlim ConfigWriteLock = new(1, 1);

    private static async ValueTask<object?> RequireJsonObject(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!http.Request.HasJsonContentType())
            return PortwayResults.MinimalError("Content-Type must be application/json", 415);

        try
        {
            var body = await http.Request.ReadFromJsonAsync<JsonElement>(http.RequestAborted);
            if (body.ValueKind != JsonValueKind.Object)
                return PortwayResults.MinimalError("Request body must be a JSON object", 400);
            http.Items[JsonBodyKey] = body;
        }
        catch (JsonException)
        {
            return PortwayResults.MinimalError(JsonBody.InvalidMessage, 400);
        }

        return await next(context);
    }

    // config edits read a file and rewrite it, so two at once lose one
    private static async ValueTask<object?> SerializeConfigWrite(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        await ConfigWriteLock.WaitAsync(context.HttpContext.RequestAborted);
        try
        {
            return await next(context);
        }
        finally
        {
            ConfigWriteLock.Release();
        }
    }

    private static JsonElement BodyOf(HttpContext context) => (JsonElement)context.Items[JsonBodyKey]!;

    private static string? TextOf(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string ContentVersion(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static IResult? StaleEdit(JsonElement body, string? current, string subject) =>
        TextOf(body, "version") is { } opened && opened != current
            ? PortwayResults.MinimalError(current is null
                ? $"This {subject} was renamed or deleted. Reload the page."
                : $"This {subject} changed after you opened it. Reload it and apply your edit again.", 409)
            : null;

    private static string? EndpointNameError(string type, string name, string filePath, string? movedFrom = null)
    {
        var parts = name.Split('/');
        if (parts.Any(p => p.Length > MaxNameLength))
            return $"Each part of the name is limited to {MaxNameLength} characters";
        if (parts[..^1].Any(p => EndpointVersion.TryParse(p, out _)))
            return "A version such as v2 cannot be a namespace";
        if (EndpointVersion.TryParse(parts[^1], out _)
            && (movedFrom is not null || !File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(filePath))!, "entity.json"))))
            return $"{parts[^1]} is reserved for a version of an endpoint. Pick another name.";

        var root = EndpointsDirectoryOf(type)!;
        var folder = Path.GetDirectoryName(filePath)!;
        return Directory.Exists(root)
            && Directory.EnumerateFiles(root, "entity.json", SearchOption.AllDirectories).Select(f => Path.GetDirectoryName(f)!)
                .FirstOrDefault(f => f.Equals(folder, StringComparison.OrdinalIgnoreCase) && f != movedFrom) is { } existing
            ? $"An endpoint named {Path.GetRelativePath(root, existing).Replace('\\', '/')} already exists"
            : null;
    }

    private static string? NestedEndpointsError(string endpointDir, string action)
    {
        var nested = Directory.EnumerateFiles(endpointDir, "entity.json", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(endpointDir, Path.GetDirectoryName(f)!).Replace('\\', '/'))
            .Where(n => n != "." && !EndpointVersion.TryParse(n, out _))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return nested.Count == 0 ? null : $"{action} nested endpoints {string.Join(", ", nested)} first";
    }
}
