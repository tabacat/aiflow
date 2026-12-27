using System.Net;
using Aiflow.Server.Data;
using Aiflow.Server.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiflow.Server.Tests;

public sealed class StartupTests : IDisposable
{
    private readonly AiflowFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Healthz_returns_200_with_fresh_database()
    {
        var response = await _factory.CreateClient().GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Migration_creates_all_tables_and_history()
    {
        _ = _factory.CreateClient();

        using var connection = new SqliteConnection($"Data Source={_factory.DbPath};Pooling=False");
        connection.Open();

        var tables = Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table'");
        foreach (var table in new[] { "Nodes", "Snapshots", "Commands", "Audit", "PushMarks", "PushDevices", "PushMessages" })
        {
            Assert.Contains(table, tables);
        }

        Assert.DoesNotContain("Tokens", tables);

        var migrations = Query(connection, "SELECT MigrationId FROM \"__EFMigrationsHistory\"");
        Assert.Contains(migrations, m => m.EndsWith("_Initial", StringComparison.Ordinal));
    }

    [Fact]
    public void Nodes_of_the_first_protocol_become_outdated_and_open_requests_go()
    {
        using var options = new SqliteConnection($"Data Source={_factory.DbPath};Pooling=False");
        options.Open();
        using (var db = new AiflowDbContext(new DbContextOptionsBuilder<AiflowDbContext>().UseSqlite(options).Options))
        {
            var before = db.Database.GetMigrations().TakeWhile(m => !m.EndsWith("_NodeProtocolV2", StringComparison.Ordinal)).Last();
            db.GetService<IMigrator>().Migrate(before);
        }

        foreach (var status in new[] { "pending", "approved", "revoked" })
        {
            using var insert = options.CreateCommand();
            insert.CommandText =
                "INSERT INTO Nodes (Id, Name, PublicKey, Status, CreatedAt) VALUES ($s, $s, 'pem', $s, '2026-12-01 10:00:00');"
                + "INSERT INTO Tokens (Hash, NodeId, ExpiresAt) VALUES ($s, $s, '2026-12-01 11:00:00');";
            insert.Parameters.AddWithValue("$s", status);
            insert.ExecuteNonQuery();
        }

        _ = _factory.CreateClient();

        Assert.Equal(["approved=outdated", "revoked=revoked"], Query(options, "SELECT Id || '=' || Status FROM Nodes ORDER BY Id"));
        Assert.DoesNotContain("Tokens", Query(options, "SELECT name FROM sqlite_master WHERE type = 'table'"));
    }

    [Fact]
    public void Server_key_is_made_once_and_kept()
    {
        _ = _factory.CreateClient();
        var id = _factory.Services.GetRequiredService<ServerKey>().Id;
        var path = Path.Combine(_factory.DataDir, ServerKey.FileName);
        var pem = File.ReadAllText(path);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        using var again = ServerKey.LoadOrCreate(_factory.DataDir, NullLogger.Instance);

        Assert.Equal(id, again.Id);
        Assert.Equal(pem, File.ReadAllText(path));
    }

    [Fact]
    public void Start_fails_with_an_unreadable_server_key_and_keeps_the_file()
    {
        var path = Path.Combine(_factory.DataDir, ServerKey.FileName);
        File.WriteAllText(path, "not a key\n");

        var error = Assert.ThrowsAny<Exception>(() => _factory.CreateClient());

        Assert.Contains("cannot be read", error.ToString(), StringComparison.Ordinal);
        Assert.Equal("not a key\n", File.ReadAllText(path));
    }

    [Fact]
    public void Model_has_no_pending_changes()
    {
        _ = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AiflowDbContext>();

        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory]
    [InlineData("Oidc:Authority", "", "Oidc:Authority")]
    [InlineData("Oidc:Authority", "http://auth.test", "Oidc:Authority")]
    [InlineData("Oidc:ClientId", "", "Oidc:ClientId")]
    [InlineData("Oidc:ClientSecretFile", "", "Oidc:ClientSecretFile")]
    [InlineData("Oidc:ClientSecretFile", "/no/such/dir/secret", "Oidc:ClientSecretFile")]
    [InlineData("Oidc:AllowedGroups", " , ", "Oidc:AllowedGroups")]
    public void Start_fails_without_valid_oidc_settings(string key, string value, string expected)
    {
        using var factory = new AiflowFactory(new Dictionary<string, string> { [key] = value });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(expected, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Start_fails_with_empty_secret_file()
    {
        using var factory = new AiflowFactory();
        File.WriteAllText(factory.SecretPath, " \n");

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("is empty", error.ToString(), StringComparison.Ordinal);
    }

    private static List<string> Query(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }
}
