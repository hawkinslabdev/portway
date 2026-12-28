namespace PortwayApi.Endpoints;

using PortwayApi.Auth;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using PortwayApi.Classes;
using PortwayApi.Helpers;
using PortwayApi.Interfaces;
using Serilog;


public static partial class WebUiEndpointExtensions
{
    private static Task WriteSettingsFileAsync(string path, string json) =>
        AtomicFile.WriteAllTextAsync(path, json.EndsWith('\n') ? json : json + "\n");

    private static string EnvironmentPath(params string[] parts) =>
        Path.Combine([Directory.GetCurrentDirectory(), "environments", .. parts]);

    private static bool IsEnvironmentName(string name) => name.Length <= MaxNameLength && EnvironmentNamePattern().IsMatch(name);

    private static async Task WriteEnvironmentListAsync(EnvironmentSettings settings, string serverName, IEnumerable<string> allowed)
    {
        var path = EnvironmentPath("settings.json");
        var root = File.Exists(path) ? TryParseObject(await File.ReadAllTextAsync(path)) ?? [] : [];
        if (root["Environment"] is not JsonObject environment)
            root["Environment"] = environment = [];
        environment["ServerName"] = serverName;
        environment["AllowedEnvironments"] = new JsonArray([.. allowed.Select(e => (JsonNode?)e)]);
        await WriteSettingsFileAsync(path, root.ToJsonString(SharedJsonOptions.Indented));
        settings.Reload();
    }

    // secrets are saved by their own routes, so the form ignores them
    private static string FormVersion(string content)
    {
        if (TryParseObject(content) is not { } settings)
            return ContentVersion(content);
        settings.Remove("Secrets");
        return ContentVersion(settings.ToJsonString());
    }

    private static bool TryReadHeaders(JsonElement body, [NotNullWhen(true)] out JsonObject? headers)
    {
        headers = [];
        if (!body.TryGetProperty("headers", out var sent))
            return true;
        if (sent.ValueKind != JsonValueKind.Object || sent.EnumerateObject().Any(h => h.Value.ValueKind != JsonValueKind.String))
        {
            headers = null;
            return false;
        }
        foreach (var header in sent.EnumerateObject())
            headers[header.Name] = header.Value.GetString();
        return true;
    }

