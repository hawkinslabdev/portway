using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using PortwayApi.Classes;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

public partial class WebUiSecurityTests
{
    private sealed class ConfigConsole(HttpClient client, string cookie, string csrf) : IDisposable
    {
        private readonly string _environments = Path.Combine(Directory.GetCurrentDirectory(), "environments", "settings.json");
        private readonly string _environmentsBefore = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "environments", "settings.json"));

        public string Tag { get; } = $"cw{Guid.NewGuid():N}"[..12];
        public required IServiceProvider Services { get; init; }

        public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(string method, string url, object? body = null)
        {
            using var response = await client.SendAsync(AuthedRequest(new HttpMethod(method), "/_/api" + url, cookie, csrf, body), TestContext.Current.CancellationToken);
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken));
        }

        public async Task<HttpStatusCode> SendRawAsync(string method, string url, string body)
        {
            var request = AuthedRequest(new HttpMethod(method), "/_/api" + url, cookie, csrf);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            return response.StatusCode;
        }

        public static string EndpointFolder(string type, string name) => Path.Combine(Directory.GetCurrentDirectory(), "endpoints", type, name);

        public string EnvironmentFile(string name) => Path.Combine(Directory.GetCurrentDirectory(), "environments", name, "settings.json");

        public JsonNode Environment(string name) => JsonNode.Parse(File.ReadAllText(EnvironmentFile(name)))!;

        public void Dispose()
        {
            File.WriteAllText(_environments, _environmentsBefore);
            Services.GetRequiredService<EnvironmentSettings>().Reload();
            foreach (var root in (string[])["environments", ".backups/environments", "endpoints/SQL", "endpoints/Static", ".backups/endpoints/SQL", ".backups/endpoints/Static"])
            {
                var path = Path.Combine(Directory.GetCurrentDirectory(), root);
                if (!Directory.Exists(path)) continue;
                foreach (var dir in Directory.GetDirectories(path).Where(d => Path.GetFileName(d).StartsWith(Tag, StringComparison.OrdinalIgnoreCase)))
                    Directory.Delete(dir, recursive: true);
            }
            EndpointHandler.ReloadAllEndpoints();
        }
    }

    private async Task<ConfigConsole> OpenConfigConsoleAsync()
    {
        var client = CreateClient();
        var (cookie, csrf) = await LoginAsync(client);
        return new ConfigConsole(client, cookie, csrf) { Services = _factory.Services };
    }

    private static object SqlContent(params string[] environments) => new { DatabaseObjectName = "Items", DatabaseSchema = "dbo", AllowedColumns = new[] { "Id" }, AllowedEnvironments = environments };

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{bad")]
    [InlineData("\"x\"")]
    [InlineData("{\"name\":5,\"new_name\":5}")]
    public async Task ConfigWrites_RefuseInvalidBodies(string body)
    {
        using var console = await OpenConfigConsoleAsync();
        var name = console.Tag;
        Assert.Equal(HttpStatusCode.Created, (await console.SendAsync("POST", "/environments", new { name })).Status);
        Assert.Equal(HttpStatusCode.Created, (await console.SendAsync("POST", "/endpoints/sql", new { name, content = SqlContent() })).Status);

        foreach (var (method, url) in new[]
        {
            ("POST", "/endpoints/sql"), ("PUT", $"/endpoints/sql/{name}"), ("PUT", $"/endpoints/sql/{name}?raw=true"), ("PATCH", $"/endpoints/sql/{name}"), ("POST", "/endpoints/sql/validate"),
            ("POST", "/environments"), ("PUT", $"/environments/{name}/raw"), ("PATCH", $"/environments/{name}"), ("PUT", $"/environments/{name}/secrets/A")
        })
            Assert.True(await console.SendRawAsync(method, url, body) == HttpStatusCode.BadRequest, $"{method} {url}");

        if (!body.StartsWith("{\"", StringComparison.Ordinal))
            foreach (var url in new[] { $"/environments/{name}", "/environments/settings", "/tokens/1" })
                Assert.True(await console.SendRawAsync("PUT", url, body) == HttpStatusCode.BadRequest, url);
    }

    [Fact]
    public async Task EnvironmentAuthentication_IsStoredEncryptedAndReturnedWithoutSecrets()
    {
        using var console = await OpenConfigConsoleAsync();
        var url = $"/environments/{console.Tag}";
        var created = await console.SendAsync("POST", "/environments", new
        {
            name = console.Tag,
            authentication = new { enabled = true, methods = new object[] { new { type = "ApiKey", name = "X-One", value = "first-value" }, new { type = "HMACv2", name = "X-Sig", secret = "hmac-secret" } } }
        });
        Assert.Equal(HttpStatusCode.Created, created.Status);

        var opened = (await console.SendAsync("GET", url)).Body;
        Assert.DoesNotContain("first-value", opened.GetRawText());
        Assert.DoesNotContain("PWENC", opened.GetProperty("authentication").GetRawText());
        Assert.True(opened.GetProperty("authentication").GetProperty("methods")[0].GetProperty("has_value").GetBoolean());
        Assert.DoesNotContain("first-value", File.ReadAllText(console.EnvironmentFile(console.Tag)));

        var second = new { id = 1, type = "HMACv2", name = "X-Signature" };
        var version = opened.GetProperty("version").GetString();
        Assert.Equal(HttpStatusCode.BadRequest, (await console.SendAsync("PUT", url, new { authentication = new { enabled = true, methods = new[] { second } } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await console.SendAsync("PUT", url, new { version, authentication = new { enabled = true, methods = new[] { new { id = 1, type = "JWT" } } } })).Status);
        Assert.Equal(HttpStatusCode.OK, (await console.SendAsync("PUT", url, new { version, authentication = new { enabled = true, override_global_token = true, methods = new[] { second } } })).Status);

        var settings = console.Environment(console.Tag)["Authentication"].Deserialize<AuthenticationSettings>()!;
        Assert.True(settings.Enabled);
        Assert.True(settings.OverrideGlobalToken);
        var method = Assert.Single(settings.Methods);
        Assert.Equal("X-Signature", method.Name);
        Assert.True(PortwayApi.Helpers.SettingsEncryptionHelper.TryDecryptValue(method.Secret!, out var plain));
        Assert.Equal("hmac-secret", plain);

        Assert.Equal(HttpStatusCode.OK, (await console.SendAsync("PUT", url, new { authentication = new { enabled = false, methods = Array.Empty<object>() } })).Status);
        settings = console.Environment(console.Tag)["Authentication"].Deserialize<AuthenticationSettings>()!;
        Assert.False(settings.Enabled);
        Assert.Single(settings.Methods);
    }

    [Fact]
    public async Task ParallelSecretAndFormSaves_AreAllStored()
    {
        using var console = await OpenConfigConsoleAsync();
        await console.SendAsync("POST", "/environments", new { name = console.Tag });

        var saves = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => i % 3 == 0
            ? console.SendAsync("PUT", $"/environments/{console.Tag}", new { server_name = $"srv{i}" })
            : console.SendAsync("PUT", $"/environments/{console.Tag}/secrets/S{i}", new { value = "v" })));

        Assert.All(saves, s => Assert.Equal(HttpStatusCode.OK, s.Status));
        Assert.Equal(20, console.Environment(console.Tag)["Secrets"]!.AsObject().Count);
    }

    [Fact]
    public async Task StaleSaves_Return409AndKeepTheFirstEdit()
    {
        using var console = await OpenConfigConsoleAsync();
        await console.SendAsync("POST", "/environments", new { name = console.Tag });
        await console.SendAsync("POST", "/endpoints/sql", new { name = console.Tag, content = SqlContent() });
        string endpoint = $"/endpoints/sql/{console.Tag}", environment = $"/environments/{console.Tag}";

        var version = (await console.SendAsync("GET", endpoint)).Body.GetProperty("version").GetString();
        var saved = await console.SendAsync("PUT", endpoint, new { version, content = SqlContent("500") });
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.Equal((await console.SendAsync("GET", endpoint)).Body.GetProperty("version").GetString(), saved.Body.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await console.SendAsync("PUT", endpoint, new { version, content = SqlContent("700") })).Status);
        Assert.Contains("500", File.ReadAllText(Path.Combine(ConfigConsole.EndpointFolder("SQL", console.Tag), "entity.json")));

        await console.SendAsync("DELETE", endpoint);
        Assert.Equal(HttpStatusCode.Conflict, (await console.SendAsync("PUT", endpoint, new { version, content = SqlContent() })).Status);
        Assert.False(Directory.Exists(ConfigConsole.EndpointFolder("SQL", console.Tag)));

        version = (await console.SendAsync("GET", environment)).Body.GetProperty("version").GetString();
        await console.SendAsync("PUT", $"{environment}/secrets/A", new { value = "v" });
        var form = await console.SendAsync("PUT", environment, new { version, server_name = "one" });
        Assert.Equal(HttpStatusCode.OK, form.Status);
        Assert.Equal((await console.SendAsync("GET", environment)).Body.GetProperty("version").GetString(), form.Body.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await console.SendAsync("PUT", environment, new { version, server_name = "two" })).Status);
        Assert.Equal("one", console.Environment(console.Tag)["ServerName"]!.GetValue<string>());

        version = (await console.SendAsync("GET", $"{environment}/raw")).Body.GetProperty("version").GetString();
        var raw = await console.SendAsync("PUT", $"{environment}/raw", new { version, content = """{"ServerName":"raw"}""" });
        Assert.Equal((await console.SendAsync("GET", $"{environment}/raw")).Body.GetProperty("version").GetString(), raw.Body.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await console.SendAsync("PUT", $"{environment}/raw", new { version, content = """{"ServerName":"x"}""" })).Status);
    }

    [Fact]
    public async Task EndpointDelete_RefusesNestedEndpointsAndRestoresSiblingFiles()
    {
        using var console = await OpenConfigConsoleAsync();
        var content = new { ContentType = "application/json", ContentFile = "content.json" };
        await console.SendAsync("POST", "/endpoints/static", new { name = console.Tag, content });
        await console.SendAsync("POST", "/endpoints/static", new { name = $"{console.Tag}/Child", content });
        var folder = ConfigConsole.EndpointFolder("Static", console.Tag);
        File.WriteAllText(Path.Combine(folder, "content.json"), "[1]");
        File.WriteAllText(Path.Combine(folder, "my-content.json"), "[1]");
        Directory.CreateDirectory(Path.Combine(folder, "examples"));
        File.WriteAllText(Path.Combine(folder, "examples", "POST.txt"), "example");

        Assert.Equal(HttpStatusCode.Conflict, (await console.SendAsync("DELETE", $"/endpoints/static/{console.Tag}")).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await console.SendAsync("PATCH", $"/endpoints/static/{console.Tag}", new { new_name = $"{console.Tag}x" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await console.SendAsync("DELETE", $"/endpoints/static/{console.Tag}/Child")).Status);
        Assert.Equal(HttpStatusCode.OK, (await console.SendAsync("DELETE", $"/endpoints/static/{console.Tag}")).Status);
        Assert.False(Directory.Exists(folder));

        var entry = (await console.SendAsync("GET", "/audit")).Body.GetProperty("entries").EnumerateArray()
            .First(e => e.GetProperty("action").GetString() == "delete" && e.GetProperty("target").GetString() == $"static/{console.Tag}");
        Assert.Equal(HttpStatusCode.OK, (await console.SendAsync("POST", $"/audit/{entry.GetProperty("id").GetInt64()}/restore")).Status);
        Assert.Equal("[1]", File.ReadAllText(Path.Combine(folder, "content.json")));
        Assert.Equal("[1]", File.ReadAllText(Path.Combine(folder, "my-content.json")));
        Assert.Equal("example", File.ReadAllText(Path.Combine(folder, "examples", "POST.txt")));
        Assert.False(Directory.Exists(Path.Combine(folder, "Child")));
    }

    [Fact]
    public async Task EnvironmentRename_UpdatesEndpointsAndTokens()
    {
        using var console = await OpenConfigConsoleAsync();
        var renamed = $"{console.Tag}new";
        await console.SendAsync("POST", "/environments", new { name = console.Tag });
        await console.SendAsync("POST", "/endpoints/sql", new { name = console.Tag, content = SqlContent("500", console.Tag) });
        foreach (var (username, environments) in new[] { ("scoped", $"500, {console.Tag}"), ("other", $"{console.Tag}2") })
            Assert.Equal(HttpStatusCode.OK, (await console.SendAsync("POST", "/tokens", new { username = console.Tag + username, allowed_environments = environments })).Status);

        var result = await console.SendAsync("PATCH", $"/environments/{console.Tag}", new { new_name = renamed });

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(1, result.Body.GetProperty("endpoints").GetInt32());
        Assert.Equal(1, result.Body.GetProperty("tokens").GetInt32());
        Assert.Equal(["500", renamed], EndpointHandler.GetSqlEndpoints()[console.Tag].AllowedEnvironments!);
        using var scope = _factory.Services.CreateScope();
        var tokens = (await scope.ServiceProvider.GetRequiredService<PortwayApi.Auth.TokenService>().GetActiveTokensAsync()).ToList();
        Assert.Equal($"500,{renamed}", tokens.Single(t => t.Username == console.Tag + "scoped").AllowedEnvironments);
        Assert.Equal($"{console.Tag}2", tokens.Single(t => t.Username == console.Tag + "other").AllowedEnvironments);
    }

    [Fact]
    public async Task EnvironmentCreate_KeepsSettingsOfAnEarlierEnvironment()
    {
        using var console = await OpenConfigConsoleAsync();
        await console.SendAsync("POST", "/environments", new { name = console.Tag });
        await console.SendAsync("PUT", $"/environments/{console.Tag}/secrets/A", new { value = "v" });
        await console.SendAsync("DELETE", $"/environments/{console.Tag}");

        var refused = await console.SendAsync("POST", "/environments", new { name = console.Tag });
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("use_existing", refused.Body.GetProperty("field").GetString());

        await console.SendAsync("POST", "/environments", new { name = $"{console.Tag}b" });
        Assert.Equal(HttpStatusCode.Conflict, (await console.SendAsync("PATCH", $"/environments/{console.Tag}b", new { new_name = console.Tag })).Status);

        Assert.Equal(HttpStatusCode.Created, (await console.SendAsync("POST", "/environments", new { name = console.Tag, use_existing = true })).Status);
        Assert.Single(console.Environment(console.Tag)["Secrets"]!.AsObject());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"ServerName":5}""")]
    [InlineData("""{"ConnectionString":{}}""")]
    [InlineData("""{"Headers":{"X":5}}""")]
    [InlineData("""{"Headers":{},"Authentication":{"Methods":"x"}}""")]
    public async Task EnvironmentRawSave_RefusesWrongTypes(string content)
    {
        using var console = await OpenConfigConsoleAsync();
        await console.SendAsync("POST", "/environments", new { name = console.Tag });
        Assert.Equal(HttpStatusCode.BadRequest, (await console.SendAsync("PUT", $"/environments/{console.Tag}/raw", new { content })).Status);
        Assert.Equal(HttpStatusCode.OK, (await console.SendAsync("GET", $"/environments/{console.Tag}")).Status);
    }

    [Fact]
    public async Task EnvironmentList_RefusesInvalidNamesAndKeepsOtherKeys()
    {
        using var console = await OpenConfigConsoleAsync();
        var path = Path.Combine(Directory.GetCurrentDirectory(), "environments", "settings.json");
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        root["Note"] = "kept";
        File.WriteAllText(path, root.ToJsonString());
        var before = console.Services.GetRequiredService<EnvironmentSettings>().AllowedEnvironments;

        foreach (var names in new object[] { new[] { "../x" }, Array.Empty<string>(), new[] { 5 }, "500" })
            Assert.Equal(HttpStatusCode.BadRequest, (await console.SendAsync("PUT", "/environments/settings", new { allowed_environments = names })).Status);
        Assert.Equal(before, console.Services.GetRequiredService<EnvironmentSettings>().AllowedEnvironments);

        Assert.Equal(HttpStatusCode.OK, (await console.SendAsync("PUT", "/environments/settings", new { allowed_environments = before.Append(before[0].ToLowerInvariant()) })).Status);
        Assert.Equal(before, console.Services.GetRequiredService<EnvironmentSettings>().AllowedEnvironments);
        Assert.Equal("kept", JsonNode.Parse(File.ReadAllText(path))!["Note"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await console.SendAsync("PUT", $"/environments/{console.Tag}", new { server_name = "x" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await console.SendAsync("DELETE", $"/environments/{console.Tag}")).Status);
    }

    [Fact]
    public async Task EndpointNames_RefuseCaseVariantsVersionsAndOwnSubfolder()
    {
        using var console = await OpenConfigConsoleAsync();
        var tag = console.Tag;
        Assert.Equal(HttpStatusCode.Created, (await console.SendAsync("POST", "/endpoints/sql", new { name = $"{tag}/Aa", content = SqlContent() })).Status);

        foreach (var name in new[] { $"{tag}/aa", $"{tag}/v2", $"{tag}v2/v3/Items", $"{tag}{new string('x', 300)}" })
            Assert.Equal(HttpStatusCode.Conflict, (await console.SendAsync("POST", "/endpoints/sql", new { name, content = SqlContent() })).Status);
        foreach (var newName in new[] { $"{tag}/Aa/Sub", $"{tag}/v2", tag })
            Assert.Equal(HttpStatusCode.Conflict, (await console.SendAsync("PATCH", $"/endpoints/sql/{tag}/Aa", new { new_name = newName })).Status);

        var duplicate = await console.SendAsync("PUT", $"/endpoints/sql/{tag}/Aa", new { content = new { DatabaseObjectName = "Items", AllowedColumns = new[] { "Id;X", "Code;x" } } });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.Status);
        Assert.Equal(HttpStatusCode.OK, (await console.SendAsync("PATCH", $"/endpoints/sql/{tag}/Aa", new { new_name = $"{tag}/Bb" })).Status);
    }

    [Fact]
    public async Task ParallelVersionCreates_EachCreateOneVersion()
    {
        using var console = await OpenConfigConsoleAsync();
        await console.SendAsync("POST", "/endpoints/sql", new { name = console.Tag, content = SqlContent() });

        var created = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => console.SendAsync("POST", $"/endpoints/sql/versions/{console.Tag}")));

        Assert.All(created, c => Assert.Equal(HttpStatusCode.OK, c.Status));
        Assert.Equal(10, created.Select(c => c.Body.GetProperty("version").GetString()).Distinct().Count());
    }

    [Fact]
    public async Task AuthenticationMethod_AllowedEndpoints_AreShownAndSaved()
    {
        using var console = await OpenConfigConsoleAsync();
        var name = console.Tag;
        object Method(object? allowed, int? id = null) => new { id, type = "ApiKey", name = "X-Key", value = id is null ? "first-value" : null, allowed_endpoints = allowed };
        async Task<HttpStatusCode> SaveAsync(object? allowed)
        {
            var version = (await console.SendAsync("GET", $"/environments/{name}")).Body.GetProperty("version").GetString();
            return (await console.SendAsync("PUT", $"/environments/{name}", new { version, authentication = new { enabled = true, methods = new[] { Method(allowed, 0) } } })).Status;
        }
        JsonNode? Stored() => console.Environment(name)["Authentication"]!["Methods"]![0]!["AllowedEndpoints"];

        await console.SendAsync("POST", "/environments", new { name, server_name = "s", authentication = new { enabled = true, methods = new[] { Method(null) } } });
        Assert.Null(Stored());

        Assert.Equal(HttpStatusCode.OK, await SaveAsync(new[] { "*" }));
        Assert.Null(Stored());

        Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync("Orders"));
        Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(new[] { " " }));

        Assert.Equal(HttpStatusCode.OK, await SaveAsync(new[] { "Orders" }));
        Assert.Equal(HttpStatusCode.OK, await SaveAsync(null));
        Assert.Equal("Orders", Stored()![0]!.GetValue<string>());
        var shown = (await console.SendAsync("GET", $"/environments/{name}")).Body.GetProperty("authentication").GetProperty("methods")[0];
        Assert.Equal("Orders", shown.GetProperty("allowed_endpoints")[0].GetString());

        Assert.Equal(HttpStatusCode.OK, await SaveAsync(Array.Empty<string>()));
        Assert.Empty(Stored()!.AsArray());
    }

    [Fact]
    public async Task EnvironmentList_NamesEnvironmentsWithoutSettings()
    {
        using var console = await OpenConfigConsoleAsync();
        await console.SendAsync("POST", "/environments", new { name = console.Tag, server_name = "s" });
        string[] Missing(JsonElement body) => [.. body.GetProperty("missing_environments").EnumerateArray().Select(e => e.GetString()!)];

        Assert.DoesNotContain(console.Tag, Missing((await console.SendAsync("GET", "/environments")).Body));
        File.Delete(console.EnvironmentFile(console.Tag));
        Assert.Contains(console.Tag, Missing((await console.SendAsync("GET", "/environments")).Body));
    }

    [Fact]
    public async Task LogEntries_HideTheOneTimePassword()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "2026-01-01 10:00:00.000 +00:00 [WRN] Created console account admin-1 with one-time password S3cret-Pass; sign in to set a permanent password\n", TestContext.Current.CancellationToken);

            var entry = Assert.Single(await PortwayApi.Endpoints.WebUiEndpointExtensions.ReadLogEntriesAsync([file]));

            Assert.Equal("Created console account admin-1 with one-time password [hidden]; sign in to set a permanent password", entry.Message);
        }
        finally { File.Delete(file); }
    }
}
