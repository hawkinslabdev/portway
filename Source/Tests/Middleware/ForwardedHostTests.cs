using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using PortwayApi.Middleware;
using Xunit;

namespace PortwayApi.Tests.Middleware;

public sealed class ForwardedHostTests
{
    [Theory]
    [InlineData("api.example.com", "api.example.com", "api.example.com")]
    [InlineData("*.example.com", "api.example.com", "api.example.com")]
    [InlineData("api.example.com", "evil.tld", "localhost")]
    [InlineData(null, "other.example.org", "other.example.org")]
    public async Task ForwardedHost_IsUsedIfAllowed(string? allowed, string forwarded, string expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:KnownProxies:0"] = "10.0.0.1",
            ["ForwardedHeaders:AllowedHosts:0"] = allowed
        }.Where(setting => setting.Value is not null));
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");
            return next();
        });
        app.UseProxyForwardedHeaders();
        app.Run(context => context.Response.WriteAsync($"{context.Request.Host} {context.Connection.RemoteIpAddress}"));
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.7");
        client.DefaultRequestHeaders.Add("X-Forwarded-Host", forwarded);

        Assert.Equal($"{expected} 203.0.113.7", await client.GetStringAsync("/", TestContext.Current.CancellationToken));
    }
}