    private static string? SettingsError(string raw)
    {
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject root)
                return "settings.json must be a JSON object";
            if (!root.ContainsKey("ConnectionString") && !root.ContainsKey("ServerName") && !root.ContainsKey("Headers"))
                return "JSON must contain at least one of: ConnectionString, ServerName, Headers";
            JsonSerializer.Deserialize<EnvironmentConfig>(raw);
            return null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return $"Invalid JSON: {ex.Message}";
        }
    }

    // endpoint files and tokens refer to an environment by name
    private static async Task<int> RenameEnvironmentInEndpointsAsync(IServiceProvider services, string name, string newName)
    {
        var root = Path.Combine(Directory.GetCurrentDirectory(), "endpoints");
        var changed = 0;
        foreach (var file in Directory.Exists(root) ? Directory.GetFiles(root, "entity.json", SearchOption.AllDirectories) : [])
        {
            var json = await File.ReadAllTextAsync(file);
            if (TryParseObject(json) is not { } entity
                || entity.FirstOrDefault(p => p.Key.Equals("AllowedEnvironments", StringComparison.OrdinalIgnoreCase)).Value is not JsonArray allowed)
                continue;

            var at = Enumerable.Range(0, allowed.Count).Where(i => allowed[i] is JsonValue v && v.TryGetValue<string>(out var e) && e.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (at.Count == 0)
                continue;

            foreach (var i in at)
                allowed[i] = newName;
            var format = FormatOf(json);
            var updated = KeepInlineValues(entity.ToJsonString(format), json, format);
            Services.Configuration.ConfigBackupService.Backup(file);
            await AtomicFile.WriteAllTextAsync(file, json.EndsWith('\n') ? updated + "\n" : updated);
            changed++;
        }

        if (changed > 0)
            foreach (var type in ConsoleTypes.Values.Where(t => t != EndpointType.Composite))
                ReloadEndpoints(services, type);
        return changed;
    }

    private static void MapEnvironmentRoutes(WebApplication app, PortwayApi.Services.Configuration.ConfigAuditService configAudit)
    {
        void Audit(HttpContext ctx, string action, string targetType, string target, string? details = null, string? backupPath = null)
            => configAudit.Record(action, targetType, target, ctx.Connection.RemoteIpAddress?.ToString(), details, backupPath);

        app.MapGet("/_/api/environments", () =>
        {
            var envSettings = app.Services.GetRequiredService<EnvironmentSettings>();
            var globalPath = Path.Combine(Directory.GetCurrentDirectory(), "environments", "settings.json");
            var lastModified = File.Exists(globalPath)
                ? new DateTimeOffset(File.GetLastWriteTimeUtc(globalPath), TimeSpan.Zero).ToUnixTimeSeconds()
                : 0L;
            return Results.Json(new
            {
                server_name = envSettings.ServerName,
                allowed_environments = envSettings.AllowedEnvironments,
                missing_environments = envSettings.AllowedEnvironments.Where(e => !File.Exists(EnvironmentPath(e, "settings.json"))),
                last_modified = lastModified
            });
        }).ExcludeFromDescription();

        // Environment CRUD
        app.MapPut("/_/api/environments/settings", async (HttpContext context) =>
        {
            var body = BodyOf(context);
            var envSettings = app.Services.GetRequiredService<EnvironmentSettings>();
            var allowedEnvs = envSettings.AllowedEnvironments;
            if (body.TryGetProperty("allowed_environments", out var sent))
            {
                if (sent.ValueKind != JsonValueKind.Array || sent.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String || !IsEnvironmentName(e.GetString()!)))
                    return PortwayResults.MinimalError("allowed_environments must contain valid environment names", 400);
                allowedEnvs = [.. sent.EnumerateArray().Select(e => e.GetString()!).Distinct(StringComparer.OrdinalIgnoreCase)];
                if (allowedEnvs.Count == 0)
                    return PortwayResults.MinimalError("allowed_environments must contain at least one environment", 400);
            }

            var backupPath = Services.Configuration.ConfigBackupService.Backup(EnvironmentPath("settings.json"));
            await WriteEnvironmentListAsync(envSettings, TextOf(body, "server_name") ?? envSettings.ServerName, allowedEnvs);
            Audit(context, "update", "environment-settings", "environments/settings.json", null, backupPath);
            return Results.Ok(new { ok = true });
        }).AddEndpointFilter(RequireJsonObject).AddEndpointFilter(SerializeConfigWrite).ExcludeFromDescription();

        app.MapGet("/_/api/environments/{name}", (string name, HttpContext context) =>
        {
            var isAdministrator = context.Items[SignedInRoleKey] as string == AdminUserRoles.Administrator;
            if (!IsEnvironmentName(name))
                return PortwayResults.MinimalError("Invalid environment name", 400);

            var envPath = Path.Combine(Directory.GetCurrentDirectory(), "environments", name, "settings.json");
            if (!File.Exists(envPath))
                return Results.Json(new
                {
                    name,
                    exists = false,
                    server_name = (string?)null,
                    connection_string = (string?)null,
                    connection_string_encrypted = false,
                    headers = new Dictionary<string, string>(),
                    last_modified = 0L
                });

            try
            {
                var json = File.ReadAllText(envPath);
                if (TryParseObject(json) is not { } settings)
                    return PortwayResults.MinimalError("settings.json is not a JSON object. Correct the file on disk.", 422);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var cs = TextOf(root, "ConnectionString");
                var sn = TextOf(root, "ServerName");
                var hdrs = new Dictionary<string, string>();
                if (root.TryGetProperty("Headers", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
                    foreach (var h in hEl.EnumerateObject())
                        hdrs[h.Name] = TextOf(hEl, h.Name) ?? "";
                var lastMod = new DateTimeOffset(File.GetLastWriteTimeUtc(envPath), TimeSpan.Zero).ToUnixTimeSeconds();
                var isEncrypted = cs != null && cs.StartsWith("PWENC:");
                var secretNames = root.TryGetProperty("Secrets", out var secretsEl) && secretsEl.ValueKind == JsonValueKind.Object
                    ? secretsEl.EnumerateObject().Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase).ToList()
                    : [];

                return Results.Json(new
                {
                    name,
                    exists = true,
                    secret_names = secretNames,
                    server_name = sn,
                    connection_string = isEncrypted || !isAdministrator ? null : cs,
                    connection_string_encrypted = isEncrypted,
                    headers = isAdministrator ? hdrs : hdrs.ToDictionary(h => h.Key, _ => "Set"),
                    authentication = DescribeAuthentication(settings, isAdministrator),
                    version = FormVersion(json),
                    last_modified = lastMod
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Reading environment {Name} failed", name);
                return PortwayResults.MinimalServerError(context);
            }
        }).ExcludeFromDescription();

        app.MapGet("/_/api/environments/{name}/raw", (string name, HttpContext context) =>
        {
            if (context.Items[SignedInRoleKey] as string != AdminUserRoles.Administrator)
                return PortwayResults.MinimalError("This action needs an administrator account", 403);

            if (!IsEnvironmentName(name))
                return PortwayResults.MinimalError("Invalid environment name", 400);

            var envPath = Path.Combine(Directory.GetCurrentDirectory(), "environments", name, "settings.json");
            if (!File.Exists(envPath))
                return PortwayResults.MinimalError("File not found", 404);

            try
            {
                var raw = File.ReadAllText(envPath);
                var lastMod = new DateTimeOffset(File.GetLastWriteTimeUtc(envPath), TimeSpan.Zero).ToUnixTimeSeconds();
                return Results.Json(new { content = raw, last_modified = lastMod, version = ContentVersion(raw) });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Reading environment {Name} failed", name);
                return PortwayResults.MinimalServerError(context);
            }
        }).ExcludeFromDescription();

        app.MapPut("/_/api/environments/{name}/raw", async (string name, HttpContext context) =>
        {
            if (!IsEnvironmentName(name))
                return PortwayResults.MinimalError("Invalid environment name", 400);

            var body = BodyOf(context);
            if (!body.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.String)
                return PortwayResults.MinimalError("content field required", 400);

            var raw = contentEl.GetString() ?? "";
            if (SettingsError(raw) is { } settingsError)
                return PortwayResults.MinimalError(settingsError, 400);

            var envPath = EnvironmentPath(name, "settings.json");
            var existing = File.Exists(envPath) ? await File.ReadAllTextAsync(envPath) : null;
            if (StaleEdit(body, existing is null ? null : ContentVersion(existing), "environment") is { } stale)
                return stale;
            if (existing is null && !app.Services.GetRequiredService<EnvironmentSettings>().IsEnvironmentAllowed(name))
                return PortwayResults.MinimalError("Environment not found", 404);

            // raw saves never bypass encryption, unless the file opts out
            if (JsonNode.Parse(raw) is JsonObject rawObject && EncryptAtRest(rawObject))
                raw = rawObject.ToJsonString(SharedJsonOptions.Indented);
            if (!raw.EndsWith('\n'))
                raw += "\n";

            Directory.CreateDirectory(Path.GetDirectoryName(envPath)!);
            var backupPath = Services.Configuration.ConfigBackupService.Backup(envPath);
            await WriteSettingsFileAsync(envPath, raw);
            Audit(context, "update-raw", "environment", name, null, backupPath);
            var lastMod = new DateTimeOffset(File.GetLastWriteTimeUtc(envPath), TimeSpan.Zero).ToUnixTimeSeconds();
            return Results.Ok(new { ok = true, last_modified = lastMod, version = ContentVersion(raw) });
        }).AddEndpointFilter(RequireJsonObject).AddEndpointFilter(SerializeConfigWrite).ExcludeFromDescription();

        app.MapPut("/_/api/environments/{name}/secrets/{secret}", async (string name, string secret, HttpContext context) =>
        {
            if (!IsEnvironmentName(name) || !SecretReference.IsValidName(secret))
                return PortwayResults.MinimalError("Invalid environment or secret name", 400);

            var body = BodyOf(context);
            if (Entered(body, "value") is not { } value)
                return PortwayResults.MinimalError("A secret value is required", 400);

            return await EditSecretsAsync(context, name, secret, secrets =>
            {
                RemoveSecret(secrets, secret);
                secrets[secret] = value;
                return true;
            }, "set-secret");
        }).AddEndpointFilter(RequireJsonObject).AddEndpointFilter(SerializeConfigWrite).ExcludeFromDescription();

        app.MapDelete("/_/api/environments/{name}/secrets/{secret}", async (string name, string secret, HttpContext context) =>
        {
            if (!IsEnvironmentName(name) || !SecretReference.IsValidName(secret))
                return PortwayResults.MinimalError("Invalid environment or secret name", 400);

            return await EditSecretsAsync(context, name, secret, secrets => RemoveSecret(secrets, secret), "delete-secret");
        }).AddEndpointFilter(SerializeConfigWrite).ExcludeFromDescription();

        async Task<IResult> EditSecretsAsync(HttpContext context, string name, string secret, Func<JsonObject, bool> edit, string action)
        {
            var envPath = Path.Combine(Directory.GetCurrentDirectory(), "environments", name, "settings.json");
            if (!File.Exists(envPath))
                return PortwayResults.MinimalError("Environment not found", 404);

            if (TryParseObject(await File.ReadAllTextAsync(envPath)) is not { } settings)
                return PortwayResults.MinimalError("settings.json is not a JSON object", 400);

            var secrets = settings["Secrets"] as JsonObject ?? new JsonObject();
            settings["Secrets"] = secrets;
            if (!edit(secrets))
                return PortwayResults.MinimalError("Secret not found", 404);
            if (secrets.Count == 0)
                settings.Remove("Secrets");

            EncryptAtRest(settings);
            var backupPath = Services.Configuration.ConfigBackupService.Backup(envPath);
            await WriteSettingsFileAsync(envPath, settings.ToJsonString(SharedJsonOptions.Indented));
            Audit(context, action, "environment-secret", $"{name}/{secret}", null, backupPath);
            var lastMod = new DateTimeOffset(File.GetLastWriteTimeUtc(envPath), TimeSpan.Zero).ToUnixTimeSeconds();
            return Results.Ok(new { ok = true, last_modified = lastMod });
        }

        app.MapPost("/_/api/environments/{name}/test", async (string name) =>
        {
            if (!IsEnvironmentName(name))
                return PortwayResults.MinimalError("Invalid environment name", 400);

            var envPath = Path.Combine(Directory.GetCurrentDirectory(), "environments", name, "settings.json");
            if (!File.Exists(envPath))
                return PortwayResults.MinimalError("No settings.json found for this environment", 404);

            try
            {
                var provider = app.Services.GetRequiredService<IEnvironmentSettingsProvider>();
                var (connectionString, _, _) = await provider.LoadEnvironmentOrThrowAsync(name);

                var sqlProviderFactory = app.Services.GetRequiredService<PortwayApi.Services.Providers.ISqlProviderFactory>();
                var sqlProvider = sqlProviderFactory.GetProvider(connectionString);

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await using var conn = sqlProvider.CreateConnection(connectionString);
                await conn.OpenAsync(cts.Token);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sqlProvider.HealthCheckQuery;
                cmd.CommandTimeout = 4;
                await cmd.ExecuteScalarAsync(cts.Token);

                return Results.Ok(new { ok = true, message = "Connection successful" });
            }
            catch (Exception ex)
            {
                var msg = ex.InnerException?.Message ?? ex.Message;
                return Results.Json(new { ok = false, error = msg });
            }
        }).ExcludeFromDescription();

        app.MapPost("/_/api/environments", async (HttpContext context) =>
        {
            var body = BodyOf(context);
            var name = TextOf(body, "name") ?? "";
            var envSettings = app.Services.GetRequiredService<EnvironmentSettings>();

            if (!IsEnvironmentName(name))
                return PortwayResults.MinimalError($"Invalid environment name. Use only letters, numbers, hyphens, and underscores, up to {MaxNameLength} characters.", 400);
            if (envSettings.IsEnvironmentAllowed(name))
                return PortwayResults.MinimalError("Environment already exists", 409);

            var envSettingsPath = EnvironmentPath(name, "settings.json");
            var useExisting = IsTrue(body, "use_existing");
            if (File.Exists(envSettingsPath) && !useExisting)
                return PortwayResults.MinimalError($"Files of an earlier environment {name} exist. Use them, or pick another name.", 409, "use_existing");

            if (!File.Exists(envSettingsPath))
            {
                if (!TryReadHeaders(body, out var headers))
                    return PortwayResults.MinimalError("Header values must be text", 400);

                var model = new JsonObject
                {
                    ["ConnectionString"] = TextOf(body, "connection_string") ?? "",
                    ["ServerName"] = TextOf(body, "server_name") ?? envSettings.ServerName,
                    ["Headers"] = headers
                };
                if (ApplyAuthentication(model, body) is { } authError)
                    return PortwayResults.MinimalError(authError, 400);
                EncryptAtRest(model);
                Directory.CreateDirectory(EnvironmentPath(name));
                await WriteSettingsFileAsync(envSettingsPath, model.ToJsonString(SharedJsonOptions.Indented));
            }

            await WriteEnvironmentListAsync(envSettings, envSettings.ServerName, envSettings.AllowedEnvironments.Append(name));
            Audit(context, "create", "environment", name);
            return Results.Json(new { ok = true, name }, statusCode: 201);
        }).AddEndpointFilter(RequireJsonObject).AddEndpointFilter(SerializeConfigWrite).ExcludeFromDescription();

        app.MapPut("/_/api/environments/{name}", async (string name, HttpContext context) =>
        {
            if (!IsEnvironmentName(name))
                return PortwayResults.MinimalError("Invalid environment name", 400);

            var body = BodyOf(context);
            var envSettingsPath = EnvironmentPath(name, "settings.json");
            var existing = File.Exists(envSettingsPath) ? await File.ReadAllTextAsync(envSettingsPath) : null;
            if (existing is null && !app.Services.GetRequiredService<EnvironmentSettings>().IsEnvironmentAllowed(name))
                return PortwayResults.MinimalError("Environment not found", 404);
            if (StaleEdit(body, existing is null ? null : FormVersion(existing), "environment") is { } stale)
                return stale;
            if (TryParseObject(existing ?? "{}") is not { } settings)
                return PortwayResults.MinimalError("settings.json is not a JSON object. Correct the file on disk.", 409);

            if (!TryReadHeaders(body, out var headers))
                return PortwayResults.MinimalError("Header values must be text", 400);
            if (ApplyAuthentication(settings, body) is { } authError)
                return PortwayResults.MinimalError(authError, 400);

            if (Entered(body, "connection_string") is { } connectionString)
                settings["ConnectionString"] = connectionString;
            else if (!settings.ContainsKey("ConnectionString"))
                settings["ConnectionString"] = "";
            if (TextOf(body, "server_name") is { } serverName)
                settings["ServerName"] = serverName;
            if (body.TryGetProperty("headers", out _) || !settings.ContainsKey("Headers"))
                settings["Headers"] = headers;
            EncryptAtRest(settings);

            Directory.CreateDirectory(EnvironmentPath(name));
            var backupPath = Services.Configuration.ConfigBackupService.Backup(envSettingsPath);
            var saved = settings.ToJsonString(SharedJsonOptions.Indented);
            await WriteSettingsFileAsync(envSettingsPath, saved);
            Audit(context, "update", "environment", name, null, backupPath);
            var lastMod = new DateTimeOffset(File.GetLastWriteTimeUtc(envSettingsPath), TimeSpan.Zero).ToUnixTimeSeconds();
            return Results.Ok(new { ok = true, last_modified = lastMod, version = FormVersion(saved) });
        }).AddEndpointFilter(RequireJsonObject).AddEndpointFilter(SerializeConfigWrite).ExcludeFromDescription();

        app.MapMethods("/_/api/environments/{name}", ["PATCH"], async (string name, HttpContext context, TokenService tokenService) =>
        {
            if (!IsEnvironmentName(name))
                return PortwayResults.MinimalError("Invalid environment name", 400);

            var body = BodyOf(context);
            var newName = TextOf(body, "new_name")?.Trim() ?? "";
            if (!IsEnvironmentName(newName))
                return PortwayResults.MinimalError("Invalid new name", 400);

            var envSettings = app.Services.GetRequiredService<EnvironmentSettings>();
            var oldDir = EnvironmentPath(name);
            var newDir = EnvironmentPath(newName);
            var caseOnly = newName.Equals(name, StringComparison.OrdinalIgnoreCase);

            if (!envSettings.IsEnvironmentAllowed(name))
                return PortwayResults.MinimalError("Environment not found", 404);
            if (newName == name || (!caseOnly && envSettings.IsEnvironmentAllowed(newName)))
                return PortwayResults.MinimalError("An environment with that name already exists", 409);
            if (!caseOnly && Directory.Exists(newDir))
                return PortwayResults.MinimalError($"Files of an earlier environment {newName} exist. Pick another name.", 409);

            if (Directory.Exists(oldDir)) Directory.Move(oldDir, newDir);

            await WriteEnvironmentListAsync(envSettings, envSettings.ServerName,
                envSettings.AllowedEnvironments.Select(e => e.Equals(name, StringComparison.OrdinalIgnoreCase) ? newName : e));
            var endpoints = await RenameEnvironmentInEndpointsAsync(app.Services, name, newName);
            var tokens = await tokenService.RenameEnvironmentAsync(name, newName);

            Audit(context, "rename", "environment", $"{name} -> {newName}", $"{endpoints} endpoints and {tokens} tokens updated");
            return Results.Ok(new { ok = true, name = newName, endpoints, tokens });
        }).AddEndpointFilter(RequireJsonObject).AddEndpointFilter(SerializeConfigWrite).ExcludeFromDescription();

        app.MapDelete("/_/api/environments/{name}", async (string name, HttpRequest request) =>
        {
            if (!IsEnvironmentName(name))
                return PortwayResults.MinimalError("Invalid environment name", 400);

            var envSettings = app.Services.GetRequiredService<EnvironmentSettings>();
            if (!envSettings.IsEnvironmentAllowed(name))
                return PortwayResults.MinimalError("Environment not found", 404);

            var envDir = EnvironmentPath(name);
            var deleteFiles = request.Query["delete_files"] == "true";
            var backupPath = Services.Configuration.ConfigBackupService.Backup(EnvironmentPath(name, "settings.json"));
            await WriteEnvironmentListAsync(envSettings, envSettings.ServerName,
                envSettings.AllowedEnvironments.Where(e => !e.Equals(name, StringComparison.OrdinalIgnoreCase)));
            if (deleteFiles && Directory.Exists(envDir))
                Directory.Delete(envDir, true);
            Audit(request.HttpContext, "delete", "environment", name, deleteFiles ? "files deleted" : "files kept", backupPath);
            return Results.Ok(new { ok = true });
        }).AddEndpointFilter(SerializeConfigWrite).ExcludeFromDescription();

    }

    [GeneratedRegex(@"^[a-zA-Z0-9_-]+$")]
    private static partial Regex EnvironmentNamePattern();

    private static bool RemoveSecret(JsonObject secrets, string secret)
    {
        var existing = secrets.Select(p => p.Key).Where(k => k.Equals(secret, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var key in existing)
            secrets.Remove(key);
        return existing.Count > 0;
    }

    internal static bool EncryptAtRest(JsonObject settings)
    {
        // secret values are encrypted even when the file opts out
        var changed = false;
        if (settings["Secrets"] is JsonObject secretValues)
        {
            foreach (var (key, value) in secretValues.ToList())
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) && !SettingsEncryptionHelper.IsEncrypted(text))
                {
                    secretValues[key] = SettingsEncryptionHelper.Encrypt(text);
                    changed = true;
                }
            }
        }

        if (settings["Encrypt"] is JsonValue optOut && optOut.TryGetValue<bool>(out var encrypt) && !encrypt)
            return changed;

        if (settings["ConnectionString"] is JsonValue cs && cs.TryGetValue<string>(out var connection)
            && !string.IsNullOrEmpty(connection) && !SettingsEncryptionHelper.IsEncrypted(connection))
        {
            settings["ConnectionString"] = SettingsEncryptionHelper.Encrypt(connection);
            changed = true;
        }

        if (settings["Headers"] is JsonObject headers)
            foreach (var name in headers.Select(h => h.Key).Where(HeaderPolicy.IsSensitiveName).ToList())
                changed |= EncryptText(headers, name);

        if (settings["Authentication"]?["Methods"] is JsonArray methods)
            foreach (var method in methods.OfType<JsonObject>())
                foreach (var name in (string[])["Value", "Secret", "ClientSecret"])
                    changed |= EncryptText(method, name);

        return changed;
    }

    private static bool EncryptText(JsonObject parent, string name)
    {
        if (parent[name] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text) || SettingsEncryptionHelper.IsEncrypted(text))
            return false;
        parent[name] = SettingsEncryptionHelper.Encrypt(text);
        return true;
    }
}
