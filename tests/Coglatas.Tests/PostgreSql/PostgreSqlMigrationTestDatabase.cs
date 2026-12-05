using Coglatas.Application.Common.Tenancy;
using Coglatas.Domain.Entities;
using Coglatas.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Coglatas.Tests.PostgreSql;

/// <summary>Creates isolated PostgreSQL databases for provider and migration scenarios.</summary>
internal static class PostgreSqlMigrationTestDatabase
{
    private const string TemporaryDatabasePrefix = "coglatas_taskv1_migration_";
    private const string UseMigratedTemplateEnvironmentVariable = "COGLATAS_TEST_USE_MIGRATED_TEMPLATE";
    private static readonly SemaphoreSlim MigratedTemplateGate = new(1, 1);
    private static string? _migratedTemplateDatabaseName;
    private static string? _migratedTemplateServerIdentity;

    internal static async Task InsertPreSessionGenerationUsersAsync(AppDbContext db, params User[] users)
    {
        foreach (var user in users)
        {
            var status = user.Status.ToString();
            var systemRole = user.SystemRole.ToString();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO users ("Id", "DisplayName", "Email", "NormalizedEmail", "PasswordHash",
                                   "Status", "SystemRole", "FailedLoginAttempts", "CreatedAt")
                VALUES ({user.Id}, {user.DisplayName}, {user.Email}, {user.NormalizedEmail}, {user.PasswordHash},
                        {status}, {systemRole}, {user.FailedLoginAttempts}, CURRENT_TIMESTAMP)
                """);
        }
    }

    public static Task WithTemporaryDatabaseAsync(string connectionString, Func<string, Task> scenario) =>
        WithTemporaryDatabaseCoreAsync(connectionString, templateDatabaseName: null, scenario);

    public static Task WithTemporarySnapshotCloneAsync(string connectionString, string snapshotConnectionString,
        Func<string, Task> scenario)
    {
        var server = new NpgsqlConnectionStringBuilder(connectionString);
        var snapshot = new NpgsqlConnectionStringBuilder(snapshotConnectionString);
        var name = snapshot.Database;
        if (name is null || !name.StartsWith(TemporaryDatabasePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[TemporaryDatabasePrefix.Length..], "N", out _) ||
            !string.Equals(server.Host, snapshot.Host, StringComparison.Ordinal) || server.Port != snapshot.Port ||
            !string.Equals(server.Username, snapshot.Username, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The restore fixture must use this harness's temporary database.");
        }

        // The caller closes the fixture host and its contexts before the snapshot.
        ClearPool(snapshotConnectionString);
        return WithTemporaryDatabaseCoreAsync(connectionString, name, scenario);
    }

    /// <summary>
    /// Creates an isolated database that is already at the latest migration when the CI template
    /// optimization is enabled. Local/default execution preserves the original empty-db + migrate
    /// behavior so migration application remains observable outside the optimized CI path.
    /// </summary>
    public static async Task WithMigratedTemporaryDatabaseAsync(
        string connectionString,
        Func<string, Task> scenario)
    {
        if (!UseMigratedTemplate())
        {
            await WithTemporaryDatabaseAsync(connectionString, async database =>
            {
                await MigrateAsync(database);
                await scenario(database);
            });
            return;
        }

        var templateDatabaseName = await EnsureMigratedTemplateDatabaseAsync(connectionString);
        await WithTemporaryDatabaseCoreAsync(connectionString, templateDatabaseName, scenario);
    }

    private static async Task WithTemporaryDatabaseCoreAsync(
        string connectionString,
        string? templateDatabaseName,
        Func<string, Task> scenario)
    {
        var databaseName = $"{TemporaryDatabasePrefix}{Guid.NewGuid():N}";
        var source = new NpgsqlConnectionStringBuilder(connectionString);
        var temporary = new NpgsqlConnectionStringBuilder(connectionString) { Database = databaseName }.ConnectionString;

        await CreateDatabaseAsync(source.ConnectionString, databaseName, templateDatabaseName);

        try
        {
            await scenario(temporary);
        }
        finally
        {
            ClearPool(temporary);
            await DropDatabaseAsync(source.ConnectionString, databaseName);
        }
    }

    private static async Task<string> EnsureMigratedTemplateDatabaseAsync(string connectionString)
    {
        var source = new NpgsqlConnectionStringBuilder(connectionString);
        var serverIdentity = $"{source.Host}:{source.Port}/{source.Username}";

        await MigratedTemplateGate.WaitAsync();
        try
        {
            if (_migratedTemplateDatabaseName is not null)
            {
                if (!string.Equals(_migratedTemplateServerIdentity, serverIdentity, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "The migrated PostgreSQL test template cannot be reused across different server identities.");

                return _migratedTemplateDatabaseName;
            }

            var templateDatabaseName = $"coglatas_test_template_{Environment.ProcessId}_{Guid.NewGuid():N}";
            var templateConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Database = templateDatabaseName
            }.ConnectionString;

            await CreateDatabaseAsync(source.ConnectionString, templateDatabaseName, templateDatabaseName: null);
            try
            {
                await MigrateAsync(templateConnectionString);
                // EF/Npgsql returns the migration connection to its pool when the context is disposed.
                // A template database must have no active pooled connections before CREATE DATABASE ... TEMPLATE.
                ClearPool(templateConnectionString);
                // xUnit v2 has no assembly fixture disposal hook. Register once, after successful migration.
                // Capture only this process's exact generated database name, never sweep a shared server.
                var adminConnectionString = source.ConnectionString;
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                    DropOwnedTemplateOnExit(adminConnectionString, templateDatabaseName);
            }
            catch
            {
                ClearPool(templateConnectionString);
                await DropDatabaseAsync(source.ConnectionString, templateDatabaseName);
                throw;
            }

            _migratedTemplateDatabaseName = templateDatabaseName;
            _migratedTemplateServerIdentity = serverIdentity;
            return templateDatabaseName;
        }
        finally
        {
            MigratedTemplateGate.Release();
        }
    }

    private static void DropOwnedTemplateOnExit(string adminConnectionString, string databaseName)
    {
        try
        {
            // Shutdown must not depend on the pool or on an unbounded async task.
            var settings = new NpgsqlConnectionStringBuilder(adminConnectionString)
            {
                Pooling = false,
                Timeout = 5,
                CommandTimeout = 5
            };
            using var admin = new NpgsqlConnection(settings.ConnectionString);
            admin.Open();
            // Do not force-disconnect another session. Only the captured owned template is eligible.
            using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\"", admin);
            drop.ExecuteNonQuery();
        }
        catch (Exception)
        {
            // A forced termination or unavailable server cannot guarantee cleanup. The disposable
            // CI service checks for surviving templates after the test host exits. Never log secrets.
            Console.Error.WriteLine("Owned migrated PostgreSQL test template cleanup did not complete.");
        }
    }

    private static async Task CreateDatabaseAsync(
        string adminConnectionString,
        string databaseName,
        string? templateDatabaseName)
    {
        await using var admin = new NpgsqlConnection(adminConnectionString);
        await admin.OpenAsync();

        var sql = templateDatabaseName is null
            ? $"CREATE DATABASE \"{databaseName}\""
            : $"CREATE DATABASE \"{databaseName}\" WITH TEMPLATE \"{templateDatabaseName}\"";

        await using var create = new NpgsqlCommand(sql, admin);
        await create.ExecuteNonQueryAsync();
    }

    private static async Task DropDatabaseAsync(string adminConnectionString, string databaseName)
    {
        await using var admin = new NpgsqlConnection(adminConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    private static void ClearPool(string connectionString)
    {
        using var connection = new NpgsqlConnection(connectionString);
        NpgsqlConnection.ClearPool(connection);
    }

    private static bool UseMigratedTemplate() =>
        string.Equals(
            Environment.GetEnvironmentVariable(UseMigratedTemplateEnvironmentVariable),
            "true",
            StringComparison.OrdinalIgnoreCase);

    public static async Task MigrateAsync(string connectionString, string? targetMigration = null)
    {
        await using var context = CreatePlatformContext(connectionString);
        await context.GetService<IMigrator>().MigrateAsync(targetMigration);
    }

    public static AppDbContext CreatePlatformContext(string connectionString)
    {
        var tenant = new CurrentTenantService();
        tenant.SetPlatformScope();
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options, tenant);
    }

    public static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    public static async Task<T> ScalarAsync<T>(string connectionString, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    public static async Task<List<T>> QueryAsync<T>(string connectionString, string sql, Func<NpgsqlDataReader, T> map, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync()) rows.Add(map(reader));
        return rows;
    }
}
