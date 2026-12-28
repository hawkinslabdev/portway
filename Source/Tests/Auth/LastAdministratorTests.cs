using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PortwayApi.Auth;
using Xunit;

namespace PortwayApi.Tests.Auth;

public sealed class LastAdministratorTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"portway_lastadmin_{Guid.NewGuid():N}.db");
    private int _alice;
    private int _bob;

    private AuthDbContext Open() => new(new DbContextOptionsBuilder<AuthDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    public async ValueTask InitializeAsync()
    {
        await using var db = Open();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        var users = new AdminUserService(db);
        _alice = (await users.CreateAsync("alice", "Admin-Pass-2026!", AdminUserRoles.Administrator)).Id;
        _bob = (await users.CreateAsync("bob", "Admin-Pass-2026!", AdminUserRoles.Administrator)).Id;
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterleavedRemovals_RetainOneAdministrator(bool delete)
    {
        await using var first = Open();
        await using var second = Open();
        var (firstUsers, secondUsers) = (new AdminUserService(first), new AdminUserService(second));
        Assert.False(await firstUsers.IsLastAdministratorAsync(_alice));
        Assert.False(await secondUsers.IsLastAdministratorAsync(_bob));

        Assert.True(await firstUsers.UpdateAsync(_alice, null, AdminUserRoles.Viewer, null));
        Assert.False(delete
            ? await secondUsers.DeleteAsync(_bob)
            : await secondUsers.UpdateAsync(_bob, null, null, false));

        await using var check = Open();
        Assert.Equal(1, await check.AdminUsers.CountAsync(u => u.IsActive && u.Role == AdminUserRoles.Administrator, TestContext.Current.CancellationToken));
    }
}
