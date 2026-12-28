namespace PortwayApi.Endpoints;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PortwayApi.Classes;

public static partial class WebUiEndpointExtensions
{
    private const string InvalidStoredAuthentication = "Authentication in settings.json is invalid. Correct it in Raw JSON.";
    private static readonly string[] AuthenticationTypes = ["ApiKey", "Basic", "Bearer", "JWT", "HMACv2", "HMAC"];
    private static readonly string[] CredentialLocations = ["Header", "Query", "Cookie"];
    private static readonly JsonSerializerOptions SkipNulls = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static bool TryReadAuthentication(JsonObject settings, out AuthenticationSettings? stored)
    {
        stored = null;
        try
        {
            stored = settings["Authentication"]?.Deserialize<AuthenticationSettings>();
            return stored?.Methods.All(m => m is { Type: not null, Name: not null, Value: not null, In: not null }) ?? true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static object? DescribeAuthentication(JsonObject settings, bool isAdministrator)
    {
        if (!TryReadAuthentication(settings, out var stored) || stored is null)
            return null;

        return new
        {
            enabled = stored.Enabled,
            override_global_token = stored.OverrideGlobalToken,
            methods = stored.Methods.Select((m, id) => isAdministrator
                ? new
                {
                    id,
                    type = m.Type,
                    name = m.Name,
                    @in = m.In,
                    issuer = m.Issuer,
                    audience = m.Audience,
                    publicKey = m.PublicKey,
                    algorithm = m.Algorithm,
                    clientId = m.ClientId,
                    introspectionEndpoint = m.IntrospectionEndpoint,
                    allowed_endpoints = m.AllowedEndpoints,
                    has_value = !string.IsNullOrEmpty(m.Value),
                    has_secret = !string.IsNullOrEmpty(m.Secret),
                    has_client_secret = !string.IsNullOrEmpty(m.ClientSecret)
                }
                : (object)new { id, type = m.Type, @in = m.In, allowed_endpoints = m.AllowedEndpoints })
        };
    }

    // ids are positions in the stored list, so they are read only from a request with a checked version
    internal static string? ApplyAuthentication(JsonObject settings, JsonElement body)
    {
        if (!body.TryGetProperty("authentication", out var sent) || sent.ValueKind == JsonValueKind.Null)
            return null;
        if (sent.ValueKind != JsonValueKind.Object)
            return "authentication must be an object";
        if (!TryReadAuthentication(settings, out var stored))
            return InvalidStoredAuthentication;

        var enabled = IsTrue(sent, "enabled");
        if (!enabled && stored is null)
            return null;

        var methods = stored?.Methods ?? [];
        if (enabled)
        {
            if (!sent.TryGetProperty("methods", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
                return "Add an authentication method, or turn off custom authentication";

            var readsStored = TextOf(body, "version") is not null;
            var merged = new List<AuthenticationMethod>();
            foreach (var item in list.EnumerateArray())
            {
                var type = AuthenticationTypes.FirstOrDefault(t => t.Equals(TextOf(item, "type"), StringComparison.OrdinalIgnoreCase));
                if (type is null)
                    return $"Authentication method type must be one of {string.Join(", ", AuthenticationTypes)}";

                var before = readsStored && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var index)
                    && index >= 0 && index < methods.Count && methods[index].Type.Equals(type, StringComparison.OrdinalIgnoreCase)
                        ? methods[index]
                        : null;
                if (!TryReadAllowedEndpoints(item, before, out var allowedEndpoints))
                    return $"{type}: allowed_endpoints must be an array of endpoint names";
                var method = MergeMethod(item, type, before, allowedEndpoints);
                if (MethodError(method) is { } error)
                    return error;
                merged.Add(method);
            }
            methods = merged;
        }

        settings["Authentication"] = JsonSerializer.SerializeToNode(new AuthenticationSettings
        {
            Enabled = enabled,
            OverrideGlobalToken = IsTrue(sent, "override_global_token"),
            Methods = methods
        }, SkipNulls);
        return null;
    }

    private static AuthenticationMethod MergeMethod(JsonElement sent, string type, AuthenticationMethod? before, List<string>? allowedEndpoints) => new()
    {
        Type = type,
        Name = TextOf(sent, "name")?.Trim() ?? "",
        Value = Entered(sent, "value") ?? before?.Value ?? "",
        In = TextOf(sent, "in") ?? "Header",
        Issuer = Entered(sent, "issuer"),
        Audience = Entered(sent, "audience"),
        Secret = Entered(sent, "secret") ?? before?.Secret,
        PublicKey = Entered(sent, "publicKey"),
        Algorithm = Entered(sent, "algorithm"),
        ClientId = Entered(sent, "clientId"),
        ClientSecret = Entered(sent, "clientSecret") ?? before?.ClientSecret,
        IntrospectionEndpoint = Entered(sent, "introspectionEndpoint"),
        AllowedEndpoints = allowedEndpoints
    };

    private static bool TryReadAllowedEndpoints(JsonElement sent, AuthenticationMethod? before, out List<string>? allowed)
    {
        allowed = before?.AllowedEndpoints;
        if (!sent.TryGetProperty("allowed_endpoints", out var list) || list.ValueKind == JsonValueKind.Null)
            return true;
        if (list.ValueKind != JsonValueKind.Array || list.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(e.GetString())))
            return false;

        List<string> entered = [.. list.EnumerateArray().Select(e => e.GetString()!.Trim())];
        if (before is not { AllowedEndpoints: null } || entered is not ["*"])
            allowed = entered;
        return true;
    }

    private static string? MethodError(AuthenticationMethod method) => method.Type switch
    {
        _ when !CredentialLocations.Contains(method.In, StringComparer.OrdinalIgnoreCase) => $"{method.Type}: In must be Header, Query or Cookie",
        "ApiKey" or "Basic" when method.Name.Length == 0 => $"{method.Type}: enter a name",
        "ApiKey" or "Basic" or "Bearer" when string.IsNullOrWhiteSpace(method.Value) => $"{method.Type}: enter a value",
        "JWT" when string.IsNullOrWhiteSpace(method.Secret) && method.PublicKey is null => "JWT: enter a secret or a public key",
        "HMAC" or "HMACv2" when method.Name.Length == 0 => $"{method.Type}: enter a header name",
        "HMAC" or "HMACv2" when string.IsNullOrWhiteSpace(method.Secret) => $"{method.Type}: enter a shared secret",
        _ => null
    };

    private static string? Entered(JsonElement element, string property) =>
        TextOf(element, property) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static bool IsTrue(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}
